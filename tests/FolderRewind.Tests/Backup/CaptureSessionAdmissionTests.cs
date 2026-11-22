using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;

namespace FolderRewind.Tests;

[TestClass]
public sealed class CaptureSessionAdmissionTests
{
    [TestMethod]
    public async Task StrictProtectionPinsRuntimeAndBorrowsTheSameGuardForNestedReadsAndWrites()
    {
        var directory = Directory.CreateTempSubdirectory("fr-stopped-");
        try
        {
            var (runtime, plugin, config, binding) = await StoppedSourceFixture(directory.FullName);
            var operation = Guid.NewGuid();
            await using var protection = await HistoryStoppedSourceProtection.AcquireAsync(runtime, operation, config, binding,
                StoppedSourceOperation.Apply, CancellationToken.None);
            Assert.AreEqual(operation, plugin.Request!.OperationId);
            Assert.AreEqual(directory.FullName, plugin.Request.LogicalPath);
            Assert.AreEqual(protection.PhysicalPath, plugin.Request.Folder.Path);
            Assert.AreEqual(binding.Boundary.Fingerprint, plugin.Request.Boundary.Fingerprint);
            Assert.IsFalse(plugin.Request.Boundary.Paths.ContainsFile("session.lock"));
            Assert.IsTrue(plugin.Request.Boundary.Paths.ContainsFile("level.dat"));
            Assert.IsTrue(HistoryStoppedSourceProtection.IsAvailable(runtime, config.Kind));

            File.WriteAllText(Path.Combine(directory.FullName, "level.dat"), "current work");
            var stopped = await protection.RequireAsync(config, binding with { TargetDirectory = protection.PhysicalPath, LogicalDirectory = directory.FullName },
                CancellationToken.None);
            Assert.AreEqual(StoppedSourceState.Stopped, stopped.State);
            Assert.AreEqual("current work", File.ReadAllText(Path.Combine(directory.FullName, "level.dat")));
            Assert.AreEqual(1, plugin.Acquisitions);

            var drain = runtime.DeactivateAsync(plugin.Id).AsTask();
            Assert.IsFalse(drain.IsCompleted);
            plugin.Lease.State = StoppedSourceState.InUse;
            var blocked = await Assert.ThrowsExactlyAsync<StoppedSourceProtectionException>(async () =>
                await protection.RequireAsync(config, binding, CancellationToken.None));
            Assert.AreEqual("plugin.stopped_source_in_use", blocked.Code);
            plugin.Lease.State = StoppedSourceState.Stopped;
            await Assert.ThrowsExactlyAsync<StoppedSourceProtectionException>(async () =>
                await protection.RequireAsync(config, binding, CancellationToken.None));
            Assert.AreEqual(2, plugin.Lease.Revalidations);
            Assert.IsFalse(plugin.Lease.Disposed);

            await protection.DisposeAsync();
            Assert.IsTrue(plugin.Lease.Disposed);
            Assert.IsTrue((await drain).Success);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task StrictReplayRejectsDifferentIdentityAndUnknownGuardAndOrdinaryPluginCanStillActivate()
    {
        var directory = Directory.CreateTempSubdirectory("fr-stopped-replay-");
        try
        {
            var (runtime, plugin, config, binding) = await StoppedSourceFixture(directory.FullName);
            DirectoryObjectIdentity identity;
            using (var pin = new DirectoryPathLease(directory.FullName)) identity = pin.Identity;
            var different = await Assert.ThrowsExactlyAsync<StoppedSourceProtectionException>(async () =>
                await HistoryStoppedSourceProtection.AcquireAsync(runtime, Guid.NewGuid(), config, binding,
                    StoppedSourceOperation.Replay, CancellationToken.None, identity with { Low = identity.Low ^ 1 }));
            Assert.AreEqual("plugin.stopped_source_binding_changed", different.Code);
            Assert.AreEqual(0, plugin.Acquisitions);

            plugin.Lease.State = StoppedSourceState.Unknown;
            var unknown = await Assert.ThrowsExactlyAsync<StoppedSourceProtectionException>(async () =>
                await HistoryStoppedSourceProtection.AcquireAsync(runtime, Guid.NewGuid(), config, binding,
                    StoppedSourceOperation.Replay, CancellationToken.None, identity));
            Assert.AreEqual("plugin.stopped_source_protection_unknown", unknown.Code);
            Assert.IsTrue(plugin.Lease.Disposed, "A provider returning a stray guard must not leak resources.");
            Assert.AreEqual(0, runtime.GetSnapshot(plugin.Id).ActiveLeases);
            Assert.IsTrue((await runtime.DeactivateAsync(plugin.Id)).Success);

            var legacy = new Provider(plugin.Id, supported: true);
            var activated = await runtime.ActivateAsync(new(plugin.Id, () => legacy,
                new(plugin.Id, new Dictionary<string, System.Text.Json.JsonElement>()), [config], new Host(), new Store()));
            Assert.IsTrue(activated.Success);
            Assert.IsFalse(HistoryStoppedSourceProtection.IsAvailable(runtime, config.Kind));
            var unsupported = await Assert.ThrowsExactlyAsync<StoppedSourceProtectionException>(async () =>
                await HistoryStoppedSourceProtection.AcquireAsync(runtime, Guid.NewGuid(), config, binding,
                    StoppedSourceOperation.Capture, CancellationToken.None));
            Assert.AreEqual("plugin.stopped_source_protection_unavailable", unsupported.Code);
            using (var ordinary = runtime.TryAcquire<IBackupConsistencyCapability>(plugin.Id))
                Assert.IsNotNull(ordinary);
            Assert.IsTrue((await runtime.DeactivateAsync(plugin.Id)).Success);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<(PluginRuntimeManager Runtime, StoppedProvider Plugin, ConfigSnapshot Config,
        HistoryRestoreSourceBinding Binding)> StoppedSourceFixture(string directory)
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The strict Source owner requires Windows directory identity.");
        var plugin = new StoppedProvider(new("test.stopped-source"));
        var runtime = new PluginRuntimeManager();
        var folder = new FolderSnapshot(Guid.NewGuid(), directory, "world", new Dictionary<StateOwnerId, ProviderStateSnapshot>());
        var config = new ConfigSnapshot("config", new("revision"), plugin.Kind, "world", [folder], new Dictionary<StateOwnerId, ProviderStateSnapshot>());
        var boundary = EffectiveSourceBoundarySnapshot.CreateTyped(EffectiveBoundaryScopeMode.All, [],
            EffectiveBoundaryFilterMode.Blacklist, [new("session.lock", PathFilterTarget.File)], false);
        var label = new LocalizedText("World", new Dictionary<string, string>());
        var manifest = new PluginManifestContract(plugin.Id, "1.0.0", new(3, 19), "fixture.dll", "Fixture", label, label,
            [new(plugin.Kind, label, label, "", BackupFallbackPolicy.RawWithWarnings, RestoreCoordinationPolicy.Required)],
            "settings.json", [], [PluginCapabilityKind.StoppedSourceProtection], [], [], [], false);
        var activated = await runtime.ActivateAsync(new(plugin.Id, () => plugin,
            new(plugin.Id, new Dictionary<string, System.Text.Json.JsonElement>()), [config], new Host(), new Store(), manifest));
        Assert.IsTrue(activated.Success, System.Text.Json.JsonSerializer.Serialize(activated.Diagnostics));
        return (runtime, plugin, config, new(new(folder.FolderId), directory, boundary));
    }

    private sealed class StoppedProvider(PluginId id) : IFolderRewindPlugin, IStoppedSourceProtectionCapability
    {
        internal PluginId Id => id;
        public ConfigKindRef Kind => new(new(id.Value), "world");
        internal StoppedLease Lease { get; } = new();
        internal int Acquisitions { get; private set; }
        internal StoppedSourceProtectionRequest? Request { get; private set; }
        public ValueTask<PluginActivationResult> ActivateAsync(IPluginActivationContext context, CancellationToken token)
        {
            context.RegisterCapability<IStoppedSourceProtectionCapability>(this);
            return ValueTask.FromResult(PluginActivationResult.Empty);
        }
        public ValueTask DeactivateAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask<StoppedSourceProtectionResult> AcquireAsync(StoppedSourceProtectionRequest request, PluginInvocationContext context)
        {
            Assert.IsTrue(NativeHostMutationContext.IsNestedMutationBlocked);
            Acquisitions++;
            Request = request;
            return ValueTask.FromResult(new StoppedSourceProtectionResult(new(Lease.State, []), Lease));
        }
    }

    private sealed class StoppedLease : IStoppedSourceProtectionLease
    {
        internal StoppedSourceState State { get; set; } = StoppedSourceState.Stopped;
        internal bool Disposed { get; private set; }
        internal int Revalidations { get; private set; }
        public ValueTask<StoppedSourceProtectionCheck> RevalidateAsync(CancellationToken cancellationToken)
        {
            Assert.IsTrue(NativeHostMutationContext.IsNestedMutationBlocked);
            Revalidations++;
            return ValueTask.FromResult(new StoppedSourceProtectionCheck(State, []));
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task PinnedSessionAdmitsOnlyCoordinationProvidersWhileDraining(bool supported, bool prefer)
    {
        var id = new PluginId("test.coordination"); var plugin = new Provider(id, supported); var runtime = new PluginRuntimeManager();
        var folder = new FolderSnapshot(Guid.NewGuid(), "unused", "world", new Dictionary<StateOwnerId, ProviderStateSnapshot>());
        var config = new ConfigSnapshot("config", new("revision"), plugin.Kind, "world", [folder], new Dictionary<StateOwnerId, ProviderStateSnapshot>());
        var activated = await runtime.ActivateAsync(new(id, () => plugin, new(id, new Dictionary<string, System.Text.Json.JsonElement>()), [config], new Host(), new Store()));
        Assert.IsTrue(activated.Success, System.Text.Json.JsonSerializer.Serialize(activated.Diagnostics));
        using var operation = runtime.TryAcquireOperation(id)!;
        var drain = runtime.DeactivateAsync(id);
        Assert.IsFalse(drain.IsCompleted);
        var owner = new PluginV3CaptureLeaseOwner();
        var diagnostics = new List<PluginDiagnostic>();
        async Task Acquire() => await owner.AcquireAsync(runtime, id, config, folder, prefer ? ConsistencyIntent.Prefer : ConsistencyIntent.Require, diagnostics,
            operation: operation);
        if (supported)
        {
            await Acquire();
            Assert.AreEqual(folder.Path, owner.SourcePath);
            Assert.AreEqual(1, plugin.Calls);
            Assert.IsTrue(plugin.Request!.CoordinationOnly);
            Assert.IsNull(plugin.Request.SourceViewLimits);
            await owner.CompleteAsync();
            Assert.IsTrue(plugin.Released);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<NotSupportedException>(Acquire);
            Assert.AreEqual(0, plugin.Calls, "An older provider must be rejected before it can allocate a snapshot.");
        }
        Assert.IsFalse(drain.IsCompleted, "Consistency disposal must not release the operation's transformer/materializer ownership.");
        operation.Dispose(); await drain;
    }

    private sealed class Provider(PluginId id, bool supported) : IFolderRewindPlugin, IBackupConsistencyCapability
    {
        public ConfigKindRef Kind => new(new(id.Value), "world");
        public bool SupportsCoordinationOnly => supported;
        public int Calls; public bool Released; public BackupConsistencyRequest? Request;
        public ValueTask<PluginActivationResult> ActivateAsync(IPluginActivationContext context, CancellationToken token)
        { context.RegisterCapability<IPluginCapability>(this); return ValueTask.FromResult(PluginActivationResult.Empty); }
        public ValueTask DeactivateAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask<IConsistencyLease> AcquireAsync(BackupConsistencyRequest request, PluginInvocationContext context)
        { Calls++; Request = request; return ValueTask.FromResult<IConsistencyLease>(new Lease(request.Folder.Path, () => Released = true)); }
    }
    private sealed class Lease(string path, Action release) : IConsistencyLease
    {
        public string SourcePath => path;
        public bool IsStableSourceView => false;
        public IReadOnlyList<PluginDiagnostic> Diagnostics => [];
        public ValueTask DisposeAsync() { release(); return ValueTask.CompletedTask; }
    }
    private sealed class Store : IPluginActivationStore
    { public ValueTask CommitAsync(PluginActivationCommit commit, CancellationToken token) => ValueTask.CompletedTask; }
    private sealed class Host : IPluginHostServices
    {
        public IReadOnlyConfigQueryService Configs => null!;
        public IBackupRequestService Backups => throw new NotSupportedException();
        public IRestoreRequestService Restores => throw new NotSupportedException();
        public IHistoryQueryService History => null!;
        public IPluginNotificationService Notifications => throw new NotSupportedException();
        public IKnotLinkHostService KnotLink => throw new NotSupportedException();
        public IPluginDataStore DataStore => throw new NotSupportedException();
        public IPluginTemporaryStorage TemporaryStorage => throw new NotSupportedException();
        public IPluginLogger Logger => null!;
    }
}
