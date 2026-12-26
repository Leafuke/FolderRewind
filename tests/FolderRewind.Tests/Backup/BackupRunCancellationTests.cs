using FolderRewind.History.Capture;
using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class BackupRunCancellationTests
{
    [TestMethod]
    public async Task CancellationIsAvailableOnlyInCapture()
    {
        await using var run = new BackupRunCancellation();
        Assert.IsFalse(run.TryRequestCancellation());
        run.BeginCapture();
        Assert.IsTrue(run.TryBeginCommit());
        Assert.IsFalse(run.TryRequestCancellation());
        Assert.IsFalse(run.Token.IsCancellationRequested);
    }

    [TestMethod]
    public async Task ConcurrentCancelAndCommitHaveOneWinner()
    {
        await using var run = new BackupRunCancellation();
        run.BeginCapture();
        using var start = new Barrier(2);
        var cancel = Task.Run(() => { start.SignalAndWait(); return run.TryRequestCancellation(); });
        var commit = Task.Run(() => { start.SignalAndWait(); return run.TryBeginCommit(); });
        await Task.WhenAll(cancel, commit);

        Assert.AreNotEqual(cancel.Result, commit.Result);
        Assert.AreEqual(cancel.Result, run.Token.IsCancellationRequested);
        Assert.AreEqual(cancel.Result ? BackupRunStage.Canceling : BackupRunStage.Committing, run.Stage);
        Assert.IsFalse(run.TryRequestCancellation());
        Assert.IsFalse(run.TryBeginCommit());
    }

    [TestMethod]
    public async Task RollbackReportsBlockedCleanupAndStillRemovesOtherUncommittedOutput()
    {
        var errors = new List<Exception>();
        var failure = new IOException("Archive in use.");
        var removed = false;
        var handles = new[] { new CleanupHandle(() => throw failure), new CleanupHandle(() => removed = true) };

        Assert.IsFalse(await BackupCaptureRollback.RunAsync([], handles, errors.Add));
        Assert.AreSame(failure, errors.Single());
        Assert.IsTrue(removed);
    }

    private sealed class CleanupHandle(Action cleanup) : ICaptureCleanupHandle
    {
        public ValueTask CleanupAsync(CancellationToken cancellationToken)
        {
            Assert.IsFalse(cancellationToken.CanBeCanceled);
            cleanup();
            return ValueTask.CompletedTask;
        }
    }
}
