using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Merge;
using FolderRewind.History.Storage;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryStoppedCheckoutRecoveryTests
{
    [TestMethod]
    public async Task InterruptedCheckoutKeepsFilesAndJournalUntilOriginalSourceIsProtectedAgain()
    {
        await using var fixture = await RestorePreparationFixture.CreateAsync();
        var binding = new HistoryRestoreSourceBinding(fixture.Source, fixture.Target);
        var file = Path.Combine(fixture.Target, "original.txt");
        var identity = WindowsRestoreFileSystem.Identity(fixture.Target);
        var requirement = new HistoryStoppedRestoreRequirement(fixture.Source, "test.provider", "world",
            binding.Boundary.Fingerprint, fixture.Target, new(identity.Volume, identity.Low, identity.High, true));
        using (var session = new HistoryRestorePreparationSession(fixture.History, fixture.Journals, fixture.Expected, [binding], []))
        {
            var stage = session.CreateStaging(fixture.Source);
            File.WriteAllText(Path.Combine(stage, "original.txt"), "incoming world");
            var prepared = new HistoryRestoreService.PreparedRestoreSource(session.BindSource(binding), fixture.Version,
                MaterializationFidelity.Exact, HistoryRestoreApplyMode.Clean, stage);
            var plan = HistoryRestoreMutationPlanner.Build(session, [prepared], allowDirectorySwap: false);
            var desired = fixture.Expected.WithSourceStates([fixture.Expected.GetSourceState(fixture.Source) with { ContentRealizationId = Guid.NewGuid() }]);
            Assert.ThrowsExactly<InvalidDataException>(() => session.Freeze(plan, fixture.Expected, desired,
                requirement with { SourceId = SourceId.New() }));
            var journal = session.Freeze(plan, fixture.Expected, desired, requirement);
            using (HistoryRestoreFileSystemPlanStore.Execute(plan,
                Path.Combine(fixture.Journals.TransactionDirectory(journal.TransactionId), "restore-progress.bin"), default)) { }
            session.Finish();
        }

        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Journals.RecoverIncompleteAsync(default));
        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Journals.RecoverIncompleteAsync(default,
            (_, _) => throw new IOException("source in use")));
        Assert.AreEqual("incoming world", File.ReadAllText(file));
        Assert.ThrowsExactly<InvalidOperationException>(() => HistoryRestoreTransactionJournalStore.RequireRecovered(fixture.History.Repository.Paths.TransactionsRoot));
        bool releasedAfterRollback = false;
        Assert.IsTrue(await fixture.Journals.RecoverIncompleteAsync(default, (required, _) =>
        {
            Assert.AreEqual(requirement, required);
            return Task.FromResult<IAsyncDisposable>(new Lease(() => releasedAfterRollback = File.ReadAllText(file) == "original world"));
        }));
        Assert.IsTrue(releasedAfterRollback);
        await fixture.AssertRecoveredAsync();
    }

    private sealed class Lease(Action release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { release(); return ValueTask.CompletedTask; }
    }

    [TestMethod]
    public async Task NewCheckoutOnlyRollsForwardAnIntactPublishedDirectory()
    {
        await using var f = await RestorePreparationFixture.CreateAsync();
        var target = Path.Combine(f.Root, "new-world");
        var binding = new HistoryRestoreSourceBinding(f.Source, target);
        var desired = f.Expected.WithSourceStates([f.Expected.GetSourceState(f.Source) with { ContentRealizationId = Guid.NewGuid() }]);
        using (var session = new HistoryRestorePreparationSession(f.History, f.Journals, f.Expected, [binding], []))
        {
            var staging = session.CreateStaging(f.Source);
            File.WriteAllText(Path.Combine(staging, "level.dat"), "original");
            var prepared = new HistoryRestoreService.PreparedRestoreSource(session.BindSource(binding), f.Version,
                MaterializationFidelity.Exact, HistoryRestoreApplyMode.Clean, staging);
            var plan = HistoryRestoreMutationPlanner.Build(session, [prepared], allowDirectorySwap: false, publishNewSourceDirectory: true);
            Assert.HasCount(1, plan.Actions);
            var digest = (await MergeTreeManifest.ReadAsync(staging, _ => true, default)).Digest;
            var journal = session.Freeze(plan, f.Expected, desired, newTreeDigest: digest);
            Assert.AreEqual(4, journal.ProtocolVersion);
            using (HistoryRestoreFileSystemPlanStore.Execute(plan,
                Path.Combine(f.Journals.TransactionDirectory(journal.TransactionId), "restore-progress.bin"), default)) { }
            session.Finish();
        }
        var installed = WindowsRestoreFileSystem.Identity(target);
        var file = Path.Combine(target, "level.dat");
        File.WriteAllText(file, "modified");
        await Assert.ThrowsExactlyAsync<IOException>(() => f.Journals.RecoverIncompleteAsync(default));
        Assert.AreEqual("modified", File.ReadAllText(file));
        Assert.AreEqual(f.Expected.StateRevision, (await f.History.WorkspaceStore.LoadAsync()).Value!.StateRevision);
        File.WriteAllText(file, "original");
        Assert.IsTrue(await f.Journals.RecoverIncompleteAsync(default));
        Assert.AreEqual(desired.StateRevision, (await f.History.WorkspaceStore.LoadAsync()).Value!.StateRevision);
        Assert.AreEqual(installed, WindowsRestoreFileSystem.Identity(target));
    }
}
