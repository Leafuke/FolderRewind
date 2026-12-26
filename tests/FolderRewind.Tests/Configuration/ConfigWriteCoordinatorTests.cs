using FolderRewind.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Concurrent;
using System.Text;

namespace FolderRewind.Tests;

[TestClass]
public sealed class ConfigWriteCoordinatorTests
{
    [TestMethod]
    public async Task SnapshotRequestsCoalesceBeforeCaptureAndWaitForDurability()
    {
        var posted = new List<Action>();
        var values = new List<int>();
        var captures = 0;
        int[]? snapshot = null;
        var disk = new TaskCompletionSource<FolderRewind.Models.ConfigSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new ConfigSnapshotCoordinator<int[]>(posted.Add,
            () => { captures++; return values.ToArray(); },
            (copy, _) => { snapshot = copy; return disk.Task; });
        var requests = Enumerable.Range(0, 50).Select(i => coordinator.EnqueueAsync(() => values.Add(i), true, default)).ToArray();
        Assert.HasCount(1, posted);
        posted[0]();
        Assert.AreEqual(1, captures);
        CollectionAssert.AreEqual(Enumerable.Range(0, 50).ToArray(), snapshot);
        values.Add(999);
        Assert.HasCount(50, snapshot!);
        Assert.IsTrue(requests.All(task => !task.IsCompleted));
        disk.SetResult(new() { Success = true });
        Assert.IsTrue((await Task.WhenAll(requests)).All(result => result.Success));
        coordinator.Seal();
        Assert.IsFalse((await coordinator.EnqueueAsync(null, false, default)).Success);
    }

    [TestMethod]
    public async Task SnapshotCancellationAndFailedMutationDoNotDropFollowingMutation()
    {
        Action? posted = null;
        var state = 0;
        var coordinator = new ConfigSnapshotCoordinator<int>(action => posted = action,
            () => state, (_, _) => Task.FromResult(new FolderRewind.Models.ConfigSaveResult { Success = true }));
        using var cancellation = new CancellationTokenSource();
        var canceled = coordinator.EnqueueAsync(() => state = 100, false, cancellation.Token);
        cancellation.Cancel();
        var failed = coordinator.EnqueueAsync(() => throw new InvalidOperationException("mutation failed"), false, default);
        var succeeded = coordinator.EnqueueAsync(() => state++, false, default);
        posted!();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await canceled);
        Assert.IsFalse((await failed).Success);
        Assert.IsTrue((await succeeded).Success);
        Assert.AreEqual(1, state);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CancellationFromInsideMutationCannotHideWriteResult(bool success)
    {
        using var source = new CancellationTokenSource();
        var write = new TaskCompletionSource<FolderRewind.Models.ConfigSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = new Queue<Action>();
        var value = 0;
        var captured = 0;
        var queue = new ConfigSnapshotCoordinator<int>(posted.Enqueue, () => value,
            (snapshot, _) => { captured = snapshot; return write.Task; });
        var result = queue.EnqueueAsync(() => { value++; source.Cancel(); }, true, source.Token);
        posted.Dequeue()();
        Assert.AreEqual(1, captured);
        Assert.IsFalse(result.IsCompleted);
        write.SetResult(new() { Success = success });
        Assert.AreEqual(success, (await result).Success);
    }

    [TestMethod]
    public async Task SealAndQueuedCancellationNeverApplyRejectedChanges()
    {
        using var source = new CancellationTokenSource();
        var posted = new Queue<Action>();
        var value = 0;
        var writes = new List<int>();
        var queue = new ConfigSnapshotCoordinator<int>(posted.Enqueue, () => value,
            (snapshot, _) => { writes.Add(snapshot); return Task.FromResult(new FolderRewind.Models.ConfigSaveResult { Success = true }); });
        var canceled = queue.EnqueueAsync(() => value++, false, source.Token);
        source.Cancel();
        var ok = queue.EnqueueAsync(null, true, default);
        queue.Seal();
        Assert.IsTrue(canceled.IsCanceled);
        Assert.IsTrue((await ok).Success);
        Assert.IsFalse((await queue.EnqueueAsync(() => value++, false, default)).Success);
        posted.Dequeue()();
        Assert.AreEqual(0, value);
        CollectionAssert.AreEqual(new[] { 0 }, writes);
    }

    [TestMethod]
    public async Task FailedBatchCompensatesInReverseWithoutOverwritingLaterEdits()
    {
        var posted = new ConcurrentQueue<Action>();
        var pending = new TaskCompletionSource<FolderRewind.Models.ConfigSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<(int A, int B, int C)>();
        int a = 1, b = 1, c = 1;
        var queue = new ConfigSnapshotCoordinator<(int, int, int)>(posted.Enqueue, () => (a, b, c),
            (snapshot, _) =>
            {
                writes.Add(snapshot);
                return writes.Count == 1 ? pending.Task : Task.FromResult(new FolderRewind.Models.ConfigSaveResult { Success = true });
            });
        var first = queue.EnqueueEditAsync(edit =>
        {
            edit.Set(() => a, v => a = v, 2);
            edit.Set(() => b, v => b = v, 2);
        }, true, default);
        var second = queue.EnqueueEditAsync(edit => edit.Set(() => a, v => a = v, 3), true, default);
        Assert.IsTrue(posted.TryDequeue(out var drain));
        drain();
        queue.Seal();
        b = 4;
        c = 5;
        pending.SetResult(new() { Exception = new IOException("unavailable") });
        Assert.IsTrue(SpinWait.SpinUntil(() => !posted.IsEmpty, TimeSpan.FromSeconds(5)));
        Assert.IsTrue(posted.TryDequeue(out var compensate));
        compensate();
        await queue.WaitForPendingAsync();
        Assert.IsFalse((await first).Success);
        Assert.IsFalse((await second).Success);
        CollectionAssert.AreEqual(new[] { (3, 2, 1), (1, 4, 5) }, writes);
        Assert.AreEqual((1, 4, 5), (a, b, c));
    }

    [TestMethod]
    public async Task ConsecutiveFailedEditsCannotRestoreEachOthersProvisionalValues()
    {
        var firstWrite = new TaskCompletionSource<FolderRewind.Models.ConfigSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWrite = new TaskCompletionSource<FolderRewind.Models.ConfigSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentQueue<int>();
        var state = 1;
        var queue = new ConfigSnapshotCoordinator<int>(action => action(), () => state,
            (value, publish) =>
            {
                writes.Enqueue(value);
                if (!publish) return Task.FromResult(new FolderRewind.Models.ConfigSaveResult { Success = true });
                return value == 2 ? firstWrite.Task : secondWrite.Task;
            });
        var first = queue.EnqueueEditAsync(edit => edit.Set(() => state, v => state = v, 2), true, default);
        var second = queue.EnqueueEditAsync(edit => edit.Set(() => state, v => state = v, 3), true, default);
        queue.Seal();
        firstWrite.SetResult(new() { Exception = new IOException("disk") });
        Assert.IsFalse((await first.WaitAsync(TimeSpan.FromSeconds(5))).Success);
        secondWrite.SetResult(new() { Exception = new IOException("disk") });
        await queue.WaitForPendingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse((await second).Success);
        Assert.AreEqual(1, state);
        Assert.AreEqual(1, writes.Last());
    }

    [TestMethod]
    public async Task FailedMutationAndFailedCompensationRemainObservable()
    {
        var value = 1;
        var queue = new ConfigSnapshotCoordinator<int>(action => action(), () => value,
            (_, _) => Task.FromResult(new FolderRewind.Models.ConfigSaveResult { Exception = new IOException("disk") }));
        var failed = await queue.EnqueueEditAsync(edit =>
        {
            edit.Set(() => value, v => value = v, 2);
            throw new InvalidOperationException("validation");
        }, false, default);
        Assert.IsInstanceOfType<InvalidOperationException>(failed.Exception);
        Assert.AreEqual(1, value);
        var uncertain = await queue.EnqueueEditAsync(edit => edit.Set(() => value, v => value = v, 3), false, default);
        Assert.IsInstanceOfType<ConfigEditRollbackException>(uncertain.Exception);
        Assert.AreEqual(1, value);
    }

    [TestMethod]
    public async Task ConcurrentRequestsPersistLatestRevisionWithoutOverlappingWrites()
    {
        var writes = new ConcurrentQueue<string>();
        var activeWriters = 0;
        var maximumActiveWriters = 0;
        var savedEvents = 0;

        await using var coordinator = new ConfigWriteCoordinator(
            async (payload, cancellationToken) =>
            {
                var active = Interlocked.Increment(ref activeWriters);
                maximumActiveWriters = Math.Max(maximumActiveWriters, active);
                try
                {
                    await Task.Delay(5, cancellationToken);
                    writes.Enqueue(Encoding.UTF8.GetString(payload.Span));
                }
                finally
                {
                    Interlocked.Decrement(ref activeWriters);
                }
            },
            () => Interlocked.Increment(ref savedEvents));

        var requests = Enumerable.Range(1, 50)
            .Select(revision => coordinator.EnqueueAsync(
                Encoding.UTF8.GetBytes(revision.ToString()),
                publishSavedEvent: true))
            .ToArray();

        var results = await Task.WhenAll(requests);
        await coordinator.FlushAsync();

        Assert.IsTrue(results.All(result => result.Success));
        Assert.AreEqual(1, maximumActiveWriters);
        Assert.AreEqual("50", writes.Last());
        Assert.AreEqual(50, coordinator.PersistedRevision);
        Assert.IsGreaterThanOrEqualTo(1, savedEvents);
        Assert.IsLessThanOrEqualTo(50, writes.Count);
    }

    [TestMethod]
    public async Task FailedWriteCompletesEveryCoalescedRequestWithFailure()
    {
        var expected = new IOException("disk unavailable");
        await using var coordinator = new ConfigWriteCoordinator(
            (_, _) => Task.FromException(expected));

        var requests = Enumerable.Range(0, 8)
            .Select(index => coordinator.EnqueueAsync([(byte)index], publishSavedEvent: false))
            .ToArray();

        var results = await Task.WhenAll(requests);

        Assert.IsTrue(results.All(result => !result.Success));
        Assert.IsTrue(results.All(result => ReferenceEquals(expected, result.Exception)));
        Assert.AreEqual(0, coordinator.PersistedRevision);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WriterCancellationDuringIoCannotMaskDurableResult(bool success)
    {
        using var cancellation = new CancellationTokenSource();
        var events = 0;
        await using var coordinator = new ConfigWriteCoordinator((_, token) =>
        {
            cancellation.Cancel();
            return success ? Task.CompletedTask : Task.FromException(new IOException("disk unavailable"));
        }, () => events++);

        var result = await coordinator.EnqueueAsync([1], publishSavedEvent: true, cancellation.Token);
        Assert.AreEqual(success, result.Success);
        Assert.AreEqual(success ? 1 : 0, events);
        Assert.AreEqual(success ? 1L : 0L, coordinator.PersistedRevision);
        if (!success) Assert.IsInstanceOfType<IOException>(result.Exception);
    }

    [TestMethod]
    public async Task CanceledQueuedRequestDoesNotPreventFollowingWrite()
    {
        var persisted = new ConcurrentQueue<byte>();
        await using var coordinator = new ConfigWriteCoordinator(
            (payload, _) =>
            {
                persisted.Enqueue(payload.Span[0]);
                return Task.CompletedTask;
            });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await coordinator.EnqueueAsync([1], publishSavedEvent: false, cancellation.Token));
        var result = await coordinator.EnqueueAsync([2], publishSavedEvent: false);
        await coordinator.FlushAsync();

        Assert.IsTrue(result.Success);
        Assert.AreEqual((byte)2, persisted.Last());
    }
}
