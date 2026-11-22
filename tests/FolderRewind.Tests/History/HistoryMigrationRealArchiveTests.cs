using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class HistoryMigrationRealArchiveTests
{
    [TestMethod]
    public async Task Published1102ExternalBundleRestoresRenamedRewriteAndLeavesMissingVersionVisible()
    {
        // v1.10.2 (f5cd2aca) writer, normal archive capture and committed rewrite of a synthetic two-version chain.
        await using var fixture = new HistoryChainRewriteFixture();
        var samples = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Migration1102");
        var bundle = Path.Combine(samples, "rewritten-external.frhistory");
        var preview = await new HistoryMigrationBundleService().PreviewAsync(bundle);
        var project = preview.History.Projects.Single();
        Assert.AreEqual("1.10.2", preview.History.ApplicationVersion);
        Assert.IsFalse(preview.IncludesPayloads);
        StringAssert.StartsWith(project.Migration!.Replicas.Single().RelativePath, ".folderrewind/rewrites/");
        var configDirectory = Path.Combine(fixture.Root, "fresh-device");
        var imported = await new HistoryRepositoryBatchTransferService().ImportAsync(bundle, configDirectory, expectedFileSha256: preview.History.FileSha256);
        Assert.AreEqual(HistoryTransferCommitStatus.Committed, imported.Projects.Single().CommitStatus);
        await using var target = await OpenImportedHistoryAsync(configDirectory, project);
        var packs = await target.Repository.ReadAllPacksAsync();
        CollectionAssert.AreEquivalent(project.PackSha256.Values.ToArray(), packs.Select(p => HistoryPackCodec.ComputeSha256(p.OriginalBytes)).ToArray());
        var renamedRoot = Path.Combine(fixture.Root, "archives", "different-layout");
        Directory.CreateDirectory(renamedRoot);
        var renamed = Path.Combine(renamedRoot, "renamed.7z");
        File.Copy(Path.Combine(samples, "moved-renamed.7z"), renamed);

        var recovery = new HistoryReplicaRecoveryService(target);
        var candidate = await recovery.InspectAsync(fixture.Root, project.Migration.Replicas);
        Assert.AreEqual(renamed, candidate.Candidates.Single().Path);
        Assert.IsTrue(candidate.Candidates.Single().IdentityVerified);
        var result = await recovery.ApplyAsync(candidate, candidate.Candidates, fixture.Archive, false);
        Assert.AreEqual(1, result.RegisteredReplicas);
        Assert.HasCount(2, result.Versions);
        var available = result.Versions.Single(v => v.Readiness == HistoryReadiness.Ready);
        var restored = await MaterializeAsync(fixture, target, available.Selected!.RepresentationId);
        Assert.AreEqual("A", File.ReadAllText(Path.Combine(restored, "a.txt")));
        Assert.AreEqual("B", File.ReadAllText(Path.Combine(restored, "b.txt")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CurrentWriterUsesSamePortableNameForRewrittenHintAndInstalledPayload(bool encrypted)
    {
        await using var fixture = new HistoryChainRewriteFixture(encrypted);
        await fixture.InitializeAsync();
        var first = await fixture.AddAsync(null, folder => File.WriteAllText(Path.Combine(folder, "a.txt"), "original"));
        var next = await fixture.AddAsync(first, folder => File.WriteAllText(Path.Combine(folder, "a.txt"), "rewritten"));
        var originalBackup = Path.Combine(fixture.Root, "original.7z");
        File.Copy(first.Entry.Locator.AbsolutePath, originalBackup);
        await using (var operation = await fixture.Executor.PrepareAsync(await fixture.Planner.PlanAsync(fixture.Delete(first))))
            Assert.IsTrue((await fixture.Executor.CommitAsync(operation)).Committed);
        await fixture.AssertRestoresAsync(next);

        var service = new HistoryMigrationBundleService();
        var project = new HistoryMigrationExportProject(new(fixture.Config, "real archive", [new(fixture.Source, "source", first.StateDirectory)], fixture.History),
            fixture.BackupRoot, fixture.Archive);
        var referenceFile = Path.Combine(fixture.Root, "references.frhistory");
        await service.ExportAsync([project], referenceFile, "test", null, false);
        var referencePreview = await service.PreviewAsync(referenceFile);
        var referenceProject = referencePreview.History.Projects.Single();
        var reference = referenceProject.Migration!.Replicas.Single();
        StringAssert.StartsWith(reference.RelativePath, "migrated-archives/");
        var referenceConfig = Path.Combine(fixture.Root, "reference-device");
        var referenceRoot = Path.Combine(fixture.Root, "reference-archives");
        Directory.CreateDirectory(referenceRoot);
        var rewriteCatalog = (await fixture.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        File.Copy(rewriteCatalog.Entries.Single(e => e.RepresentationId == reference.RepresentationId).Locator.AbsolutePath,
            Path.Combine(referenceRoot, "renamed.7z"));
        await new HistoryRepositoryBatchTransferService().ImportAsync(referenceFile, referenceConfig, expectedFileSha256: referencePreview.History.FileSha256);
        await using (var referenceTarget = await OpenImportedHistoryAsync(referenceConfig, referenceProject))
        {
            var recoverReference = new HistoryReplicaRecoveryService(referenceTarget);
            var selected = await recoverReference.InspectAsync(referenceRoot, referenceProject.Migration.Replicas);
            var restored = await recoverReference.ApplyAsync(selected, selected.Candidates, fixture.Archive, false);
            Assert.AreEqual(1, restored.Versions.Count(v => v.Readiness == HistoryReadiness.Ready));
        }
        var completeFile = Path.Combine(fixture.Root, "complete.frhistory");
        File.WriteAllText(completeFile, "previous export");
        var incomplete = await Assert.ThrowsExactlyAsync<IOException>(() => service.ExportAsync([project], completeFile, "test", null, true));
        StringAssert.Contains(incomplete.Message, first.Version.VersionId.ToString());
        Assert.AreEqual("previous export", File.ReadAllText(completeFile));

        // Supply the independently retained base so the complete export can include every declared Version.
        var recoveredBase = Path.Combine(fixture.BackupRoot, "recovered-base.7z");
        File.Copy(originalBackup, recoveredBase);
        var catalog = (await fixture.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        await fixture.History.LocalReplicaCatalogStore.SaveAsync(new(fixture.Config, catalog.CatalogRevision + 1,
            catalog.Entries.Append(first.Entry with { Locator = LocalReplicaLocator.ControlledAbsolute(recoveredBase) })), catalog.CatalogRevision);
        await service.ExportAsync([project], completeFile, "test", null, true);
        var preview = await service.PreviewAsync(completeFile);
        var manifestProject = preview.History.Projects.Single();
        var declared = manifestProject.Migration!;
        Assert.AreEqual(reference, declared.Replicas.Single(h => h.RepresentationId == reference.RepresentationId));
        var payload = declared.PayloadFiles.Single(f => f.RelativePath == reference.RelativePath);
        Assert.AreEqual(reference.Size, payload.Size);
        Assert.AreEqual(reference.StorageSha256, payload.StorageSha256);
        var config = Path.Combine(fixture.Root, "fresh-device");
        var root = Path.Combine(fixture.Root, "relocated");
        var conflicting = Path.Combine(root, Path.Combine(reference.RelativePath.Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(conflicting)!);
        File.WriteAllText(conflicting, "existing contents");
        await Assert.ThrowsExactlyAsync<IOException>(() => service.InstallPayloadsAsync(completeFile, preview, fixture.Config, config, root));
        Assert.AreEqual("existing contents", File.ReadAllText(conflicting));
        File.Delete(conflicting);
        await new HistoryRepositoryBatchTransferService().ImportAsync(completeFile, config, expectedFileSha256: preview.History.FileSha256);
        await service.InstallPayloadsAsync(completeFile, preview, fixture.Config, config, root);
        await using var target = await OpenImportedHistoryAsync(config, manifestProject);
        var recovery = new HistoryReplicaRecoveryService(target);
        var candidates = await recovery.InspectAsync(root, declared.Replicas);
        if (encrypted)
        {
            var correct = fixture.Password;
            fixture.Password = "wrong-password";
            var wrong = await recovery.ApplyAsync(candidates, candidates.Candidates, fixture.Archive, false);
            Assert.AreEqual(0, wrong.RegisteredReplicas);
            Assert.HasCount(2, wrong.Failures);
            fixture.Password = correct;
        }
        var result = await recovery.ApplyAsync(candidates, candidates.Candidates, fixture.Archive, false);
        Assert.AreEqual(2, result.RegisteredReplicas);
        Assert.IsTrue(result.Versions.All(v => v.Readiness == HistoryReadiness.Ready));
        var destination = await MaterializeAsync(fixture, target, reference.RepresentationId);
        Assert.AreEqual("rewritten", File.ReadAllText(Path.Combine(destination, "a.txt")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EmbeddedFullAndDeltaClosureRestoresOnAnEmptyDeviceWithActualArchives(bool encrypted)
    {
        await using var fixture = new HistoryChainRewriteFixture(encrypted); await fixture.InitializeAsync();
        var full = await fixture.AddAsync(null, path => { File.WriteAllText(Path.Combine(path, "base.txt"), "original"); File.WriteAllText(Path.Combine(path, "deleted.txt"), "remove me"); });
        var delta = await fixture.AddAsync(full, path => { File.WriteAllText(Path.Combine(path, "base.txt"), "changed"); File.Delete(Path.Combine(path, "deleted.txt")); File.WriteAllText(Path.Combine(path, "new.txt"), "new"); });
        var bundlePath = Path.Combine(fixture.Root, "migration.frhistory"); var service = new HistoryMigrationBundleService();
        await service.ExportAsync([new(new(fixture.Config, "real archive", [new(fixture.Source, "source", full.StateDirectory)], fixture.History), fixture.BackupRoot, fixture.Archive)],
            bundlePath, "test", null, true);
        var preview = await service.PreviewAsync(bundlePath);
        foreach (var node in fixture.Nodes) File.Delete(node.Entry.Locator.AbsolutePath);
        var configDirectory = Path.Combine(fixture.Root, "fresh-device");
        await new HistoryRepositoryBatchTransferService().ImportAsync(bundlePath, configDirectory, expectedFileSha256: preview.History.FileSha256);
        var relocated = Path.Combine(fixture.Root, "relocated-archives"); await service.InstallPayloadsAsync(bundlePath, preview, fixture.Config, configDirectory, relocated);
        await using var target = new HistoryRuntime(new FileHistoryRepository(fixture.Config, HistoryRepositoryPaths.ForConfigDirectory(configDirectory, fixture.Config)));
        await target.InitializeAsync(); await new HistoryMigrationInitializationService(target).InitializeAsync([fixture.Source]);
        var recovery = new HistoryReplicaRecoveryService(target);
        var candidates = await recovery.InspectAsync(relocated, preview.History.Projects.Single().Migration!.Replicas);
        var result = await recovery.ApplyAsync(candidates, candidates.Candidates, fixture.Archive, false);
        Assert.AreEqual(2, result.RegisteredReplicas); Assert.IsTrue(result.Versions.All(v => v.Readiness == HistoryReadiness.Ready));
        var graph = await target.Query.GetAllRepresentationsAsync();
        var environment = new RepresentationEnvironment((await target.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries, [], []);
        var destination = Path.Combine(fixture.Root, "actual-restore");
        await fixture.Engine.MaterializeAsync(delta.Representation.RepresentationId, graph, environment, MaterializationFidelity.Exact, destination, default);
        Assert.AreEqual("changed", File.ReadAllText(Path.Combine(destination, "base.txt"))); Assert.AreEqual("new", File.ReadAllText(Path.Combine(destination, "new.txt")));
        Assert.IsFalse(File.Exists(Path.Combine(destination, "deleted.txt")));
    }

    private static async Task<HistoryRuntime> OpenImportedHistoryAsync(string configDirectory, HistoryTransferProject project)
    {
        var target = new HistoryRuntime(new FileHistoryRepository(project.ConfigId,
            HistoryRepositoryPaths.ForConfigDirectory(configDirectory, project.ConfigId)));
        await target.InitializeAsync();
        await new HistoryMigrationInitializationService(target).InitializeAsync(project.Sources.Select(s => s.SourceId));
        return target;
    }

    private static async Task<string> MaterializeAsync(HistoryChainRewriteFixture fixture, HistoryRuntime target, RepresentationId representation)
    {
        var graph = await target.Query.GetAllRepresentationsAsync();
        var environment = new RepresentationEnvironment((await target.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries, [], []);
        var destination = Path.Combine(fixture.Root, "actual-restore");
        await fixture.Engine.MaterializeAsync(representation, graph, environment, MaterializationFidelity.Exact, destination);
        return destination;
    }
}
