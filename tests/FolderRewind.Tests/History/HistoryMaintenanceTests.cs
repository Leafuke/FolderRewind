using FolderRewind.History.Retention;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryMaintenanceTests
{
    private string root = null!;
    [TestInitialize] public void Initialize() => root = Path.Combine(Path.GetTempPath(), "fr-maintenance-" + Guid.NewGuid().ToString("N"));
    [TestCleanup] public void Cleanup() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    private HistoryMaintenanceJobStore Store(string id = "project") => new(id, Path.Combine(root, id));
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }
    private static HistoryMaintenanceActivity Idle() => new(TimeSpan.FromMinutes(5), 5, 0);
    private static async Task Samples(HistoryMaintenanceCoordinator coordinator)
    { for (int i = 0; i < 3; i++) await coordinator.RunOnceAsync(); }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BrokenQueueIsIsolatedDuringYieldOrProgressAndCanBeRetriedAfterRepair(bool failDuringProgress)
    {
        var first = Store("first");
        var second = Store("second");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processed = new List<string>();
        HistoryMaintenanceJob? fault = null;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false, async (job, progress, token) =>
        {
            if (job.ConfigId == first.ConfigId && started.TrySetResult())
            {
                if (failDuringProgress)
                {
                    await advance.Task.WaitAsync(token);
                    progress.Report("reclaiming");
                }
                else await Task.Delay(Timeout.InfiniteTimeSpan, token);
                token.ThrowIfCancellationRequested();
            }
            processed.Add(job.ConfigId);
            return HistoryMaintenanceState.Completed;
        });
        coordinator.Changed += job =>
        {
            if (job.State == HistoryMaintenanceState.NeedsAttention) fault = job;
        };
        var original = coordinator.Request(first, "capture");
        coordinator.Resume(first.ConfigId, immediately: true);
        var running = coordinator.RunOnceAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var path = Path.Combine(root, first.ConfigId, "maintenance-job.json");
        var persisted = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, "{");
        if (failDuringProgress) advance.SetResult();
        else coordinator.RequestYield();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(fault);
        Assert.AreEqual(original.JobId, fault.JobId);
        Assert.AreEqual(original.RequestedGeneration, fault.RequestedGeneration);
        Assert.AreEqual("{", await File.ReadAllTextAsync(path));

        coordinator.Request(second, "capture");
        coordinator.Resume(second.ConfigId, immediately: true);
        await coordinator.RunOnceAsync();
        CollectionAssert.AreEqual(new[] { second.ConfigId }, processed);
        await File.WriteAllTextAsync(path, persisted);
        coordinator.Resume(first.ConfigId, immediately: true);
        await coordinator.RunOnceAsync();
        CollectionAssert.AreEqual(new[] { second.ConfigId, first.ConfigId }, processed);
        Assert.AreEqual(original.RequestedGeneration, first.Read().ProcessedGeneration);
    }

    [TestMethod]
    public async Task StartDuringTimedOutShutdownResumesAfterTheOldWorkerDrains()
    {
        var store = Store();
        var enteredCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false, async (_, _, token) =>
        {
            if (++attempts == 1)
            {
                enteredCommit.SetResult();
                await releaseCommit.Task;
                token.ThrowIfCancellationRequested();
            }
            return HistoryMaintenanceState.Completed;
        });
        coordinator.Changed += job =>
        {
            if (job.State == HistoryMaintenanceState.Completed) finished.TrySetResult();
        };
        var queued = coordinator.Request(store, "capture");
        coordinator.Resume(store.ConfigId, immediately: true);
        coordinator.Start();
        try
        {
            await enteredCommit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopping = coordinator.StopAsync();
            await Assert.ThrowsExactlyAsync<TimeoutException>(
                () => stopping.WaitAsync(TimeSpan.FromMilliseconds(25)));
            coordinator.Start();
            coordinator.Start();
            // Force the existing demand to be eligible on the new worker's first pass.
            coordinator.Resume(store.ConfigId, immediately: true);
            Assert.AreEqual(1, attempts);
        }
        finally { releaseCommit.TrySetResult(); }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(2, attempts);
        Assert.AreEqual(queued.RequestedGeneration, store.Read().ProcessedGeneration);
    }

    [TestMethod]
    public async Task MaintenanceCpuCapAndPriorityApplyToChildOnly()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows Job Object integration test.");
        var hostPriority = System.Diagnostics.Process.GetCurrentProcess().PriorityClass;
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command", "Start-Sleep -Seconds 30" }) start.ArgumentList.Add(argument);
        using var child = System.Diagnostics.Process.Start(start)!;
        try
        {
            using var profile = HistoryMaintenanceExecution.Enter();
            using var budget = HistoryMaintenanceExecution.Limit(child);
            Assert.IsInstanceOfType<Microsoft.Win32.SafeHandles.SafeFileHandle>(budget);
            Assert.IsTrue(QueryInformationJobObject((Microsoft.Win32.SafeHandles.SafeFileHandle)budget, 15, out var limit,
                (uint)System.Runtime.InteropServices.Marshal.SizeOf<CpuLimit>(), out _));
            Assert.AreEqual(5u, limit.Flags); Assert.AreEqual(2000u, limit.Rate);
            Assert.AreEqual(System.Diagnostics.ProcessPriorityClass.BelowNormal, child.PriorityClass);
            Assert.AreEqual(hostPriority, System.Diagnostics.Process.GetCurrentProcess().PriorityClass);
        }
        finally { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CpuLimit { public uint Flags, Rate; }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(Microsoft.Win32.SafeHandles.SafeFileHandle job, int informationClass,
        out CpuLimit information, uint length, out uint returned);

    [TestMethod]
    public async Task ShutdownPersistsDemandAndWorkerDoesNotInheritCallerBudget()
    {
        var clock = new Clock(); var store = Store(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false, async (_, _, token) =>
        {
            Assert.IsNull(HistoryMaintenanceExecution.Current);
            started.SetResult(); await Task.Delay(Timeout.Infinite, token); return HistoryMaintenanceState.Completed;
        }, clock);
        coordinator.Request(store, "capture"); coordinator.Resume(store.ConfigId, immediately: true);
        using (HistoryMaintenanceExecution.Enter(new(CpuPercent: 70))) coordinator.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(Store().Read().HasPending);
        Assert.AreEqual(HistoryMaintenanceState.WaitingForIdle, Store().Read().State);
    }

    [TestMethod]
    public async Task HighLoadYieldsAfterThreeSamplesAndUnavailableProbeYieldsImmediately()
    {
        var clock = new Clock(); var store = Store(); var sample = Idle();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var coordinator = new HistoryMaintenanceCoordinator(() => sample, () => false, async (_, _, token) =>
        { started.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return HistoryMaintenanceState.Completed; }, clock);
        coordinator.Request(store, "capture"); clock.Advance(120); coordinator.ObserveActivity(); coordinator.ObserveActivity();
        var running = coordinator.RunOnceAsync(); await started.Task;
        sample = new(TimeSpan.FromMinutes(5), 80, 3);
        coordinator.ObserveActivity(); coordinator.ObserveActivity(); Assert.IsFalse(running.IsCompleted);
        coordinator.ObserveActivity(); await running.WaitAsync(TimeSpan.FromSeconds(5));
        sample = Idle(); coordinator.ObserveActivity(); coordinator.ObserveActivity();
        running = coordinator.RunOnceAsync();
        sample = new(TimeSpan.FromMinutes(5), 0, 0, false); coordinator.ObserveActivity();
        await running.WaitAsync(TimeSpan.FromSeconds(5)); Assert.IsTrue(store.Read().HasPending);
    }

    [TestMethod]
    public async Task StorageHashBudgetPreservesDigestAndSupportsPromptCancellation()
    {
        var bytes = new byte[262144]; new Random(29).NextBytes(bytes);
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        using (HistoryMaintenanceExecution.Enter(new(HashBytesPerSecond: 262144)))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var stream = new MemoryStream(bytes);
            Assert.AreEqual(expected, await HistoryMaintenanceExecution.HashAsync(stream, default));
            Assert.IsTrue(watch.Elapsed >= TimeSpan.FromMilliseconds(850), "Managed hashing must obey its byte-rate budget.");
        }
        using (HistoryMaintenanceExecution.Enter(new(HashBytesPerSecond: 1024)))
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            using var stream = new MemoryStream(bytes);
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await HistoryMaintenanceExecution.HashAsync(stream, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.IsNull(HistoryMaintenanceExecution.Current);
    }

    [TestMethod]
    public async Task IndependentStoreInstancesDoNotLoseConcurrentRequestsOrCompletion()
    {
        var clock = new Clock(); var original = Store(); original.Request("initial", clock.GetUtcNow());
        var requests = Enumerable.Range(0, 40).Select(i => Task.Run(() => Store().Request("capture-" + i, clock.GetUtcNow()))).ToArray();
        var completion = Task.Run(() => Store().Update(j => j with { ProcessedGeneration = 1 }));
        await Task.WhenAll(requests.Append(completion));
        Assert.AreEqual(41L, original.Read().RequestedGeneration);
        Assert.AreEqual(1L, original.Read().ProcessedGeneration);
    }

    [TestMethod]
    public async Task CapturesCoalesceWithoutMovingDeadlineAndOnlyRunWhenIdle()
    {
        var clock = new Clock(); var store = Store(); int calls = 0; bool idle = false;
        await using var coordinator = new HistoryMaintenanceCoordinator(() => idle ? Idle() : new(default, 90, 5), () => false,
            (_, _, _) => { calls++; return Task.FromResult(HistoryMaintenanceState.Completed); }, clock);
        var first = coordinator.Request(store, "capture-one"); clock.Advance(60);
        var second = coordinator.Request(store, "capture-two");
        Assert.AreEqual(first.NotBeforeUtc, second.NotBeforeUtc); Assert.AreEqual(first.JobId, second.JobId);
        Assert.AreEqual(2L, second.RequestedGeneration);
        coordinator.Request(store, "capture-two"); Assert.AreEqual(2L, store.Read().RequestedGeneration);
        clock.Advance(90); await Samples(coordinator); Assert.AreEqual(0, calls);
        idle = true; await Samples(coordinator); Assert.AreEqual(1, calls);
        Assert.AreEqual(2L, store.Read().ProcessedGeneration); Assert.IsFalse(store.Read().HasPending);
    }

    [TestMethod]
    public async Task PausedRequestSurvivesReloadAndNewCapturesUntilExplicitResume()
    {
        var clock = new Clock(); var store = Store(); int calls = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false,
            (_, _, _) => { calls++; return Task.FromResult(HistoryMaintenanceState.Completed); }, clock);
        coordinator.Request(store, "one"); coordinator.Pause(store.ConfigId);
        coordinator.Request(store, "two"); clock.Advance(300); await Samples(coordinator);
        Assert.AreEqual(0, calls); Assert.AreEqual(HistoryMaintenanceState.Paused, Store().Read().State);
        coordinator.Resume(store.ConfigId, immediately: true); await coordinator.RunOnceAsync();
        Assert.AreEqual(1, calls); Assert.AreEqual(2L, store.Read().ProcessedGeneration);
    }

    [TestMethod]
    public async Task PauseAtPreparationPreventsBackendExecution()
    {
        var clock = new Clock(); var store = Store(); int calls = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false,
            (_, _, _) => { calls++; return Task.FromResult(HistoryMaintenanceState.Completed); }, clock);
        coordinator.Changed += job => { if (job.State == HistoryMaintenanceState.Preparing) coordinator.Pause(job.ConfigId); };
        coordinator.Request(store, "capture"); clock.Advance(120); await Samples(coordinator);
        Assert.AreEqual(0, calls); Assert.IsTrue(store.Read().HasPending);
        Assert.AreEqual(HistoryMaintenanceState.Paused, store.Read().State);
    }

    [TestMethod]
    [DataRow(HistoryMaintenanceState.WaitingForCloud)]
    [DataRow(HistoryMaintenanceState.WaitingForAuthorization)]
    public async Task ReleasingProtectionRetriesSameGenerationWithoutAnotherBackup(HistoryMaintenanceState waiting)
    {
        var clock = new Clock(); var store = Store(); bool held = true; int calls = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false,
            (_, _, _) => { calls++; return Task.FromResult(held ? waiting : HistoryMaintenanceState.Completed); }, clock);
        coordinator.Request(store, "capture"); clock.Advance(120); await Samples(coordinator);
        Assert.AreEqual(1, calls); Assert.IsTrue(store.Read().HasPending);
        await coordinator.RunOnceAsync(); Assert.AreEqual(1, calls);
        held = false; coordinator.Wake(store.ConfigId); await coordinator.RunOnceAsync();
        Assert.AreEqual(2, calls); Assert.AreEqual(1L, store.Read().RequestedGeneration);
        Assert.IsFalse(store.Read().HasPending);
    }

    [TestMethod]
    public async Task CloudReleaseWhileTheAttemptIsPreparingIsRemembered()
    {
        var store = Store();
        var observedHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Clock();
        int attempts = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false, async (_, _, token) =>
        {
            if (++attempts != 1) return HistoryMaintenanceState.Completed;
            observedHeld.SetResult();
            await reportWaiting.Task.WaitAsync(token);
            return HistoryMaintenanceState.WaitingForCloud;
        }, clock);
        coordinator.Request(store, "capture");
        coordinator.ObserveActivity();
        coordinator.ObserveActivity();
        clock.Advance(120);
        var attempt = coordinator.RunOnceAsync();
        await observedHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.Wake(store.ConfigId);
        reportWaiting.SetResult();
        await attempt.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HistoryMaintenanceState.WaitingForCloud, store.Read().State);
        Assert.AreEqual(clock.GetUtcNow(), store.Read().NotBeforeUtc);

        await coordinator.RunOnceAsync();
        coordinator.Wake(store.ConfigId);
        Assert.AreEqual(2, attempts);
        Assert.AreEqual(1L, store.Read().ProcessedGeneration);
        Assert.AreEqual(1L, store.Read().RequestedGeneration);
    }

    [TestMethod]
    public async Task ForegroundYieldReleasesSingleGlobalWorkerWithoutLosingWork()
    {
        var clock = new Clock(); var store = Store(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false, async (_, _, ct) =>
        {
            calls++; started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return HistoryMaintenanceState.Completed;
        }, clock);
        coordinator.Request(store, "capture"); clock.Advance(120);
        coordinator.ObserveActivity(); coordinator.ObserveActivity();
        var execution = coordinator.RunOnceAsync(); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.RunOnceAsync(); Assert.AreEqual(1, calls);
        coordinator.RequestYield(); await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(store.Read().HasPending); Assert.AreEqual(HistoryMaintenanceState.WaitingForIdle, store.Read().State);
    }

    [TestMethod]
    public async Task CompletionDoesNotConsumeNewGenerationReceivedDuringExecution()
    {
        var clock = new Clock(); var store = Store(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false, async (_, _, _) =>
        { started.TrySetResult(); await release.Task; return HistoryMaintenanceState.Completed; }, clock);
        coordinator.Request(store, "one"); clock.Advance(120); coordinator.ObserveActivity(); coordinator.ObserveActivity();
        var running = coordinator.RunOnceAsync(); await started.Task;
        coordinator.Request(store, "two"); release.SetResult(); await running;
        Assert.AreEqual(1L, store.Read().ProcessedGeneration); Assert.AreEqual(2L, store.Read().RequestedGeneration);
        Assert.IsTrue(store.Read().HasPending); Assert.AreEqual(HistoryMaintenanceState.WaitingForIdle, store.Read().State);
    }

    [TestMethod]
    public async Task AttentionAndCompactionDoNotPollExpensiveBackend()
    {
        var clock = new Clock(); var store = Store(); int calls = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false,
            (_, _, _) => { calls++; return Task.FromResult(HistoryMaintenanceState.NeedsCompaction); }, clock);
        coordinator.Request(store, "one"); clock.Advance(120); await Samples(coordinator);
        clock.Advance(86400); await Samples(coordinator);
        Assert.AreEqual(1, calls); Assert.AreEqual(HistoryMaintenanceState.NeedsCompaction, store.Read().State);
        coordinator.Request(store, "new-full"); await coordinator.RunOnceAsync();
        Assert.AreEqual(1, calls); clock.Advance(120); await coordinator.RunOnceAsync(); Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task FailedAttemptsBackOffAndStopAfterThirdFailure()
    {
        var clock = new Clock(); var store = Store(); int calls = 0;
        await using var coordinator = new HistoryMaintenanceCoordinator(Idle, () => false,
            (_, _, _) => { calls++; throw new IOException("isolated storage failure"); }, clock);
        coordinator.Request(store, "one"); clock.Advance(120); await Samples(coordinator);
        Assert.AreEqual(1, calls); await coordinator.RunOnceAsync(); Assert.AreEqual(1, calls);
        clock.Advance(60); await coordinator.RunOnceAsync(); Assert.AreEqual(2, calls);
        clock.Advance(300); await coordinator.RunOnceAsync(); Assert.AreEqual(3, calls);
        clock.Advance(86400); await coordinator.RunOnceAsync(); Assert.AreEqual(3, calls);
        Assert.AreEqual(HistoryMaintenanceState.NeedsAttention, store.Read().State);
    }

    [TestMethod]
    public async Task CorruptQueueFreezesOnlyItsProjectAndUnavailableProbeDoesNotStartWork()
    {
        var clock = new Clock(); var broken = Store("broken"); var healthy = Store("healthy"); int calls = 0, errors = 0; bool available = false;
        await using var coordinator = new HistoryMaintenanceCoordinator(() => available ? Idle() : new(default, 0, 0, false), () => false,
            (_, _, _) => { calls++; return Task.FromResult(HistoryMaintenanceState.Completed); }, clock);
        coordinator.Request(broken, "one"); coordinator.Request(healthy, "one");
        await File.WriteAllTextAsync(Path.Combine(root, "broken", "maintenance-job.json"), "{");
        coordinator.Faulted += (_, _) => errors++;
        clock.Advance(120); await Samples(coordinator); Assert.AreEqual(0, calls);
        available = true; await Samples(coordinator); Assert.AreEqual(1, calls); Assert.AreEqual(1, errors);
    }
}
