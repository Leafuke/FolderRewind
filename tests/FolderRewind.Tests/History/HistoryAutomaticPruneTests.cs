using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class HistoryAutomaticPruneTests
{
    [TestMethod]
    public async Task ReopensAFileOnlyJournalWrittenBeforeNativeWitnesses()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "old"));
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "data"), "latest"));
        foreach (var node in f.Nodes) await f.RecordBackupAsync(node);
        using (var held = new FileStream(old.Entry.Locator.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var pending = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
            Assert.AreEqual("Blocked", pending!.Sources.Single().Status);
        }
        var path = Directory.GetFiles(Path.Combine(f.History.Repository.Paths.LocalStateRoot, "chain-rewrites"), "*.json").Single();
        var journal = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        Assert.IsTrue(journal.Remove("nativeWitnesses"));
        await File.WriteAllTextAsync(path, journal.ToJsonString());
        await f.RestartAsync();
        Assert.IsTrue(await new HistoryChainRewriteJournalStore(f.History).RecoverAsync());
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath));
        await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    public async Task AutomaticPruneKeepsTheRegisteredPathOfARetainedLegacyArchive()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var oldData = new byte[32 * 1024];
        new Random(241).NextBytes(oldData);
        var old = await f.AddAsync(null, p => File.WriteAllBytes(Path.Combine(p, "file"), oldData));
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "retained archive"));
        latest = await HistoryRewriteStorageTests.PutInLegacyStorageAsync(f, latest);
        await f.RecordBackupAsync(old);
        await f.RecordBackupAsync(latest);

        var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);

        Assert.AreEqual("Completed", report!.Status);
        Assert.AreEqual(0L, report.Sources.Sum(s => s.CreatedBytes));
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath));
        var catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        Assert.AreEqual(latest.Entry, catalog.Entries.Single());
        await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    public async Task ExecutorRejectsAnAutomaticPlanWithRewriteStepsBeforeStartingAJournal()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "old"));
        var latest = await f.AddAsync(old, p => File.WriteAllText(Path.Combine(p, "file"), "latest"));
        var plan = await f.Planner.PlanAsync(f.Delete(old) with { ExecutionMode = HistoryCleanupExecutionMode.AutomaticPruneOnly });
        Assert.IsFalse(plan.Steps.IsEmpty);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => f.Executor.PrepareAsync(plan));

        Assert.IsFalse(HistoryChainRewriteJournalStore.HasPending(f.History.Repository.Paths.LocalStateRoot));
        Assert.IsFalse(Directory.Exists(new HistoryChainRewriteJournalStore(f.History, backupRoot: f.BackupRoot).WorkRoot(plan.OperationId)));
        await f.AssertRestoresAsync(old, latest);
    }

    [TestMethod]
    public async Task ManualDeletionWaitsUntilThePendingReclamationNoLongerNeedsItsWitness()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "old"));
        var latest = await f.AddAsync(old, p => File.WriteAllText(Path.Combine(p, "file"), "latest"));
        using var cancel = new CancellationTokenSource();
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive,
            stage => { if (stage == "before-reclamation") cancel.Cancel(); });
        string witness;
        await using (var prepared = await executor.PrepareAsync(await f.Planner.PlanAsync(f.Delete(old))))
        {
            witness = prepared.VerifiedFiles.Single().Path;
            Assert.IsTrue((await executor.CommitAsync(prepared, cancel.Token)).CleanupPending);
        }
        var catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        var entry = catalog.Entries.Single(e => e.Locator.AbsolutePath == witness);
        var delete = new HistoryChainRewriteRequest(HistoryChainRewriteOrigin.Manual, [entry.LocalReplicaId], [latest.Version.VersionId], [],
            BackupRoot: f.BackupRoot, ReleaseTargets: true);

        var blocked = await f.Planner.PlanAsync(delete);

        Assert.Contains(HistoryChainRewriteJournalStore.WitnessProtected, blocked.Blockers);
        Assert.IsTrue(File.Exists(witness));
        Assert.IsTrue(await new HistoryChainRewriteJournalStore(f.History).RecoverAsync());
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath));
        await using var retry = await f.Executor.PrepareAsync(await f.Planner.PlanAsync(delete));
        Assert.IsTrue((await f.Executor.CommitAsync(retry)).Committed);
        Assert.IsFalse(File.Exists(witness));
    }

    [TestMethod]
    public async Task CommitRechecksWitnessProtectionAddedAfterPreparation()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "old"));
        var plan = await f.Planner.PlanAsync(f.Delete(old));
        await using var prepared = await f.Executor.PrepareAsync(plan);
        var committed = (await f.History.Repository.ReadAllPacksAsync()).Single().Pack.PackId;
        var witness = prepared.RetiredFiles.Single();
        new HistoryChainRewriteJournalStore(f.History, backupRoot: f.BackupRoot).Save(new(HistoryTransactionId.New(), committed,
            true, false, [], [], [new(witness.Path, witness.Size, witness.StorageSha256)], f.BackupRoot));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => f.Executor.CommitAsync(prepared));

        Assert.AreEqual(HistoryChainRewriteJournalStore.WitnessProtected, error.Message);
        Assert.IsTrue(File.Exists(witness.Path));
        Assert.AreEqual(old.Entry, (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries.Single());
    }

    [TestMethod]
    public async Task SinglePruneReusesTheProtectedArchiveTestAndDigestThroughPhysicalDeletion()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "retire this"));
        var data = new byte[1024 * 1024];
        new Random(532).NextBytes(data);
        var latest = await f.AddAsync(null, p => File.WriteAllBytes(Path.Combine(p, "file"), data));
        await f.RecordBackupAsync(old);
        await f.RecordBackupAsync(latest);
        var oldLength = new FileInfo(old.Entry.Locator.AbsolutePath).Length;
        var retainedLength = new FileInfo(latest.Entry.Locator.AbsolutePath).Length;

        using var limits = HistoryMaintenanceExecution.Enter();
        using var diagnostics = HistoryOperationDiagnostics.Begin("prune-protected-archive");
        var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        diagnostics.Dispose();

        Assert.AreEqual(1, report!.Sources.Sum(s => s.DeletedArchives));
        var counters = diagnostics.Summary!.Counters;
        Assert.AreEqual(1L, counters.GetValueOrDefault("7z-t"));
        Assert.AreEqual(retainedLength, counters.GetValueOrDefault("archive-bytes-tested"));
        Assert.AreEqual(retainedLength + 2 * oldLength, counters.GetValueOrDefault("retention-storage-hash-bytes"));
        await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    public async Task InterruptedAutomaticReclamationReopensAndVerifiesItsWitnessAfterRestart()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "old"));
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "latest"));
        var path = latest.Entry.Locator.AbsolutePath;
        var original = await File.ReadAllBytesAsync(path);
        var request = new HistoryChainRewriteRequest(HistoryChainRewriteOrigin.Retention, [old.Entry.LocalReplicaId],
            [old.Version.VersionId], [latest.Version.VersionId], BackupRoot: f.BackupRoot)
            { ExecutionMode = HistoryCleanupExecutionMode.AutomaticPruneOnly };
        using var cancel = new CancellationTokenSource();
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive,
            stage => { if (stage == "cache-repaired") cancel.Cancel(); });
        using (var verification = HistoryChainRewriteVerification.Create([path], reuseRetentionWitnesses: true))
        {
            await using var prepared = await executor.PrepareAsync(await f.Planner.PlanAsync(request), null, default, verification);
            Assert.IsTrue((await executor.CommitAsync(prepared, cancel.Token)).CleanupPending);
        }
        await f.RestartAsync();
        var modified = original.ToArray();
        modified[^1] ^= 1;
        await File.WriteAllBytesAsync(path, modified);
        var recovery = new HistoryChainRewriteJournalStore(f.History);
        Assert.IsFalse(await recovery.RecoverAsync());
        Assert.IsTrue(recovery.WitnessVerificationFailed);
        Assert.IsTrue(File.Exists(old.Entry.Locator.AbsolutePath));
        await File.WriteAllBytesAsync(path, original);
        Assert.IsTrue(await recovery.RecoverAsync());
        Assert.IsFalse(recovery.WitnessVerificationFailed);
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath));
        await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    public async Task ActiveIncrementalChainIsDeferredWithoutCreatingReplacement()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "initial"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        foreach (var node in f.Nodes) await f.RecordBackupAsync(node);
        var result = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        Assert.AreEqual("NeedsCompaction", result!.Status); Assert.IsFalse(result.HasWarnings);
        var saved = new HistoryCleanupReportStore(f.History.Repository.Paths.LocalStateRoot).Read();
        Assert.Contains("ChainDependency", saved!.Sources.Single().ProtectionReasons);
        Assert.AreEqual(0L, result.Sources.Sum(s => s.CreatedBytes)); Assert.IsTrue(File.Exists(a.Entry.Locator.AbsolutePath));
        Assert.IsNull(result.Sources.Single().Before); await f.AssertRestoresAsync(a, b);
    }

    [TestMethod]
    [DataRow(false)] [DataRow(true)]
    public async Task IndependentOldChainIsReclaimedWithoutRewritingAndPinKeepsItsClosure(bool pin)
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "old"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "a"), "old latest"));
        var c = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "new full"));
        var d = await f.AddAsync(c, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        foreach (var node in f.Nodes) await f.RecordBackupAsync(node);
        if (pin) await f.History.Annotations.SetPinAsync(new(HistoryAnnotationTargetKind.Version, b.Version.VersionId.Value), true);
        var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        Assert.AreEqual(0L, report!.Sources.Sum(s => s.CreatedBytes));
        Assert.AreEqual(pin, File.Exists(a.Entry.Locator.AbsolutePath)); Assert.AreEqual(pin, File.Exists(b.Entry.Locator.AbsolutePath));
        Assert.IsTrue(File.Exists(c.Entry.Locator.AbsolutePath)); await f.AssertRestoresAsync(d);
        if (pin) await f.AssertRestoresAsync(b);
    }

    [TestMethod]
    public async Task ManualRewriteUnderMaintenanceBudgetReclaimsOldDependencies()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "old"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        foreach (var node in f.Nodes) await f.RecordBackupAsync(node);
        using (HistoryMaintenanceExecution.Enter())
        {
            var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.CountFirst, HistoryCleanupExecutionMode.ManualRewrite);
            Assert.AreEqual("Completed", report!.Status, string.Join(";", report.Sources.SelectMany(s => s.Issues).Select(i => i.Detail)));
            Assert.IsFalse(File.Exists(a.Entry.Locator.AbsolutePath));
        }
        await f.AssertRestoresAsync(b);
    }

    [TestMethod]
    public async Task ClosedIncrementalChainIsPrunedFromLeavesInBoundedBatches()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        HistoryChainRewriteFixture.Node? tip = null;
        for (int i = 0; i < 5; i++)
        {
            var value = i.ToString(); tip = await f.AddAsync(tip, p => File.WriteAllText(Path.Combine(p, "file"), value));
        }
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), "new full"));
        await f.RecordBackupAsync(latest);
        using (HistoryMaintenanceExecution.Enter(new(BatchSize: 2)))
        {
            foreach (int expected in new[] { 2, 2, 1 })
            {
                var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
                Assert.AreEqual(expected, report!.Sources.Sum(s => s.DeletedArchives));
                Assert.AreEqual(0L, report.Sources.Sum(s => s.CreatedBytes));
                await f.AssertRestoresAsync(latest);
            }
        }
        Assert.IsTrue(f.Nodes.Take(5).All(n => !File.Exists(n.Entry.Locator.AbsolutePath)));
    }

    [TestMethod]
    public async Task ArchiveBatchBudgetIsSharedAcrossIndependentSources()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        foreach (var source in new[] { f.Source, SourceId.New() })
            for (int i = 0; i < 3; i++)
            {
                var value = i.ToString();
                var node = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "file"), value), source: source);
                await f.RecordBackupAsync(node);
            }
        using (HistoryMaintenanceExecution.Enter(new(BatchSize: 2)))
        {
            var report = await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
            Assert.AreEqual(2, report!.Sources.Sum(s => s.DeletedArchives));
            Assert.IsTrue(report.Sources.Any(s => s.Status == "Deferred"));
        }
    }

    [TestMethod]
    public async Task UnlimitedRetentionNeverPrunesRegisteredArchives()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "A"));
        var b = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "B"));
        Assert.IsNull(await f.Cleanup().ExecuteAsync(0, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly));
        await f.AssertRestoresAsync(a, b);
    }

    [TestMethod]
    public async Task PureDeletionDoesNotRequireRebuildSpace()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "old"));
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        var plan = await f.Planner.PlanAsync(f.Delete(old)); Assert.IsEmpty(plan.Steps);
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive, availableSpace: _ => 512 * 1024);
        await using var prepared = await executor.PrepareAsync(plan);
        Assert.IsTrue((await executor.CommitAsync(prepared)).Committed);
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath)); await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    public async Task OrdinaryRecoveryAppliesCommittedStateButDefersPhysicalReclamation()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var old = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "old"));
        var latest = await f.AddAsync(old, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        using (var locked = new FileStream(old.Entry.Locator.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await using var prepared = await f.Executor.PrepareAsync(await f.Planner.PlanAsync(f.Delete(old)));
            var committed = await f.Executor.CommitAsync(prepared); Assert.IsTrue(committed.Committed); Assert.IsTrue(committed.CleanupPending);
        }
        var restore = new HistoryRestoreService(f.History, f.Engine,
            async ct => new RepresentationEnvironment((await f.History.LocalReplicaCatalogStore.LoadAsync(ct)).Value!.Entries, [], []),
            new FileSystemHistoryRestoreMutationBackend());
        await restore.RecoverIncompleteAsync();
        Assert.IsTrue(File.Exists(old.Entry.Locator.AbsolutePath)); await f.AssertRestoresAsync(latest);
        await new HistoryChainRewriteJournalStore(f.History).RecoverAsync();
        Assert.IsFalse(File.Exists(old.Entry.Locator.AbsolutePath)); await f.AssertRestoresAsync(latest);
    }

    [TestMethod]
    public async Task CancellationAfterStateCommitDefersBytesWithoutRequiringCriticalRecovery()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "old"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        using var cancellation = new CancellationTokenSource();
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive,
            stage => { if (stage == "cache-repaired") cancellation.Cancel(); });
        await using (var prepared = await executor.PrepareAsync(await f.Planner.PlanAsync(f.Delete(a))))
        {
            var result = await executor.CommitAsync(prepared, cancellation.Token);
            Assert.IsTrue(result.Committed); Assert.IsTrue(result.CleanupPending); Assert.IsFalse(result.RecoveryRequired);
            Assert.IsTrue(File.Exists(a.Entry.Locator.AbsolutePath));
            using var released = new FileStream(prepared.Mappings.Single().Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        await f.AssertRestoresAsync(b);
        await new HistoryChainRewriteJournalStore(f.History).RecoverAsync();
        Assert.IsFalse(File.Exists(a.Entry.Locator.AbsolutePath)); await f.AssertRestoresAsync(b);
    }

    [TestMethod]
    public async Task PendingReclamationWitnessesRemainRootsAfterANewFullCapture()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "old"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        string witness;
        using (var locked = new FileStream(a.Entry.Locator.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await using var prepared = await f.Executor.PrepareAsync(await f.Planner.PlanAsync(f.Delete(a)));
            Assert.IsTrue((await f.Executor.CommitAsync(prepared)).CleanupPending);
            witness = prepared.Mappings.Single().Path;
        }
        var latest = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "independent full"));
        await f.RecordBackupAsync(latest);
        await f.Cleanup().ExecuteAsync(1, 5, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly);
        Assert.IsTrue(File.Exists(witness)); await f.AssertRestoresAsync(b, latest);
        await new HistoryChainRewriteJournalStore(f.History).RecoverAsync();
        Assert.IsFalse(File.Exists(a.Entry.Locator.AbsolutePath));
    }

    [TestMethod]
    public async Task RetainedBytesCannotBeDeletedAfterFinalWitnessCheck()
    {
        await using var f = new HistoryChainRewriteFixture(); await f.InitializeAsync();
        var a = await f.AddAsync(null, p => File.WriteAllText(Path.Combine(p, "a"), "initial"));
        var b = await f.AddAsync(a, p => File.WriteAllText(Path.Combine(p, "a"), "middle"));
        var c = await f.AddAsync(b, p => File.WriteAllText(Path.Combine(p, "a"), "latest"));
        string? replacement = null; bool denied = false;
        var executor = new HistoryChainRewriteExecutor(f.History, f.Engine, f.Archive, stage =>
        {
            if (stage != "before-reclamation" || replacement is null) return;
            try { File.Delete(replacement); } catch (IOException) { denied = true; }
        });
        await using var prepared = await executor.PrepareAsync(await f.Planner.PlanAsync(f.Delete(b)));
        replacement = prepared.Mappings.Single().Path;
        Assert.IsTrue((await executor.CommitAsync(prepared)).Committed); Assert.IsTrue(denied);
        await f.AssertRestoresAsync(c);
    }
}
