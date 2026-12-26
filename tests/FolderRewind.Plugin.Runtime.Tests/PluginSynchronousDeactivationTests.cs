using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Plugin.Runtime.Tests;

public sealed partial class PluginRuntimeManagerTests
{
    [TestMethod]
    public async Task SynchronousDeactivationCannotHoldOtherPluginsPastTheGracePeriod()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var plugin = PluginWithDiscovery("synchronous", token =>
        {
            entered.SetResult();
            release.Wait();
            returned.SetResult();
            token.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        });
        var manager = new PluginRuntimeManager(deactivationGracePeriod: TimeSpan.FromMilliseconds(150));
        await manager.ActivateAsync(Candidate(PluginOneId, plugin, new FakeStore()));
        // Keep a regression from blocking the test runner's own thread before it reaches the timeout.
        var cleanup = Task.Run(async () => await manager.DeactivateAsync(PluginOneId));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.AreEqual("TimedOut", result.CleanupOutcome);
            Assert.IsTrue(result.RequiresRestart);
            Assert.AreEqual(1, manager.RestartRetainedCount);
            var other = await manager.ActivateAsync(Candidate(PluginTwoId, PluginWithDiscovery("other"), new FakeStore()));
            Assert.IsTrue(other.Success);
            Assert.IsFalse(returned.Task.IsCompleted);
        }
        finally
        {
            release.Set();
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsTrue(manager.GetSnapshot(PluginOneId).RequiresRestart);
        Assert.AreEqual(1, plugin.DeactivationCount);
    }
}
