using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using FolderRewind.Services;
using System.Security.Cryptography;
using static FolderRewind.Tests.CloudRepositoryDiscoveryWebDavTests;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class CloudTransportRecoveryIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EmptyDeviceRestoresIncrementalClosureUsingRealRcloneAndArchives(bool encrypted)
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE to run the real transport recovery test.");
        await using var fixture = new HistoryChainRewriteFixture(encrypted);
        await fixture.InitializeAsync();
        var full = await fixture.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "base.txt"), "base"));
        var delta = await fixture.AddAsync(full, p => { File.WriteAllText(Path.Combine(p, "base.txt"), "changed"); File.WriteAllText(Path.Combine(p, "new.txt"), "new"); });
        var cloud = Path.Combine(fixture.Root, "cloud"); Directory.CreateDirectory(cloud);
        var config = Path.Combine(fixture.Root, "transport.conf"); File.WriteAllText(config, "[old_name]\ntype = local\n[new_name]\ntype = local\n");
        var tasks = Path.Combine(fixture.Root, "tasks");
        using (var connection = new RcloneExecutionContext(executable, config, cloud, "old_name:repository", tasks))
        {
            var transport = new RcloneNativeHistoryTransport(connection, verifyAfterUpload: encrypted);
            var metadata = new HistoryMetadataSyncService(fixture.History, transport);
            var target = new CloudJobTarget("fixture", "revision", "binding", connection.RemoteRoot, fixture.Config.Value,
                connection.TargetRevisionEvidence, Convert.ToHexString(SHA256.HashData(HistoryRepositoryDescriptor.Create(fixture.Config).ToCanonicalBytes())),
                connection.RevisionEvidence, connection.WorkingDirectory);
            var publication = new HistoryCloudPublicationService(fixture.History, transport);
            var missing = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.RequireExistingAsync(target));
            StringAssert.Contains(missing.Message, "[cloud.publication-descriptor-missing]");
            Assert.AreEqual(HistoryMetadataSyncStatus.RemoteRepositoryIncomplete, (await metadata.SyncExistingAsync()).Status);
            Assert.IsFalse(Directory.Exists(Path.Combine(cloud, "repository")));
            async Task<IReadOnlyList<PackId>> ListPacks(CancellationToken token)
            {
                try { return await transport.ListPacksAsync(fixture.Config, token); }
                catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return []; }
            }
            Assert.IsTrue(await publication.NeedsInitializationAsync(target, ListPacks, default));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.PrepareConfirmedAsync(target, ListPacks, allowCreate: false, default));
            Assert.IsFalse(Directory.Exists(Path.Combine(cloud, "repository")));

            var root = Path.Combine(cloud, "repository", "_folderrewind");
            var historyRoot = Path.Combine(root, "history", HistoryRepositoryPaths.EncodeConfigPathSegment(fixture.Config));
            var descriptorPath = Path.Combine(historyRoot, "repository.json");
            var orphanedPack = PackId.New();
            var orphanedPackFolder = Path.Combine(historyRoot, "packs", orphanedPack.ToString()[..2]);
            Directory.CreateDirectory(orphanedPackFolder);
            var orphanedPackPath = Path.Combine(orphanedPackFolder, orphanedPack + ".frpack");
            await File.WriteAllBytesAsync(orphanedPackPath, []);
            var incompleteRepository = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.InitializeAsync(target, ListPacks));
            StringAssert.Contains(incompleteRepository.Message, "[cloud.publication-descriptor-missing]");
            Assert.IsFalse(File.Exists(descriptorPath));
            File.Delete(orphanedPackPath);

            await publication.InitializeAsync(target, ListPacks);
            Assert.IsFalse(await publication.NeedsInitializationAsync(target, ListPacks, default));
            Assert.HasCount(1, Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray());
            var catalogResult = await metadata.SyncExistingAsync();
            Assert.IsTrue(catalogResult.Succeeded);
            Assert.IsGreaterThan(0, catalogResult.UploadedPacks);
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "replicas")));
            var anchor = await publication.RequireExistingAsync(target);
            Assert.IsNotNull(anchor);
            Assert.AreEqual(anchor, fixture.History.CloudJobs.Read().PublicationTargets.Single().Anchor);

            var descriptorBytes = await File.ReadAllBytesAsync(descriptorPath);
            File.Delete(descriptorPath);
            var lostDescriptor = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.InitializeAsync(target, ListPacks));
            StringAssert.Contains(lostDescriptor.Message, "[cloud.publication-descriptor-missing]");
            Assert.IsFalse(File.Exists(descriptorPath));
            await File.WriteAllBytesAsync(descriptorPath, descriptorBytes);

            var anchorPath = Path.Combine(root, "history", HistoryRepositoryPaths.EncodeConfigPathSegment(fixture.Config),
                "packs", anchor.PackId.ToString()[..2], anchor.PackId + ".frpack");
            var displaced = anchorPath + ".displaced";
            File.Move(anchorPath, displaced);
            var rebound = target with { BindingRevision = "rebound", ProfileRevision = "reauthenticated" };
            var conflict = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.RequireExistingAsync(rebound));
            StringAssert.Contains(conflict.Message, "[cloud.publication-anchor-missing]");
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.NeedsInitializationAsync(rebound, ListPacks, default));
            transport.BeforeLocalUpload = async token => await publication.RequireExistingAsync(target, token);
            var late = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => transport.UploadAsync(ReplicaId.New(),
                full.Entry.Locator.AbsolutePath, default));
            StringAssert.Contains(late.Message, "[cloud.publication-anchor-missing]");
            transport.BeforeLocalUpload = null;
            Assert.IsFalse(File.Exists(anchorPath));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "replicas")));
            File.Move(displaced, anchorPath);
            var unanchored = (await transport.ListPacksAsync(fixture.Config, default)).First(id => id != anchor.PackId);
            var unanchoredPath = Path.Combine(root, "history", HistoryRepositoryPaths.EncodeConfigPathSegment(fixture.Config),
                "packs", unanchored.ToString()[..2], unanchored + ".frpack");
            var knownBytes = await File.ReadAllBytesAsync(unanchoredPath);
            await File.WriteAllBytesAsync(unanchoredPath, [0, 1, 2, 3]);
            var wrongPack = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.VerifyPublishedAsync(target, unanchored, []));
            StringAssert.Contains(wrongPack.Message, "[cloud.publication-pack-mismatch]");
            var localHistoryPack = (await fixture.History.Repository.ReadAllPacksAsync()).Single(pack => pack.Pack.PackId == unanchored);
            var historyVersion = (SourceVersion)new HistoryPackCodec().DeserializeKnown(localHistoryPack.Pack.Objects
                .Single(value => value.Kind == HistoryObjectKinds.SourceVersion));
            var now = DateTimeOffset.UtcNow;
            var reused = new BackupRun(RunId.New(), fixture.Config, now, now, BackupInvocationKind.Manual, BackupRunOutcome.Completed,
                new[] { new BackupRunSourceResult(historyVersion.SourceId, BackupRunSourceOutcome.Reused, historyVersion.VersionId, []) }, []);
            var reusedPack = new HistoryCommitPack(PackId.New(), HistoryTransactionId.New(), now, [new HistoryPackCodec().CreateObject(reused)]);
            await fixture.History.Repository.CommitAsync(reusedPack);
            Assert.IsTrue((await metadata.SyncExistingAsync()).Succeeded);
            var reusedCheck = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => publication.VerifyPublishedAsync(target, reusedPack.PackId, []));
            StringAssert.Contains(reusedCheck.Message, "[cloud.publication-pack-mismatch]");
            await File.WriteAllBytesAsync(unanchoredPath, knownBytes);
            var result = await new HistoryCloudBackupService(fixture.History, transport, async token =>
                {
                    await publication.RequireExistingAsync(target, token);
                    return await metadata.SyncExistingAsync(token);
                })
                .UploadClosureAsync([delta.Representation.RepresentationId], (id, _) => Task.FromResult<string?>(fixture.Nodes.First(n => n.Representation.RepresentationId == id).Entry.Locator.AbsolutePath));
            Assert.IsTrue(result.Complete);
            Assert.HasCount(2, result.Items);
            await publication.VerifyPublishedAsync(target, unanchored, result.Items);
            Assert.IsTrue(result.Items.All(item => item.ReplicaId is not null && item.RemoteCheck ==
                (encrypted ? HistoryReplicaCheckKind.Hash : HistoryReplicaCheckKind.Existence)));
            TestContext.WriteLine($"encrypted={encrypted} writesBeforeInitialization=0 explicitDescriptors=1 "
                + $"catalogPacks={catalogResult.UploadedPacks} catalogPayloads=0 movedAnchorWrites=0 lateGuardWrites=0 corruptRequiredPack=blocked reusedVersionDependency=blocked "
                + $"closurePayloads={result.Items.Count} payloadCheck={result.Items[0].RemoteCheck}");
        }
        await using var fresh = new HistoryRuntime(new FileHistoryRepository(fixture.Config, new(Path.Combine(fixture.Root, "fresh-device"))));
        await fresh.InitializeAsync();
        using var recovery = new RcloneExecutionContext(executable, config, cloud, "new_name:repository", tasks);
        var readOnly = new RcloneNativeHistoryTransport(recovery);
        var pulled = await new HistoryMetadataSyncService(fresh, readOnly).PullAsync();
        Assert.IsTrue(pulled.Succeeded);
        var downloader = new HistoryReplicaSyncService(fresh, readOnly, _ => throw new InvalidOperationException("Recovery must be read only."));
        foreach (var representation in await fresh.Query.GetAllRepresentationsAsync())
        {
            var replica = (await fresh.Query.GetStorageReplicasAsync(representation.RepresentationId)).Single();
            var manifest = await readOnly.ReadManifestAsync(replica.ReplicaId, default);
            Assert.IsNotNull(manifest);
            var result = await downloader.DownloadAsync(manifest, Path.Combine(fixture.Root, "downloads", representation.RepresentationId + ".7z"));
            Assert.AreEqual(HistoryReplicaOperationStatus.Succeeded, result.Status);
        }
        var graph = await fresh.Query.GetAllRepresentationsAsync();
        var catalog = (await fresh.LocalReplicaCatalogStore.LoadAsync()).Value!;
        var destination = Path.Combine(fixture.Root, "recovered");
        await fixture.Engine.MaterializeAsync(delta.Representation.RepresentationId, graph,
            new RepresentationEnvironment(catalog.Entries, [], []), MaterializationFidelity.Exact, destination, default);
        Assert.AreEqual("changed", File.ReadAllText(Path.Combine(destination, "base.txt")));
        Assert.AreEqual("new", File.ReadAllText(Path.Combine(destination, "new.txt")));
        if (encrypted)
        {
            var missingPassword = new SevenZipArchiveProcessBackend(() => SevenZipExecutableLocator.Resolve(Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_7Z")),
                () => null, false, ".restore-marker");
            var engine = new RepresentationRuntime([new CoreArchiveRepresentationHandler(missingPassword), new SmartDeltaRepresentationHandler(missingPassword)]);
            var blocked = await engine.AssessVersionAsync(delta.Representation.VersionId, graph,
                new RepresentationEnvironment(catalog.Entries, [], []), AssessmentDepth.Deep, MaterializationFidelity.Exact, default);
            Assert.AreNotEqual(HistoryReadiness.Ready, blocked.Readiness);
        }
    }

    [TestMethod]
    public async Task DeniedWebDavDescriptorWriteRemainsTheFailureWhenReadBackFindsNothing()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        await using var fixture = new HistoryChainRewriteFixture();
        await fixture.InitializeAsync();
        var historyRoot = "/dav/_folderrewind/history/" + HistoryRepositoryPaths.EncodeConfigPathSegment(fixture.Config);
        await using var dav = new ReadOnlyWebDav(new Dictionary<string, byte[]> { [historyRoot + "/sibling.txt"] = [42] });
        using var credentials = await RcloneConnectionService.CreateWebDavAsync(executable!, Path.Combine(fixture.Root, "connection"),
            dav.Root + "dav/", ReadOnlyWebDav.User, ReadOnlyWebDav.Pass);
        using var connection = new RcloneExecutionContext(executable!, credentials.ConfigPath, fixture.Root, credentials.RemoteRoot, Path.Combine(fixture.Root, "tasks"));
        var transport = new RcloneNativeHistoryTransport(connection);
        var publication = new HistoryCloudPublicationService(fixture.History, transport, independentOfWorkingDirectory: true);
        var canonical = HistoryRepositoryDescriptor.Create(fixture.Config).ToCanonicalBytes();
        var target = new CloudJobTarget("fixture", "revision", "binding", connection.RemoteRoot, fixture.Config.Value,
            connection.TargetRevisionEvidence, Convert.ToHexString(SHA256.HashData(canonical)), connection.RevisionEvidence, connection.WorkingDirectory);

        var failure = await Assert.ThrowsExactlyAsync<RcloneProcessException>(() => publication.InitializeAsync(target,
            token => transport.ListPacksAsync(fixture.Config, token)));

        StringAssert.Contains(failure.Message, "CloudHistory_ObjectWriteFailed");
        StringAssert.Contains(failure.Message, "403");
        Assert.IsInstanceOfType<AggregateException>(failure.InnerException);
        var causes = ((AggregateException)failure.InnerException!).InnerExceptions;
        Assert.HasCount(2, causes);
        Assert.AreEqual(((RcloneProcessException)causes[0]).ExitCode, failure.ExitCode);
        Assert.AreEqual(3, ((RcloneProcessException)causes[1]).ExitCode);
        Assert.IsTrue(dav.Requests.Any(request => request.Authorized && request.Method == "PUT" && request.Path == historyRoot + "/repository.json"));
        Assert.IsEmpty(fixture.History.CloudJobs.Read().PublicationTargets);
    }

    [TestMethod]
    public async Task CompletePackEnumerationExceedsTheInteractiveBrowseBudget()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Path.Combine(Path.GetTempPath(), "FolderRewindPackEnumeration", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "transport.conf"); File.WriteAllText(config, "[test]\ntype = local\n");
            var id = new HistoryConfigId(Guid.NewGuid().ToString("N"));
            var packs = Enumerable.Range(0, 3500).Select(_ => PackId.New()).ToArray();
            foreach (var pack in packs)
            {
                var directory = Path.Combine(root, "remote", "_folderrewind", "history", HistoryRepositoryPaths.EncodeConfigPathSegment(id), "packs", pack.ToString()[..2]);
                Directory.CreateDirectory(directory); File.WriteAllBytes(Path.Combine(directory, pack + ".frpack"), []);
            }
            using var connection = new RcloneExecutionContext(executable, config, root, "test:remote", Path.Combine(root, "tasks"));
            var listed = await new RcloneNativeHistoryTransport(connection).ListPacksAsync(id, default);
            CollectionAssert.AreEquivalent(packs, listed.ToArray());
        }
        finally { Directory.Delete(root, true); }
    }
}
