using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class HistoryCleanupCoordinatorTests
{
    [TestMethod]
    public async Task MissingProtectedSourceDoesNotBlockIndependentSourceAndSharedDependenciesAreGrouped()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var other = SourceId.New();
        var broken = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "broken.txt"), "A"));
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "old.txt"), "B"), source: other);
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "new.txt"), "C"), source: other);
        foreach (var node in f.Nodes) await f.RecordBackupAsync(node);
        await f.History.Annotations.SetPinAsync(new(HistoryAnnotationTargetKind.Version, broken.Version.VersionId.Value), true);
        File.Delete(broken.Entry.Locator.AbsolutePath);
        var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.ManualRewrite);
        Assert.AreEqual("Partial", report!.Status);
        Assert.IsTrue(report.HasWarnings, "A partially blocked cleanup must warn the committed backup caller.");
        Assert.AreEqual("Blocked", report.Sources.Single(r => r.SourceId == f.Source.ToString()).Status);
        Assert.AreEqual("Completed", report.Sources.Single(r => r.SourceId == other.ToString()).Status);
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath));
        await f.AssertRestoresAsync(latest);

        var versions = f.Nodes.ToDictionary(n => n.Version.VersionId, n => n.Version);
        var graph = f.Nodes.ToDictionary(n => n.Representation.RepresentationId, n => n.Representation);
        var catalog = new LocalReplicaCatalog(f.Config, 0, f.Nodes.Select(n => n.Entry));
        Assert.HasCount(2, HistoryCleanupCoordinator.GroupSources(versions, graph, catalog));
        var original = latest.Representation;
        graph[original.RepresentationId] = new(original.RepresentationId, original.VersionId, RepresentationKind.CoreSmartDelta,
            original.Format, [broken.Representation.RepresentationId], MaterializationFidelity.Exact, null, null, original.RepresentationSpecificMetadata);
        Assert.HasCount(1, HistoryCleanupCoordinator.GroupSources(versions, graph, catalog), "Cross-source dependency must prevent isolation.");
        graph[original.RepresentationId] = original;
        var shared = new LocalReplicaCatalog(f.Config, 0, [broken.Entry,
            new(original.RepresentationId, LocalReplicaId.New(), broken.Entry.Locator, DateTimeOffset.UtcNow)]);
        Assert.HasCount(1, HistoryCleanupCoordinator.GroupSources(versions, graph, shared), "Shared physical archives must be grouped.");
    }

    [TestMethod]
    public async Task OfflineFullArchivesAreReportedAndReleasedWithoutReconstruction()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "old"));
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "latest"));
        foreach (var node in f.Nodes) await f.RecordBackupAsync(node);
        await f.History.Offline.SetSourceAsync(f.Source, true, default);
        var held = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        var row = held!.Sources.Single();
        Assert.AreEqual("NoWork", held.Status);
        Assert.AreEqual(1, row.ExtraProtected);
        CollectionAssert.Contains(row.ProtectionReasons, "Offline");
        Assert.IsTrue(File.Exists(old.Entry.Locator.AbsolutePath));
        var signals = new List<string>();
        using var subscribed = f.History.ChangeFeed.Subscribe(c =>
        {
            if (c.Kind == FolderRewind.History.Application.HistoryChangeKind.SourceProtectionChanged) signals.AddRange(c.ChangedProtectionSources.Select(id => id.ToString()));
        });
        await f.History.Offline.SetSourceAsync(f.Source, false, default);
        CollectionAssert.AreEqual(new[] { f.Source.ToString() }, signals);
        var freed = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        Assert.AreEqual(1, freed!.Sources.Single().DeletedArchives);
        Assert.AreEqual(0L, freed.Sources.Single().CreatedBytes);
        await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    [DataRow(1)] [DataRow(3)] [DataRow(6)]
    public async Task NoWorkInspectsEachRegistrationOnce(int sourceCount)
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var sources = Enumerable.Range(0, sourceCount).Select(_ => SourceId.New()).ToArray();
        for (int i = 0; i < 12; i++)
        {
            var node = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), i.ToString()), source: sources[i % sourceCount]);
            await f.RecordBackupAsync(node);
        }
        var payloads = new CountingPayloadStore();
        var planner = new HistoryRetentionPlanner(f.History, f.Engine,
            async ct => new FolderRewind.History.Representation.RepresentationEnvironment((await f.History.LocalReplicaCatalogStore.LoadAsync(ct)).Value!.Entries, [], []), payloads);
        var report = await new HistoryCleanupCoordinator(f.History, f.Engine, f.Archive, planner, f.BackupRoot)
            .ExecuteAsync(12, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        Assert.AreEqual("NoWork", report!.Status);
        Assert.AreEqual(12, payloads.Inspections);
    }

    [TestMethod]
    public async Task LockedCommittedFileBlocksOnlyItsSourceDuringJournalRecovery()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "old"));
        var newFull = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "current"));
        await f.RecordBackupAsync(old);
        await f.RecordBackupAsync(newFull);
        var journals = new HistoryChainRewriteJournalStore(f.History);
        using (var locked = new FileStream(old.Entry.Locator.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var first = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
            Assert.AreEqual("Blocked", first!.Sources.Single().Status);
            var pending = await journals.RecoverMaintenanceAsync(new HashSet<string>(), default);
            Assert.AreEqual("ReclamationBlocked", pending.Blocked[f.Source].Code);
            var secondSource = SourceId.New();
            var otherOld = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "another old"), source: secondSource);
            var otherNew = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "another current"), source: secondSource);
            await f.RecordBackupAsync(otherOld);
            await f.RecordBackupAsync(otherNew);
            var second = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly,
                pendingRecovery: pending.Blocked);
            Assert.AreEqual("Partial", second!.Status);
            Assert.IsFalse(File.Exists(otherOld.Entry.Locator.AbsolutePath));
            var unlimited = await f.Cleanup().ExecuteAsync(0, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly,
                pendingRecovery: pending.Blocked);
            Assert.AreEqual("ReclamationBlocked", unlimited!.Sources.Single().Issues.Single().Code);
            await f.AssertRestoresAsync(newFull, otherNew);
        }
        Assert.IsTrue(await journals.RecoverAsync());
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath));
    }

    private sealed class CountingPayloadStore : IHistoryLocalPayloadStore
    {
        private readonly FileSystemHistoryLocalPayloadStore _files = new();
        internal int Inspections { get; private set; }
        public ValueTask<HistoryLocalPayloadInspection> InspectAsync(LocalReplicaCatalogEntry item, CancellationToken token)
        {
            Inspections++;
            return _files.InspectAsync(item, token);
        }
        public ValueTask DeleteAsync(string path, CancellationToken token) => _files.DeleteAsync(path, token);
    }

    [TestMethod]
    public async Task ManualNoWorkSkipsCacheHashAndPostCommitCountsCanBeCanceled()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var bytes = new byte[4 * 1024 * 1024];
        new Random(42).NextBytes(bytes);
        var old = await f.AddAsync(null, p => File.WriteAllBytes(Path.Combine(p, "data"), bytes));
        await f.RecordBackupAsync(old);
        using var limits = HistoryMaintenanceExecution.Enter();
        using var diagnostics = FolderRewind.Services.HistoryOperationDiagnostics.Begin("no-work");
        var noWork = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.ManualRewrite);
        diagnostics.Dispose();
        Assert.AreEqual("NoWork", noWork!.Status);
        Assert.AreEqual(0L, diagnostics.Summary!.Counters.GetValueOrDefault("retention-storage-hash-bytes"));
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "latest"));
        await f.RecordBackupAsync(latest);
        var length = new FileInfo(old.Entry.Locator.AbsolutePath).Length;
        using var cancellation = new CancellationTokenSource();
        using var changed = f.History.ChangeFeed.Subscribe(c =>
        {
            if (c.Kind == FolderRewind.History.Application.HistoryChangeKind.TransactionCommitted) cancellation.Cancel();
        });
        var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.ManualRewrite, token: cancellation.Token);
        Assert.AreEqual("Canceled", report!.Status);
        Assert.IsNull(report.Sources.Single().After);
        Assert.AreEqual(length, report.Sources.Single().ReclaimedBytes);
        Assert.AreEqual(1, report.Sources.Single().DeletedArchives);
        await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    public async Task HealthySourceDrainsWhileBrokenSourceKeepsOneIncidentAcrossRestart()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var damaged = new SourceId(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var healthy = new SourceId(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var broken = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "d"), "broken"), source: damaged);
        await f.History.Annotations.SetPinAsync(new(HistoryAnnotationTargetKind.Version, broken.Version.VersionId.Value), true);
        for (int i = 0; i < 6; i++)
            await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "d"), i.ToString()), source: healthy);
        foreach (var node in f.Nodes) await f.RecordBackupAsync(node);
        var backup = await File.ReadAllBytesAsync(broken.Entry.Locator.AbsolutePath);
        File.Delete(broken.Entry.Locator.AbsolutePath);
        using var limits = HistoryMaintenanceExecution.Enter(new(BatchSize: 1));
        var now = DateTimeOffset.UtcNow;
        HistoryMaintenanceJobStore Open() => new(f.Config.Value, f.History.Repository.Paths.LocalStateRoot);
        var store = Open();
        var job = store.Request("initial", now);
        int alerts = 0;
        foreach (var seconds in new[] { 0, 5, 10, 15, 20, 60, 360 })
        {
            var instant = now.AddSeconds(seconds);
            var deferred = job.GroupFaults.Where(g => g.IsDeferred(instant)).ToDictionary(g => g.GroupId);
            var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly, deferredFaults: deferred);
            job = store.RecordGroupResults(job, report!, instant, out var newlyBlocked);
            alerts += newlyBlocked.Count;
            store = Open();
            job = store.Request("healthy-" + seconds, instant, new HashSet<string> { healthy.ToString() });
        }
        Assert.AreEqual(1, alerts);
        Assert.AreEqual(3, job.GroupFaults.Single().Failures);
        Assert.AreEqual(1, f.Nodes.Count(n => n.Version.SourceId == healthy && File.Exists(n.Entry.Locator.AbsolutePath)));
        await f.AssertRestoresAsync(f.Nodes.Last());
        await File.WriteAllBytesAsync(broken.Entry.Locator.AbsolutePath, backup);
        job = store.Request("reopened", now.AddHours(2), recheckAll: true);
        Assert.IsFalse(job.GroupFaults.Single().IsDeferred(now.AddHours(2)));
        var repaired = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        Assert.IsEmpty(store.RecordGroupResults(job, repaired!, now.AddHours(2), out var afterRepair).GroupFaults);
        Assert.IsEmpty(afterRepair);
    }
}
