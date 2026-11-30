using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using System.Runtime.InteropServices;
using System.Collections.Immutable;
using System.Text.Json;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class HistoryRewriteStorageTests
{
    [TestMethod]
    public async Task StableRootRecordsConfigOwnershipAndRejectsAMarkerlessReplacement()
    {
        await using var fixture = new HistoryChainRewriteFixture();
        await fixture.InitializeAsync();
        var parent = Path.Combine(fixture.Root, "shared");
        var config = Path.Combine(fixture.Root, "config");
        string active;
        using (var reservation = ProjectBackupRootReservation.Reserve(parent, fixture.Config))
        {
            active = reservation.Root;
            reservation.Record(config);
            reservation.Keep();
        }
        Assert.AreEqual(parent, active);
        using (var reopened = ProjectBackupRootReservation.Reserve(parent, fixture.Config)) reopened.Verify();
        ProjectBackupRootReservation.RequireRecordedOwnership(active, fixture.Config, config);
        Directory.Move(active, active + "-original");
        Directory.CreateDirectory(active);
        File.WriteAllText(Path.Combine(active, "user-entry"), "keep");
        Assert.ThrowsExactly<IOException>(() => ProjectBackupRootReservation.RequireRecordedOwnership(active, fixture.Config, config));
        Assert.ThrowsExactly<IOException>(() => ProjectBackupRootReservation.Reserve(parent, fixture.Config));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(active, "user-entry")));
    }

    [TestMethod]
    public async Task StableRootRejectsParentAliasRetargetAndRollsBackOnlyAnOwnedEmptyChild()
    {
        await using var fixture = new HistoryChainRewriteFixture();
        await fixture.InitializeAsync();
        var config = Path.Combine(fixture.Root, "config");
        var first = Path.Combine(fixture.Root, "first-parent");
        var second = Path.Combine(fixture.Root, "second-parent");
        Directory.CreateDirectory(first); Directory.CreateDirectory(second);
        var alias = Path.Combine(fixture.Root, "chosen-alias");
        Directory.CreateSymbolicLink(alias, first);
        string active;
        using (var reserve = ProjectBackupRootReservation.Reserve(Path.Combine(alias, "world"), fixture.Config))
        { active = reserve.Root; reserve.Record(config); reserve.Keep(); }
        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias, second);
        Directory.CreateDirectory(active);
        File.Copy(Directory.EnumerateFiles(ProjectBackupRootReservation.NormalizeRoot(Path.Combine(first, "world"))).Single(),
            Path.Combine(active, ".folderrewind-project.json"));
        Assert.ThrowsExactly<IOException>(() => ProjectBackupRootReservation.RequireRecordedOwnership(active, fixture.Config, config));

        var unused = new HistoryConfigId(Guid.NewGuid().ToString());
        string unusedRoot;
        using (var reserve = ProjectBackupRootReservation.Reserve(Path.Combine(second, "unused"), unused))
        { unusedRoot = reserve.Root; reserve.Record(config); }
        Assert.IsFalse(Directory.Exists(unusedRoot));
        var reserved = ProjectBackupRootReservation.NormalizeRoot(Path.Combine(second, "unused"));
        Directory.CreateDirectory(reserved);
        using (var reuse = ProjectBackupRootReservation.Reserve(reserved, unused)) reuse.Record(config);
        Assert.IsTrue(Directory.Exists(reserved));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(reserved).Any());
        File.WriteAllText(Path.Combine(reserved, "user-entry"), "keep");
        Assert.ThrowsExactly<IOException>(() => ProjectBackupRootReservation.Reserve(Path.Combine(second, "unused"), unused));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(reserved, "user-entry")));
    }

    [TestMethod]
    public async Task SharedParentAllowsDisjointSlotsAndDetectsSanitizedCollisionThroughAlias()
    {
        await using var first = new HistoryChainRewriteFixture();
        await using var other = new HistoryChainRewriteFixture();
        await first.InitializeAsync();
        await other.InitializeAsync();
        Directory.CreateDirectory(first.BackupRoot);
        var alias = Path.Combine(other.Root, "alias");
        Directory.CreateSymbolicLink(alias, first.BackupRoot);
        var a = Project(first, first.BackupRoot, "test:name");
        var b = Project(other, alias, "another");
        var ownership = new HistoryArchiveStorageOwnership(_ => Task.FromResult<IReadOnlyList<HistoryStorageProject>>([a, b]));
        Assert.IsTrue(Services.BackupStoragePathService.TryResolveBackupStoragePaths(first.BackupRoot, "test:name", first.Root,
            out _, out var archive, out var metadata));
        using (await ownership.PinAsync(a.Id, [archive, metadata], default, first.Source, includeRegistrations: false)) { }
        b = Project(other, alias, "TEST_NAME");
        var conflict = await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() =>
            ownership.PinAsync(a.Id, [archive, metadata], default, first.Source, includeRegistrations: false));
        Assert.AreEqual(other.Config, conflict.Conflict.Project.Id);
        Assert.IsFalse(conflict.Conflict.OwnershipUnknown);
    }

    [TestMethod]
    public async Task ExplicitDeletionAndAutomaticPruneKeepArchiveRegisteredToAnotherProject()
    {
        await using var first = new HistoryChainRewriteFixture();
        await using var other = new HistoryChainRewriteFixture();
        await first.InitializeAsync();
        await other.InitializeAsync();
        var old = await first.AddAsync(null, WriteShared);
        var current = await first.AddAsync(old, path => File.WriteAllText(Path.Combine(path, "next"), "current"), full: true);
        var external = await other.AddAsync(null, WriteShared);
        var aliasFile = Path.Combine(other.BackupRoot, "alternate-name.7z");
        Assert.IsTrue(CreateHardLinkW(aliasFile, old.Entry.Locator.AbsolutePath, IntPtr.Zero));
        await RebindAsync(other, external, aliasFile);
        first.History.Repository.StorageOwnership = Ownership(first, other);
        var plan = await first.Planner.PlanAsync(first.Delete(old));
        await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() => first.Executor.PrepareAsync(plan));
        await first.RecordBackupAsync(old);
        await first.RecordBackupAsync(current);
        var report = await first.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, true, "test",
            mode: HistoryCleanupExecutionMode.AutomaticPruneOnly);
        Assert.IsTrue(report!.Sources.SelectMany(s => s.Issues).Any(i => i.Code == "SharedArchiveProtected"));
        Assert.IsTrue(File.Exists(old.Entry.Locator.AbsolutePath));
        await first.AssertRestoresAsync(old, current);
        await other.AssertRestoresAsync(external);
    }

    [TestMethod]
    public async Task ReplayOfOldJournalRechecksNewForeignLocatorAndOnlyReclaimsUnsharedFiles()
    {
        await using var first = new HistoryChainRewriteFixture();
        await using var other = new HistoryChainRewriteFixture();
        await first.InitializeAsync();
        await other.InitializeAsync();
        var old = await first.AddAsync(null, WriteShared);
        var current = await first.AddAsync(old, path => File.WriteAllText(Path.Combine(path, "next"), "current"));
        var external = await other.AddAsync(null, WriteShared);
        var ownership = Ownership(first, other);
        first.History.Repository.StorageOwnership = ownership;
        var executor = new HistoryChainRewriteExecutor(first.History, first.Engine, first.Archive,
            stage => { if (stage == "before-reclamation") throw new IOException("interrupted after decision"); });
        var plan = await first.Planner.PlanAsync(first.Delete(old));
        await using (var prepared = await executor.PrepareAsync(plan))
            Assert.IsTrue((await executor.CommitAsync(prepared)).CleanupPending);
        var journalPath = Path.Combine(first.History.Repository.Paths.LocalStateRoot, "chain-rewrites", plan.OperationId + ".json");
        var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(journalPath))!.AsObject();
        Assert.IsTrue(journal.Remove("backupRootIdentity"));
        File.WriteAllText(journalPath, journal.ToJsonString());
        var aliasDirectory = Path.Combine(other.Root, "aliased-rewrite-input");
        Directory.CreateSymbolicLink(aliasDirectory, Path.GetDirectoryName(old.Entry.Locator.AbsolutePath)!);
        await RebindAsync(other, external, Path.Combine(aliasDirectory, Path.GetFileName(old.Entry.Locator.AbsolutePath)));
        await first.RestartAsync();
        first.History.Repository.StorageOwnership = ownership;
        var recovery = new HistoryChainRewriteJournalStore(first.History);
        Assert.IsFalse(await recovery.RecoverAsync());
        Assert.IsTrue(recovery.SharedStorageProtected);
        Assert.IsTrue(File.Exists(old.Entry.Locator.AbsolutePath));
        Assert.IsFalse(File.Exists(current.Entry.Locator.AbsolutePath));
        await first.AssertRestoresAsync(current);
        await other.AssertRestoresAsync(external);

        await RebindAsync(other, external, external.Entry.Locator.AbsolutePath);
        Assert.IsTrue(await recovery.RecoverAsync());
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath));
        await first.AssertRestoresAsync(current);
        await other.AssertRestoresAsync(external);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UncommittedLegacyTreeReplayRetainsForeignReplicaAndPendingIntent(bool activeIntent)
    {
        await using var first = new HistoryChainRewriteFixture();
        await using var other = new HistoryChainRewriteFixture();
        await first.InitializeAsync();
        await other.InitializeAsync();
        var external = await other.AddAsync(null, WriteShared);
        first.History.Repository.StorageOwnership = Ownership(first, other);
        var store = new HistoryChainRewriteJournalStore(first.History);
        var operation = HistoryTransactionId.New();
        var payloadDirectory = store.PayloadRoot(operation);
        Directory.CreateDirectory(payloadDirectory);
        var protectedFile = Path.Combine(payloadDirectory, "protected.7z");
        File.Copy(external.Entry.Locator.AbsolutePath, protectedFile);
        var alias = Path.Combine(other.BackupRoot, "registered-elsewhere.7z");
        Assert.IsTrue(CreateHardLinkW(alias, protectedFile, IntPtr.Zero));
        var work = store.WorkRoot(operation);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "scratch"), "remove");
        store.Save(new(operation, null, false, false, [], []));
        var pending = HistoryTransactionJournal.Prepared(HistoryTransactionId.New(), PackId.New(), stagedPayloadCleanupHandles: [alias]);
        if (activeIntent) other.History.Repository.Journals.Save(pending);
        else await RebindAsync(other, external, alias);

        Assert.IsFalse(await store.RecoverAsync());
        Assert.IsTrue(store.SharedStorageProtected);
        Assert.IsTrue(File.Exists(protectedFile));
        Assert.IsFalse(Directory.Exists(work));
        await other.AssertRestoresAsync(external);
        if (activeIntent) other.History.Repository.Journals.Save(pending with { Phase = HistoryTransactionPhase.Complete });
        else await RebindAsync(other, external, external.Entry.Locator.AbsolutePath);
        Assert.IsTrue(await store.RecoverAsync());
        Assert.IsFalse(Directory.Exists(payloadDirectory));
        Assert.IsTrue(File.Exists(alias));
    }

    [TestMethod]
    public async Task AbandonedPublishedArchiveCleanupKeepsForeignLocatorAndAReplacementObject()
    {
        await using var first = new HistoryChainRewriteFixture();
        await using var other = new HistoryChainRewriteFixture();
        await first.InitializeAsync();
        await other.InitializeAsync();
        var external = await other.AddAsync(null, WriteShared);
        Directory.CreateDirectory(first.BackupRoot);
        var published = Path.Combine(first.BackupRoot, "uncommitted.7z");
        File.Copy(external.Entry.Locator.AbsolutePath, published);
        var identity = WindowsRestoreFileSystem.Identity(published);
        await RebindAsync(other, external, published);
        var ownership = Ownership(first, other);
        await ownership.DeleteOwnedArchiveAsync(first.Config, published, identity, default);
        Assert.IsTrue(File.Exists(published));
        await other.AssertRestoresAsync(external);

        await RebindAsync(other, external, external.Entry.Locator.AbsolutePath);
        File.Move(published, published + ".moved");
        File.WriteAllText(published, "replacement");
        await Assert.ThrowsExactlyAsync<IOException>(() => ownership.DeleteOwnedArchiveAsync(first.Config, published, identity, default));
        Assert.AreEqual("replacement", File.ReadAllText(published));
        Assert.IsTrue(File.Exists(published + ".moved"));
    }

    private static HistoryStorageProject Project(HistoryChainRewriteFixture fixture, string root, string slot)
        => new(fixture.Config, fixture.Config.Value, root, fixture.History.Repository.Paths, [new(fixture.Source, slot, fixture.Root)]);
    private static HistoryArchiveStorageOwnership Ownership(HistoryChainRewriteFixture first, HistoryChainRewriteFixture other)
        => new(_ => Task.FromResult<IReadOnlyList<HistoryStorageProject>>([
            Project(first, first.BackupRoot, "first-slot"), Project(other, other.BackupRoot, "other-slot")
        ]));
    private static void WriteShared(string folder)
    {
        var path = Path.Combine(folder, "base.txt");
        File.WriteAllText(path, "shared");
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }
    private static async Task RebindAsync(HistoryChainRewriteFixture fixture, HistoryChainRewriteFixture.Node node, string path)
    {
        var catalog = (await fixture.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        await fixture.History.LocalReplicaCatalogStore.SaveAsync(new(fixture.Config, catalog.CatalogRevision + 1, catalog.Entries.Select(e =>
            e.LocalReplicaId == node.Entry.LocalReplicaId ? e with { Locator = LocalReplicaLocator.ControlledAbsolute(path) } : e)), catalog.CatalogRevision);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string name, string existing, IntPtr attributes);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NewPayloadAndWorkStayInConfiguredDestinationAndCancelOnlyRemovesOwnedTrees(bool redirected)
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a.txt"), "A"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "b.txt"), "B"));
        var destination = Path.Combine(f.Root, "chosen-backup-directory");
        if (redirected)
        {
            var physical = Path.Combine(f.Root, "physical-backups"); Directory.CreateDirectory(physical);
            Directory.CreateSymbolicLink(destination, physical);
        }
        else Directory.CreateDirectory(destination);
        var sentinel = Path.Combine(destination, "user-file.txt");
        File.WriteAllText(sentinel, "keep");
        var plan = await f.Planner.PlanAsync(f.Delete(a) with { BackupRoot = destination });
        var paths = new HistoryChainRewriteJournalStore(f.History, backupRoot: destination);
        string output;
        await using (var prepared = await f.Executor.PrepareAsync(plan))
        {
            output = prepared.Mappings.Single().Path;
            Assert.IsTrue(HistoryRewriteStoragePaths.IsWithin(output, destination));
            Assert.IsTrue(Directory.Exists(paths.WorkRoot(plan.OperationId)));
            Assert.IsFalse(Directory.Exists(Path.Combine(f.History.Repository.Paths.RepositoryRoot, "payloads")));
        }
        Assert.IsFalse(File.Exists(output));
        Assert.IsFalse(Directory.Exists(paths.WorkRoot(plan.OperationId)));
        Assert.AreEqual("keep", File.ReadAllText(sentinel));
        await f.AssertRestoresAsync(a, b);
    }

    [TestMethod]
    public async Task RecoveryUsesJournalDestinationEvenIfConfigurationLaterChanges()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a.txt"), "A"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "b.txt"), "B"));
        var destination = Path.Combine(f.Root, "old-destination");
        var plan = await f.Planner.PlanAsync(f.Delete(a) with { BackupRoot = destination });
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive,
            stage => { if (stage == "before-reclamation") throw new IOException("injected interruption"); });
        string payload;
        await using (var prepared = await executor.PrepareAsync(plan))
        {
            payload = prepared.Mappings.Single().Path;
            Assert.IsTrue((await executor.CommitAsync(prepared)).CleanupPending);
        }
        var journal = JsonSerializer.Deserialize<HistoryChainRewriteJournal>(File.ReadAllText(
            Path.Combine(f.History.Repository.Paths.LocalStateRoot, "chain-rewrites", plan.OperationId + ".json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var unrelated = Path.Combine(f.Root, "new-destination");
        var otherStore = new HistoryChainRewriteJournalStore(f.History, backupRoot: unrelated);
        Directory.CreateDirectory(otherStore.WorkRoot(plan.OperationId));
        var sentinel = Path.Combine(otherStore.WorkRoot(plan.OperationId), "keep.txt");
        File.WriteAllText(sentinel, "other operation location");
        Assert.IsTrue(await otherStore.FinishAsync(journal));
        Assert.IsTrue(File.Exists(sentinel));
        Assert.IsTrue(File.Exists(payload));
        Assert.IsFalse(Directory.Exists(new HistoryChainRewriteJournalStore(f.History, backupRoot: destination).WorkRoot(plan.OperationId)));
        await f.RestartAsync();
        await f.AssertRestoresAsync(b);
    }

    [TestMethod]
    public async Task OldJournalWithoutDestinationStillCleansOnlyLegacyStaging()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var id = HistoryTransactionId.New();
        var legacy = new HistoryChainRewriteJournalStore(f.History);
        Directory.CreateDirectory(legacy.WorkRoot(id));
        Directory.CreateDirectory(legacy.PayloadRoot(id));
        File.WriteAllText(Path.Combine(legacy.PayloadRoot(id), "staged.7z"), "not committed");
        var json = JsonSerializer.Serialize(new { operationId = id, packId = (string?)null, stateApplied = false,
            complete = false, retiredFiles = Array.Empty<object>(), mappings = Array.Empty<object>(), verifiedFiles = Array.Empty<object>() });
        var old = JsonSerializer.Deserialize<HistoryChainRewriteJournal>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var current = new HistoryChainRewriteJournalStore(f.History, backupRoot: f.BackupRoot);
        Directory.CreateDirectory(current.PayloadRoot(id));
        var sentinel = Path.Combine(current.PayloadRoot(id), "keep.7z");
        File.WriteAllText(sentinel, "new storage must not be touched");
        Assert.IsTrue(await current.FinishAsync(old));
        Assert.IsFalse(Directory.Exists(legacy.PayloadRoot(id)));
        Assert.IsFalse(Directory.Exists(legacy.WorkRoot(id)));
        Assert.IsTrue(File.Exists(sentinel));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacyPayloadRelocationPreservesBaselineAndRestoresAfterCommitOrRecovery(bool interrupt)
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllBytes(Path.Combine(p, "base.bin"), new byte[10000]));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "b.txt"), "B"));
        var c = await f.AddAsync(b, p => File.WriteAllText(Path.Combine(p, "c.txt"), "C"));
        var d = await f.AddAsync(c, p => File.WriteAllText(Path.Combine(p, "d.txt"), "D"));
        a = await PutInLegacyStorageAsync(f, a);
        d = await PutInLegacyStorageAsync(f, d);
        var files = d.Tree.Files.ToImmutableSortedDictionary(p => p.Key,
            p => new SourceCaptureFileState(p.Value.Length, p.Value.LastWriteUtc), StringComparer.Ordinal);
        await f.History.CaptureBaselines.SaveAsync(f.Source, new(-1, d.Entry.Locator.AbsolutePath, 3, files, d.Version.EffectiveSourceBoundaryFingerprint),
            d.Version.VersionId, d.Representation);
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive,
            stage => { if (interrupt && stage == "pack-installed") throw new IOException("injected interruption"); });
        var plan = await f.Planner.PlanAsync(f.Delete(b));
        await using (var prepared = await executor.PrepareAsync(plan))
        {
            Assert.IsTrue(prepared.Mappings.All(m => HistoryRewriteStoragePaths.IsWithin(m.Path, f.BackupRoot)));
            Assert.IsTrue(File.Exists(a.Entry.Locator.AbsolutePath));
            Assert.IsTrue(File.Exists(d.Entry.Locator.AbsolutePath));
            var result = await executor.CommitAsync(prepared);
            Assert.IsTrue(result.Committed, result.Diagnostic);
            Assert.AreEqual(interrupt, result.CleanupPending);
        }
        await f.RestartAsync();
        var catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        Assert.IsTrue(catalog.Entries.All(e => HistoryRewriteStoragePaths.IsWithin(e.Locator.AbsolutePath, f.BackupRoot)));
        if (interrupt)
        {
            Assert.IsTrue(File.Exists(a.Entry.Locator.AbsolutePath), "Ordinary restart must defer physical reclamation.");
            await new HistoryChainRewriteJournalStore(f.History).RecoverAsync();
        }
        Assert.IsFalse(File.Exists(a.Entry.Locator.AbsolutePath));
        Assert.IsFalse(File.Exists(d.Entry.Locator.AbsolutePath));
        var baseline = (await f.History.CaptureBaselines.LoadAsync(f.Source))!;
        Assert.IsTrue(HistoryRewriteStoragePaths.IsWithin(baseline.PayloadPath, f.BackupRoot));
        CollectionAssert.AreEqual(files.ToArray(), baseline.FileStates.ToArray());
        await f.AssertRestoresAsync(a, c, d);
    }

    [TestMethod]
    public async Task MigrationFailureAndCancellationKeepOriginalBytesAndCatalog()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a.txt"), "A"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "b.txt"), "B"));
        a = await PutInLegacyStorageAsync(f, a);
        var catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        var plan = await f.Planner.PlanAsync(f.Delete(b));
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive,
            stage => { if (stage == "payload-relocated") throw new IOException("copy failed"); });
        await Assert.ThrowsAsync<IOException>(() => executor.PrepareAsync(plan));
        await using (var prepared = await f.Executor.PrepareAsync(plan))
            Assert.HasCount(1, prepared.Mappings);
        Assert.AreEqual(catalog.CatalogRevision, (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!.CatalogRevision);
        Assert.IsTrue(File.Exists(a.Entry.Locator.AbsolutePath));
        await f.AssertRestoresAsync(a, b);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("relative-directory")]
    public async Task MissingOrRelativeDestinationNeverFallsBackToApplicationData(string? destination)
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a.txt"), "A"));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Planner.PlanAsync(f.Delete(a) with { BackupRoot = destination }));
        Assert.IsTrue(File.Exists(a.Entry.Locator.AbsolutePath));
    }

    [TestMethod]
    public async Task UnwritableDestinationNeverCreatesApplicationDataPayloads()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a.txt"), "A"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "b.txt"), "B"));
        var destination = Path.Combine(f.Root, "blocked-by-file");
        File.WriteAllText(destination, "keep this user file");
        var plan = await f.Planner.PlanAsync(f.Delete(a) with { BackupRoot = destination });
        await Assert.ThrowsAsync<IOException>(() => f.Executor.PrepareAsync(plan));
        Assert.AreEqual("keep this user file", File.ReadAllText(destination));
        Assert.IsFalse(Directory.Exists(Path.Combine(f.History.Repository.Paths.RepositoryRoot, "payloads")));
        await f.AssertRestoresAsync(a, b);
    }

    internal static async Task<HistoryChainRewriteFixture.Node> PutInLegacyStorageAsync(HistoryChainRewriteFixture f, HistoryChainRewriteFixture.Node node)
    {
        var path = Path.Combine(f.History.Repository.Paths.RepositoryRoot, "payloads", "rewrite-" + HistoryTransactionId.New(),
            node.Representation.RepresentationId.ToString(), "payload.7z");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(node.Entry.Locator.AbsolutePath, path);
        var replacement = new LocalReplicaCatalogEntry(node.Entry.RepresentationId, node.Entry.LocalReplicaId,
            LocalReplicaLocator.ControlledAbsolute(path), node.Entry.RegisteredAtUtc);
        var catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        await f.History.LocalReplicaCatalogStore.SaveAsync(new(f.Config, catalog.CatalogRevision + 1,
            catalog.Entries.Select(e => e.LocalReplicaId == node.Entry.LocalReplicaId ? replacement : e)), catalog.CatalogRevision);
        return node with { Entry = replacement };
    }
}
