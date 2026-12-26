using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Plugin.Runtime.Tests;

public sealed partial class PluginRuntimeManagerTests
{
    [TestMethod]
    public async Task StandaloneTransferRequiresApiAndOwnedKindAndDrainsAnActiveCall()
    {
        var kind = new ConfigKindRef(new(PluginOneId.Value), "world");
        var label = new LocalizedText("World", new Dictionary<string, string>());
        var manifest = new PluginManifestContract(PluginOneId, "1.0.0", new(3, 23), "fixture.dll", "Fixture", label, label,
            [new(kind, label, label, "", BackupFallbackPolicy.Block, RestoreCoordinationPolicy.None)],
            "settings.json", [], [PluginCapabilityKind.StandaloneSpatialTransfer], [], [], [], false);
        var manager = new PluginRuntimeManager();
        var provider = new TransferProvider(kind);
        var plugin = new FakePlugin(ctx => { ctx.RegisterCapability<IStandaloneSpatialTransferCapability>(provider); return PluginActivationResult.Empty; });
        var candidate = Candidate(PluginOneId, plugin, new FakeStore()) with { Manifest = manifest };
        foreach (var invalid in new[] { manifest with { RequiredApi = new(3, 22) }, manifest with { ConfigKinds = [] }, manifest with { Capabilities = [] } })
            Assert.IsFalse((await manager.ActivateAsync(candidate with { Manifest = invalid })).Success);
        Assert.IsTrue((await manager.ActivateAsync(candidate)).Success);
        using var canceled = new CancellationTokenSource();
        var lease = manager.TryAcquire<IStandaloneSpatialTransferCapability>(PluginOneId, v => v.Kind == kind, canceled.Token);
        Assert.IsNotNull(lease);
        var read = lease.Capability.InspectInputAsync("read-only", lease.Context).AsTask();
        var drain = manager.DeactivateAsync(PluginOneId).AsTask();
        await WaitForStateAsync(manager, PluginOneId, PluginRuntimeState.Draining);
        Assert.IsNull(manager.TryAcquire<IStandaloneSpatialTransferCapability>(PluginOneId));
        Assert.IsFalse(drain.IsCompleted);
        await canceled.CancelAsync();
        await Assert.ThrowsAsync<TaskCanceledException>(() => read);
        lease.Dispose();
        Assert.IsTrue((await drain).Success);
    }

    private sealed class TransferProvider(ConfigKindRef kind) : IStandaloneSpatialTransferCapability
    {
        public ConfigKindRef Kind => kind;
        public string PolicyVersion => "1";
        public async ValueTask<IReadOnlyList<SpatialTransferWorld>> InspectInputAsync(string root, PluginInvocationContext context)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, context.OperationCancellation);
            return [];
        }
        public ValueTask<StoppedSourceProtectionResult> AcquireInputAsync(string root, SpatialTransferWorld w, PluginInvocationContext c) => throw new NotSupportedException();
        public ValueTask<SpatialTransferPlan> PlanAsync(SpatialTransferRequest r, PluginInvocationContext c) => throw new NotSupportedException();
        public ValueTask BuildGroupAsync(SpatialTransferRequest r, SpatialTransferGroup g, ISpatialTransferOutput o, PluginInvocationContext c) => throw new NotSupportedException();
        public ValueTask VerifyGroupAsync(SpatialTransferRequest r, SpatialTransferGroup g, IMergeSourceView o, PluginInvocationContext c) => throw new NotSupportedException();
    }
}
