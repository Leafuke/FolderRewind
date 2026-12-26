using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class CloudSyncService
{
    private static readonly ConcurrentDictionary<string, OfflineWorker> OfflineWorkers = new(StringComparer.Ordinal);

    private sealed class OfflineWorker
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly CloudJobWakeSignal Wake = new();
        internal Task Work = Task.CompletedTask;
    }

    internal static HistoryOfflineCopyService CreateOfflineCopyService(BackupConfig config, HistoryRuntime runtime)
        => new(runtime, HistoryRepresentationRuntimeFactory.Create(config, runtime),
            token => NativeHistoryApplicationService.BuildEnvironmentAsync(runtime, token),
            (representation, path, hash, token) => HistoryManagedOfflineCache.VerifyNativeStorageAsync(
                Plugins.V3.NativeArtifactHostService.Store(config), representation, path, hash, token));

    internal static async Task<HistoryOfflineStatus> PrepareOfflineVersionAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryOfflineCopyPlan plan, bool? persistPin, CancellationToken token)
    {
        if (!runtime.ConfigId.Matches(config.Id) || !config.SourceFolders.Any(folder => Guid.TryParse(folder.Id, out var id)
            && id == plan.Version.SourceId.Value))
            throw new InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
        var copy = CreateOfflineCopyService(config, runtime);
        RcloneExecutionContext? connection = null;
        IDisposable? dependency = null;
        HistoryManagedOfflineCache? cache = null;
        try
        {
            return await copy.PrepareAsync(plan, persistPin, async (source, representation, ct) =>
            {
                if (cache is null)
                {
                    var target = FreezeTarget(config);
                    var prepared = await PrepareConnectionAsync(config, ct).ConfigureAwait(false);
                    dependency = await AcquireHistoryDependencyAsync(prepared, ct).ConfigureAwait(false);
                    connection = CreateBoundConnection(prepared) ?? throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
                    connection.TargetGuard = () => RequireOfflineConnection(target);
                    cache = new(runtime, new RcloneNativeHistoryTransport(connection, prepared.Cloud.TimeoutSeconds),
                        () => Plugins.V3.NativeArtifactHostService.Store(config), config.Id);
                }
                await cache.DownloadAsync(source, representation, ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        finally { connection?.Dispose(); dependency?.Dispose(); }
    }

    internal static async Task<HistoryOfflineCacheRelease> ReleaseOfflineCacheAsync(BackupConfig config, CancellationToken token)
    {
        var target = FreezeTarget(config);
        var prepared = await PrepareConnectionAsync(config, token).ConfigureAwait(false);
        using var dependency = await AcquireHistoryDependencyAsync(prepared, token).ConfigureAwait(false);
        using var context = CreateBoundConnection(prepared) ?? throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
        context.TargetGuard = () => RequireOfflineConnection(target);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        var transport = new RcloneNativeHistoryTransport(context, prepared.Cloud.TimeoutSeconds);
        var planner = new HistoryRetentionPlanner(runtime, HistoryRepresentationRuntimeFactory.Create(config, runtime),
            token => NativeHistoryApplicationService.BuildEnvironmentAsync(runtime, token), new FileSystemHistoryLocalPayloadStore());
        var cache = new HistoryManagedOfflineCache(runtime, transport, () => Plugins.V3.NativeArtifactHostService.Store(config), config.Id);
        return await cache.ReleaseUnprotectedAsync(ct => planner.PlanAsync(new(config.Archive.KeepCount, HistoryRetentionOperationRoots.Empty), ct),
            transport.VerifyReplicaContentAsync, transport.VerifyObjectContentAsync,
            () => { context.TargetGuard(); context.RequireUnchanged(); }, token).ConfigureAwait(false);
    }

    private static void RequireOfflineConnection(CloudJobTarget target)
    {
        if (!IsFrozenTargetCurrent(target, out _))
            throw RcloneConnectionDiagnostics.InvalidFailure("cloud.target-changed", "CloudJob_TargetChanged");
    }

    internal static void ResumeOfflineCopies(BackupConfig config)
    {
        lock (AutomaticSyncLock)
        {
            if (_automaticSyncStopping) return;
            if (OfflineWorkers.TryGetValue(config.Id, out var running)) { running.Wake.Set(); return; }
            var worker = new OfflineWorker();
            OfflineWorkers[config.Id] = worker;
            worker.Work = Task.Run(async () =>
            {
                try
                {
                    do
                    {
                        var current = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(item => item.Id == config.Id);
                        if (current is null) return;
                        await ReconcileOfflineCopiesAsync(current, worker.Cancellation.Token).ConfigureAwait(false);
                    }
                    while (worker.Wake.TryConsume() && !worker.Cancellation.IsCancellationRequested);
                }
                catch (OperationCanceledException) when (worker.Cancellation.IsCancellationRequested) { }
                catch (Exception error) { LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(CloudSyncService)); }
                finally
                {
                    HostActivity.Current.MarkCompleted();
                    lock (AutomaticSyncLock)
                    {
                        OfflineWorkers.TryRemove(config.Id, out _);
                        var restart = worker.Wake.TryConsume() && !_automaticSyncStopping && !worker.Cancellation.IsCancellationRequested;
                        worker.Cancellation.Dispose();
                        if (restart) ResumeOfflineCopies(config);
                    }
                }
            });
            TaskObserver.Observe(worker.Work, nameof(CloudSyncService));
        }
    }

    internal static async Task StopOfflineCopiesAsync(string configId, CancellationToken token)
    {
        Task? work = null;
        lock (AutomaticSyncLock)
            if (OfflineWorkers.TryGetValue(configId, out var worker))
                work = Task.WhenAll(worker.Cancellation.CancelAsync(), worker.Work);
        if (work is not null) await work.WaitAsync(token).ConfigureAwait(false);
    }

    private static async Task ReconcileOfflineCopiesAsync(BackupConfig config, CancellationToken token)
    {
        var identity = new HistoryConfigId(config.Id);
        if (!NativeHistoryCoreGateway.TryGetRuntime(identity, out var runtime) || runtime is null) return;
        var snapshot = runtime.Offline.Read();
        if (snapshot.Pins.IsEmpty && snapshot.Sources.IsEmpty) return;
        var known = snapshot.Pins.ToDictionary(pin => pin.VersionId);
        var sourceIds = config.SourceFolders.Where(folder => Guid.TryParse(folder.Id, out _))
            .Select(folder => new SourceId(Guid.Parse(folder.Id))).ToHashSet();
        var versions = (await runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false))
            .Where(version => sourceIds.Contains(version.SourceId)
                && (snapshot.Sources.Contains(version.SourceId) || known.GetValueOrDefault(version.VersionId) is { Explicit: true }));
        var service = CreateOfflineCopyService(config, runtime);
        foreach (var version in versions)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var pin = known.GetValueOrDefault(version.VersionId);
                var plan = await service.PreviewAsync(version.VersionId, token, pin?.RepresentationId).ConfigureAwait(false);
                if (plan is null || pin?.Status == HistoryOfflineStatus.Ready && plan.Missing.IsEmpty) continue;
                await PrepareOfflineVersionAsync(config, runtime, plan, pin?.Explicit == true, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(CloudSyncService));
            }
        }
    }
}
