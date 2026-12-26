using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.Interop;
using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService : IAsyncDisposable
{
    internal const string AppId = "frmc3";
    internal static MinecraftInteropService? Current { get; private set; }
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE || TEXTREWIND_ACCEPTANCE
    private static string? _fixtureRoot;
    internal static void ConfigureGameFixtureEndpoint(string directory) => _fixtureRoot = directory;
#endif
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE
    private static int SendPort = 6370, QueryPort = 6376, ResponderPort = 6378;
    internal static void ConfigureIsolatedFixture(string directory,int[] ports)
    {
        if (ports.Length != 4 || ports.Distinct().Count() != 4 || ports.Any(p => p is < 49152 or > 65535))
            throw new InvalidDataException("Four private test ports are required.");
        _fixtureRoot = directory;
        (SendPort,QueryPort,ResponderPort) = (ports[0],ports[2],ports[3]);
    }
#else
    private const int SendPort = 6370, QueryPort = 6376, ResponderPort = 6378;
#endif
    internal static readonly AsyncLocal<Work?> Active = new();
    internal static ICorrelatedOperationSteps? Steps => Active.Value ?? (ICorrelatedOperationSteps?)
        (Current is null ? null : UnboundSteps.Instance);
    internal static ICorrelatedOperationSteps BackupSteps(bool allowUncoordinated) =>
        Active.Value ?? (ICorrelatedOperationSteps)(allowUncoordinated ? UnboundSteps.Prefer : UnboundSteps.Instance);
    private static readonly CorrelatedStepResult SaveUnavailable = new(Guid.Empty, "unavailable");

    internal static string GetFolderCopyBindingStatusKey(string configId, string folderId)
    {
        var peers = IsEndpointRegistered && Guid.TryParse(folderId, out var sourceId)
            ? Current?._bindings.Values.Where(b => b.Target == SourceTargetRef(configId, sourceId)).ToArray() : null;
        peers ??= [];
        return peers.Length switch
        {
            0 => "FolderCopy_NotBound",
            1 => peers[0].FolderCopy ? "FolderCopy_BindingReady" : "FolderCopy_PeerUpgrade",
            _ => "FolderCopy_AmbiguousBinding"
        };
    }
    internal static int GameBindingsFor(string configId, string folderId) =>
        IsEndpointRegistered && Guid.TryParse(folderId, out var sourceId)
            ? Current?._bindings.Values.Count(b => b.Target == SourceTargetRef(configId, sourceId)) ?? 0 : 0;

    internal static bool IsGamePluginReady()
    {
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IKnotLinkIntegrationCapability>(
            new PluginId(PluginV3OfflineUpgradeService.MineRewindId));
        return lease?.Capability is ICorrelatedTargetMatcher;
    }

    private sealed class UnboundSteps(bool allowUncoordinated = false) : ICorrelatedOperationSteps
    {
        internal static readonly UnboundSteps Instance = new();
        internal static readonly UnboundSteps Prefer = new(allowUncoordinated: true);
        public ValueTask<CorrelatedStepResult> RequestAsync(Guid operationId, Guid folderId, string physicalRoot,
            string kind, Guid? releasesStepId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            LogBackupStepRejected(operationId, folderId, kind, Current is null ? "interop_unavailable" : "no_work");
            if (allowUncoordinated && kind == "saveAndFreeze" && releasesStepId is null)
                return ValueTask.FromResult(SaveUnavailable);
            return ValueTask.FromException<CorrelatedStepResult>(new InteropError("stale_binding"));
        }
    }
    internal static void InvalidateBindings(PluginId plugin)
    {
        if (plugin.Value == PluginV3OfflineUpgradeService.MineRewindId) Current?._bindings.Clear();
    }
    private readonly string _instance = Guid.NewGuid().ToString("D");
    private readonly MinecraftReceipts _receipts;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private readonly ConcurrentDictionary<string, Binding> _bindings = new();
    private readonly ConcurrentDictionary<string, Work> _work = new();
    private readonly ConcurrentDictionary<string, Task> _workers = new();
    private readonly object _admission = new();
    private string _window = "";
    private long _windowEnd;
    private SignalSender? _sender;
    private Task _transport = Task.CompletedTask;
    private Task _recovery = Task.CompletedTask;
    private long _nextRecovery;
    private bool _registered;

    internal sealed record Binding(string Id, string Session, string Target, string Root, bool Container, string Environment, bool FolderCopy = false);
    private MinecraftInteropService()
    {
        _receipts = new(Path.Combine(ConfigService.ConfigDirectory, "minecraft-interop-v3"));
        _token = _stop.Token;
    }

    // The role sockets may be replaced after a broker restart. Keep this instance, its
    // receipts and running operations alive across transport loss.
    internal static Task StartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Current is not null) return Task.CompletedTask;
        var service = new MinecraftInteropService();
        Current = service;
        service._transport = Task.Run(service.RunTransportAsync);
        service.QueueReconciliation();
        return Task.CompletedTask;
    }

    private async Task RunTransportAsync()
    {
        var delay = 1;
        var offlineReported = false;
        while (!_token.IsCancellationRequested)
        {
            string? descriptorPath = null;
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task OnLost(Exception error) { lost.TrySetResult(); return Task.CompletedTask; }
            await using var sender = new SignalSender(AppId, "unused",port:SendPort) { OnErrorAsync = OnLost };
            await using var responder = new OpenSocketResponser(AppId, "q." + _instance, port:ResponderPort,
                onQuestionAsync: HandleAsync, strictUtf8:true, sizeLimit:MinecraftWire.MaxBytes + 64)
            {
                OnErrorAsync = OnLost,
                SlowRequest = payload =>
                {
                    try { return MinecraftWire.Parse(payload).Required("type") is "hello" or "match" or "bind" or "submit" or "catalog"; }
                    catch (InteropError) { return false; }
                },
                OnOverloaded = payload => MinecraftWire.Encode(new JsonObject { ["v"] = 3, ["type"] = "reply",
                    ["rid"] = MinecraftWire.Parse(payload).Uuid("rid"), ["instanceId"] = _instance, ["ok"] = false,
                    ["error"] = new JsonObject { ["code"] = "busy" } })
            };
            try
            {
                PrepareSharedStorage();
                await sender.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5), _token).ConfigureAwait(false);
                await responder.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5), _token).ConfigureAwait(false);
                var query = new JsonObject { ["v"] = 3, ["type"] = "hello", ["rid"] = Guid.NewGuid().ToString("D"),
                    ["instanceId"] = _instance, ["body"] = new JsonObject() };
                var answer = await OpenSocketQueryAdapter.QueryAsync(AppId, "q." + _instance, MinecraftWire.Encode(query),port:QueryPort)
                    .WaitAsync(TimeSpan.FromSeconds(6), _token).ConfigureAwait(false);
                var response = MinecraftWire.Parse(answer);
                if (response.Required("instanceId") != _instance || response.Required("rid") != query.Required("rid")
                    || response["ok"]?.GetValue<bool>() != true) throw new IOException("Interop route verification failed.");
                Volatile.Write(ref _sender,sender);
                var directory = EndpointsDirectory;
                RetireExitedDescriptors(directory);
                using var process = Process.GetCurrentProcess();
                var descriptor = new JsonObject { ["format"] = 1, ["product"] = "folderrewind",
                    ["pid"] = process.Id, ["processStartUtc"] = process.StartTime.ToUniversalTime().ToString("O"),
                    ["domainId"] = DomainId, ["instanceId"] = _instance, ["label"] = "FolderRewind", ["protocolMajor"] = 3 };
                descriptorPath = Path.Combine(directory, _instance + ".json");
                AtomicFileService.Write(descriptorPath, stream => stream.Write(MinecraftWire.Utf8.GetBytes(MinecraftWire.Encode(descriptor))));
                Volatile.Write(ref _registered, true);
                if (offlineReported) LogService.LogInfo("Minecraft interop connection restored.", "KnotLink");
                delay = 1;
                offlineReported = false;
                await lost.Task.WaitAsync(_token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { return; }
            catch (Exception error) { if (!offlineReported) LogService.LogWarning("Minecraft interop unavailable: " + error.GetType().Name,"KnotLink"); }
            finally
            {
                Volatile.Write(ref _registered, false);
                Volatile.Write(ref _sender,null);
                if (descriptorPath is not null)
                {
                    try { File.Delete(descriptorPath); }
                    catch (DirectoryNotFoundException) { }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { LogService.LogWarning("Minecraft endpoint cleanup failed: " + error.GetType().Name, "KnotLink"); }
                }
            }
            offlineReported = true;
            try { await Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.NextDouble()),_token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            delay = Math.Min(30,delay*2);
        }
    }

    private void RetireExitedDescriptors(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory,"*.json"))
        {
            try
            {
                var d = MinecraftWire.Parse(File.ReadAllText(file, MinecraftWire.Utf8));
                if ((string?)d["product"] != "folderrewind" || (string?)d["domainId"] != DomainId ||
                    Path.GetFileNameWithoutExtension(file) != d.Uuid("instanceId") ||
                    d["pid"] is not JsonValue pid || !pid.TryGetValue<int>(out var processId) || processId <= 0 ||
                    !DateTimeOffset.TryParseExact((string?)d["processStartUtc"],"O",null,
                        System.Globalization.DateTimeStyles.None,out var started)) continue;
                try
                {
                    using var owner = Process.GetProcessById(processId);
                    if (owner.StartTime.ToUniversalTime() == started.UtcDateTime) continue;
                }
                catch (ArgumentException) { /* The recorded process no longer exists. */ }
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InteropError
                or System.ComponentModel.Win32Exception or InvalidOperationException)
            { /* Unverified ownership never authorizes deleting a discovery record. */ }
        }
    }

    internal static async Task StopAsync()
    {
        var service = Current;
        Current = null;
        if (service is not null) await service.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _transport.ConfigureAwait(false);
        await Task.WhenAll(_workers.Values.ToArray());
        await Task.WhenAll(_work.Values.Select(w => w.Released.Task)).ConfigureAwait(false);
        try { await _recovery.ConfigureAwait(false); } catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        _receipts.Dispose();
        _stop.Dispose();
    }

    private async Task<string> HandleAsync(string json)
    {
        var reply = new JsonObject { ["v"] = 3, ["type"] = "reply", ["instanceId"] = _instance };
        try
        {
            var msg = MinecraftWire.Parse(json);
            reply["rid"] = msg.Uuid("rid");
            if (msg["v"]?.GetValue<int>() != 3) throw new InteropError("protocol_mismatch");
            if (msg.Uuid("instanceId") != _instance) throw new InteropError("wrong_instance");
            var body = msg["body"] as JsonObject ?? throw new InteropError("invalid_message");
            var result = await DispatchAsync(msg.Required("type"), body).ConfigureAwait(false);
            reply["body"] = result;
            reply["ok"] = true;
            return MinecraftWire.Encode(reply);
        }
        catch (Exception ex)
        {
            var code = ex is InteropError ? ex.Message : ex is IOException or UnauthorizedAccessException
                ? "target_unverified" : ex is OperationCanceledException ? "busy" : "invalid_message";
            reply.Remove("body");
            reply["ok"] = false;
            reply["error"] = new JsonObject { ["code"] = code };
            return MinecraftWire.Encode(reply);
        }
    }

    private async Task<JsonObject> DispatchAsync(string type, JsonObject body)
    {
        switch (type)
        {
            case "hello":
                body.Only();
                var pluginId = new PluginId(PluginV3OfflineUpgradeService.MineRewindId);
                using (var lease = PluginV3RuntimeService.Runtime.TryAcquire<IKnotLinkIntegrationCapability>(pluginId))
                {
                    var ready = lease?.Capability is ICorrelatedTargetMatcher;
                    using var coordinator = PluginV3RuntimeService.Runtime.TryAcquire<IBackupRunCoordinationCapability>(pluginId);
                    var capabilities = coordinator?.Capability is IFolderCopyRunCoordinationCapability ? Supported : Supported.Where(c => c != "folderCopy");
                    var manifest = PluginV3RuntimeService.FindManifest(pluginId);
                    var installed = lease is null ? PluginV3PackageService.GetInstalledPluginInfos(_token).FirstOrDefault(p => p.Id == pluginId.Value) : null;
                    var response = new JsonObject { ["product"] = "folderrewind", ["domainId"] = _receipts.DomainId,
                        ["protocolMajor"] = 3, ["appVersion"] = AppRuntimeInfo.GetApplicationVersion()?.ToString() ?? "unknown",
                        ["pluginState"] = lease is not null ? "active" : installed is null ? "missing" : !installed.IsEnabled ? "disabled" : "unavailable",
                        ["minecraftInterop"] = ready ? "ready" : lease is not null ? "upgradePlugin" : "unavailable",
                        ["capabilities"] = ready ? MinecraftWire.Array(capabilities) : new JsonArray() };
                    if (manifest is not null) response["pluginVersion"] = manifest.Version.ToString();
                    return WithWindow(response);
                }
            case "match":
            case "bind":
                body.Only("sessionId", "worldRoot", "environment", "targetRef", "handoffId", "folderCopy");
                var session = body.Uuid("sessionId");
                var environment = body.Required("environment");
                if (environment is not ("integrated" or "dedicated")) throw new InteropError("invalid_message");
                var matches = await MatchAsync(body.Required("worldRoot")).ConfigureAwait(false);
                if (type == "match")
                    return new() { ["targets"] = new JsonArray(matches.Select(m => (JsonNode?)DescribeTarget(m)).ToArray()) };
                var target = body.Required("targetRef");
                var selected = matches.SingleOrDefault(m => Ref(m) == target) ?? throw new InteropError("target_not_found");
                bool copySupport = (bool?)body["folderCopy"] == true;
                Binding? proposed = null;
                var binding = _bindings.GetOrAdd(session, _ => proposed = new(Guid.NewGuid().ToString("D"),session,target,
                    selected.PhysicalRoot, selected.IsContainer, environment, copySupport));
                if (binding.Target != target || !SameRoot(binding.Root, selected.PhysicalRoot)
                    || binding.Container != selected.IsContainer || binding.Environment != environment
                    || binding.FolderCopy != copySupport) throw new InteropError("stale_binding");
                if (ReferenceEquals(binding, proposed))
                    LogService.LogInfo($"event=minecraft.interop.binding; outcome=registered; binding={binding.Id[..8]}; "
                        + $"environment={environment}", "KnotLink");
                var bound = WithWindow(new() { ["bindingId"] = binding.Id, ["targetRef"] = target });
                if (body.ContainsKey("handoffId") && environment == "dedicated" && !binding.Container)
                {
                    var handoffId = body.Uuid("handoffId");
                    if (await ConfirmRestartAsync(binding, selected, handoffId).ConfigureAwait(false))
                        bound["handoffId"] = handoffId;
                }
                return bound;
            case "leave":
                body.Only("sessionId","bindingId");
                var leaving = body.Uuid("sessionId");
                if (_bindings.TryGetValue(leaving, out var old) && old.Id == body.Uuid("bindingId"))
                    _bindings.TryRemove(new KeyValuePair<string,Binding>(leaving,old));
                return new();
            case "get":
                body.Only("operationId","sessionId");
                var queried = body.Uuid("operationId");
                if (_work.TryGetValue(queried, out var live)) return live.Read(body["sessionId"]?.GetValue<string>());
                var snapshot = _receipts.Get(queried);
                snapshot.Remove("step");
                if (snapshot.ContainsKey("cloudJobId") && snapshot.Required("state") != "finished")
                    return ReadCloudUpload(queried, snapshot);
                if ((string?)snapshot["state"] == "unresolved") QueueReconciliation();
                return snapshot;
            case "sync":
                body.Only("sessionId","bindingId");
                var owner = RequireBinding(body);
                return new() { ["operations"] = new JsonArray(_work.Values.Where(w => w.Involves(owner.Session))
                    .Select(w => (JsonNode?)new JsonObject { ["operationId"] = w.Id, ["rev"] = _receipts.Get(w.Id)["rev"]!.DeepClone() }).ToArray()) };
            case "step":
                return RespondStep(body);
            case "catalog":
                return await CatalogAsync(body).ConfigureAwait(false);
            case "submit":
                return await SubmitAsync(body).ConfigureAwait(false);
            default: throw new InteropError("unsupported_option");
        }
    }

    private JsonObject WithWindow(JsonObject result)
    {
        lock (_admission)
        {
            if (_windowEnd <= Environment.TickCount64)
            {
                _window = Guid.NewGuid().ToString("D");
                _windowEnd = Environment.TickCount64 + 120000;
            }
            result["admissionRef"] = _window;
            result["admissionTtlMs"] = Math.Max(0L, _windowEnd - Environment.TickCount64);
        }
        return result;
    }
    private Binding RequireBinding(JsonObject body) =>
        _bindings.TryGetValue(body.Uuid("sessionId"), out var b) && b.Id == body.Uuid("bindingId")
            ? b : throw new InteropError("stale_binding");

    private static bool SameRoot(string a, string b) => string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    private static (bool Upload, bool Pull) CloudAccess(FolderRewind.Models.BackupConfig config)
    {
        if (config.StorageMode != FolderRewind.Models.BackupStorageMode.VersionHistory || !CloudSyncService.CanUseManualCloudActions(config)
            || config.Cloud.LegacyConversionRequired || config.Cloud.ConnectionProfileId is null || CloudAdoptionCloudPermissionService.IsPending(config))
            return (false, false);
        try
        {
            var settings = CloudConnectionCatalog.Resolve(config);
            return (settings.WritableEvidence.Length != 0, true);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException)
        {
            return (false, false);
        }
    }

    private JsonObject ReadCloudUpload(string id, JsonObject snapshot)
    {
        if (!TryParseSourceTargetRef(snapshot.Required("targetRef"), out var configId, out _)) return snapshot;
        if (!NativeHistoryCoreGateway.TryGetRuntime(new(configId), out var runtime) || runtime is null) return snapshot;
        var job = runtime.CloudJobs.Read().Jobs.FirstOrDefault(j => j.JobId == snapshot.Required("cloudJobId"));
        if (job is null) return snapshot;
        var result = CloudResult(job, snapshot.Required("backupRef"));
        if (result is null) return snapshot;
        lock (_admission)
        {
            var current = _receipts.Get(id);
            if (current.Required("state") == "finished") return current;
            return _receipts.Change(id, s =>
            {
                s["state"] = "finished"; s.Remove("phase");
                s["result"] = result;
            });
        }
    }
    private static JsonObject? CloudResult(HistoryCloudJob job, string backupRef) => job.Phase switch
    {
        CloudJobPhase.Succeeded => new() { ["outcome"] = "succeeded", ["backupRef"] = backupRef, ["archive"] = "uploaded",
            ["metadata"] = "published", ["index"] = "published" },
        CloudJobPhase.Canceled or CloudJobPhase.Aborted => new() { ["outcome"] = "cancelled", ["backupRef"] = backupRef },
        _ => null
    };

    private static string SourceTargetRef(string configId, Guid sourceId) => $"{configId}/{sourceId:D}";

    private static bool TryParseSourceTargetRef(string targetRef, out string configId, out Guid sourceId)
    {
        configId = string.Empty;
        sourceId = Guid.Empty;
        var separator = targetRef.LastIndexOf('/');
        if (separator < 1 || !Guid.TryParse(targetRef.AsSpan(separator + 1), out sourceId) || sourceId == Guid.Empty)
            return false;
        configId = targetRef[..separator];
        return true;
    }

    private static string NormalizeSourceTargetRef(string targetRef) =>
        TryParseSourceTargetRef(targetRef, out var configId, out var sourceId) ? SourceTargetRef(configId, sourceId) : targetRef;

    private static string Ref(CorrelatedTargetMatch m) => SourceTargetRef(m.ConfigId, m.FolderId);
    private static JsonObject DescribeTarget(CorrelatedTargetMatch match)
    {
        var (config, folder) = Resolve(Ref(match));
        var cloud = match.IsContainer ? (Upload: false, Pull: false) : CloudAccess(config);
        return new() { ["targetRef"] = Ref(match), ["projectLabel"] = config.Name,
            ["branchBackupCatalog"] = !match.IsContainer && config.StorageMode == FolderRewind.Models.BackupStorageMode.VersionHistory,
            ["cloudUpload"] = cloud.Upload,
            ["cloudHistoryPull"] = cloud.Pull,
            ["restoreCloud"] = cloud.Pull && NativeHistoryApplicationService.CanDownloadBeforeRestore(config),
            ["branchCheckout"] = !match.IsContainer && config.StorageMode == FolderRewind.Models.BackupStorageMode.VersionHistory
                && NativeHistoryRestoreOrchestrator.IsCoordinatorAvailable(config, out _),
            ["label"] = config.Name + " / " + folder!.DisplayName, ["scope"] = match.IsContainer ? "container" : "world" };
    }

    private async Task<IReadOnlyList<CorrelatedTargetMatch>> MatchAsync(string path)
    {
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IKnotLinkIntegrationCapability>(
            new PluginId(PluginV3OfflineUpgradeService.MineRewindId), _token);
        if (lease?.Capability is not ICorrelatedTargetMatcher matcher) throw new InteropError("plugin_unavailable");
        var match = await matcher.MatchAsync(MinecraftTargetGuard.Canonical(path), lease.Context).ConfigureAwait(false);
        if (!match.Complete) throw new InteropError("target_unverified");
        return match.Targets.Where(ContainsManagedWorld).ToArray();
    }

    private static bool ContainsManagedWorld(CorrelatedTargetMatch match)
    {
        try
        {
            var (config, folder) = Resolve(Ref(match));
            if (folder is null) return false;
            using var copyPath = config.StorageMode == Models.BackupStorageMode.FolderCopy
                ? FolderCopyFileSystem.Pin(folder.Path) : null;
            if (!match.IsContainer) return true;
            var relative = Path.GetRelativePath(MinecraftTargetGuard.Canonical(folder.Path), match.PhysicalRoot)
                .Replace('\\', '/');
            if (relative is "." or ".." || Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal)) return false;
            var boundary = EffectiveSourceBoundaryFactory.Create(folder.Path, folder.SourceScope, config.Filters);
            var scope = new HistoryRestoreBoundaryView(new HistoryRestoreSourceBinding(new(match.FolderId), folder.Path, boundary));
            return scope.MayIntersectDirectory(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or InvalidDataException or PathRuleValidationException or RegexMatchTimeoutException
            || ex is InteropError { Message: "target_not_found" or "target_unverified" })
        {
            return false;
        }
    }

    private async Task<bool> ConfirmRestartAsync(Binding binding, CorrelatedTargetMatch selected, string handoffId)
    {
        var operation = _receipts.FindRestartedOperation(handoffId);
        if (operation is null) return false;
        var snapshot = _receipts.Get(operation);
        if (snapshot.Required("kind") is not ("restore" or "checkout") || NormalizeSourceTargetRef(snapshot.Required("targetRef")) != binding.Target ||
            (string?)snapshot["followUp"] != "scriptStarted" || (bool?)snapshot["recoveryPending"] != false) return false;
        if ((bool?)snapshot["handoffConfirmed"] == true) return true;
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IKnotLinkIntegrationCapability>(
            new PluginId(PluginV3OfflineUpgradeService.MineRewindId), _token);
        if (lease?.Capability is not IKnotLinkTargetResolver resolver) return false;
        // Older plugins return an empty resolution for this private, read-only probe.
        var active = await resolver.ResolveTargetAsync("VERIFY_RESTART_TARGET", new Dictionary<string,string>
        {
            ["configId"] = selected.ConfigId, ["folderId"] = selected.FolderId.ToString("D"),
            ["physicalRoot"] = selected.PhysicalRoot
        }, lease.Context);
        if (active.Target is null && active.Diagnostics.Count == 0)
            active = await resolver.ResolveTargetAsync("BACKUP", new Dictionary<string,string> { ["current_save"]="true" }, lease.Context);
        if (active.Target?.ConfigId != selected.ConfigId || active.Target.FolderId != selected.FolderId) return false;
        if (!MinecraftTargetGuard.TryFinishHandoff(GuardDirectory,DomainId,Guid.Parse(operation),[selected.PhysicalRoot])) return false;
        _receipts.Change(operation, s => s["handoffConfirmed"] = true);
        return true;
    }
}
