using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

/// <summary>Owns automatic maintenance, independently of backup commands, windows and UI task rows.</summary>
internal static class HistoryMaintenanceService
{
    private static readonly Lazy<HistoryMaintenanceCoordinator> Worker = new(Create);
    private static readonly ConcurrentDictionary<string, (IDisposable Feed, HistoryCloudJobJournal Cloud, Action Wake)> Subscriptions
        = new(StringComparer.Ordinal);
    private static HistoryMaintenanceCoordinator Create()
    {
        var activity = new WindowsMaintenanceActivityProbe();
        var worker = new HistoryMaintenanceCoordinator(activity.Sample,
            () => App.IsShuttingDown || NativeHistoryConfigurationOperationGate.ForegroundOperations != 0
                || Plugins.V3.PluginV3BackupRunOwner.HasActiveRuns || KnotLink.KnotLinkCoordinationChannel.HasActiveInteractions,
            ExecuteAsync);
        worker.Changed += Publish;
        worker.Faulted += ReportFailure;
        NativeHistoryConfigurationOperationGate.ForegroundRequested += worker.RequestYield;
        return worker;
    }
    private static HistoryMaintenanceJobStore Store(string id)
        => new(id, HistoryRepositoryPaths.ForConfigDirectory(ConfigService.ConfigDirectory, new(id)).LocalStateRoot);

    internal static void Initialize(BackupConfig config, HistoryRuntime runtime)
    {
        try
        {
            var worker = Worker.Value;
            var store = Store(config.Id);
            worker.Register(store);
            if (store.Read().IsExecuting) store.Update(j => j with { State = HistoryMaintenanceState.WaitingForIdle });
            if ((!store.Read().HasPending || !store.Read().GroupFaults.IsEmpty) && (config.Archive.KeepCount > 0
                || HistoryChainRewriteJournalStore.HasPending(runtime.Repository.Paths.LocalStateRoot)
                || System.IO.Directory.Exists(Plugin.Runtime.Artifacts.NativeArtifactStore.ForConfig(config.DestinationPath, config.Id))))
                worker.Request(store, "startup:" + runtime.Repository.Paths.RepositoryRoot + ":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), recheckAll: true);
            if (store.Read().RequestedGeneration > 0) worker.PublishCurrent(config.Id);
            Attach(config, runtime);
        }
        catch (Exception ex) { ReportFailure(config.Id, ex); }
        finally { Start(); }
    }
    internal static void Attach(BackupConfig config, HistoryRuntime runtime)
    {
        lock (Subscriptions)
        {
            if (Subscriptions.ContainsKey(config.Id)) return;
            var incarnation = Guid.NewGuid().ToString("N");
            var feed = runtime.ChangeFeed.Subscribe(change =>
            {
                if (HistoryMaintenanceExecution.Current is not null) return;
                try
                {
                    if (change.RetentionRelevant && change.Kind is (HistoryChangeKind.TransactionCommitted or HistoryChangeKind.CloudUnionChanged
                        or HistoryChangeKind.PacksImported or HistoryChangeKind.SourceProtectionChanged))
                        Worker.Value.Request(Store(config.Id), "history:" + incarnation + ":" + change.Sequence,
                            change.ChangedProtectionSources.Select(s => s.ToString()).ToHashSet());
                }
                catch (Exception ex) { LogService.LogWarning(ex.Message, nameof(HistoryMaintenanceService)); }
            });
            Action wake = () => { if (Worker.IsValueCreated) Worker.Value.Wake(config.Id); };
            runtime.CloudJobs.CleanupUnblocked += wake;
            Subscriptions[config.Id] = (feed, runtime.CloudJobs, wake);
        }
    }
    internal static Task RequestAsync(string configId, string marker, System.Collections.Generic.IReadOnlySet<string> sources)
    {
        Worker.Value.Request(Store(configId), marker, sources);
        return Task.CompletedTask;
    }
    internal static void Start() { if (!App.IsShuttingDown && Worker.IsValueCreated) Worker.Value.Start(); }
    internal static async Task StopAsync()
    {
        if (Worker.IsValueCreated)
            await Worker.Value.StopAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
    }
    internal static async Task StopForConfigAsync(string id, CancellationToken token)
    {
        if (Worker.IsValueCreated) await Worker.Value.StopForConfigAsync(id, token).ConfigureAwait(false);
        lock (Subscriptions)
            if (Subscriptions.TryRemove(id, out var subscription))
            {
                subscription.Cloud.CleanupUnblocked -= subscription.Wake;
                subscription.Feed.Dispose();
            }
    }
    internal static async ValueTask<IAsyncDisposable> EnterManualAsync(CancellationToken token)
        => await Worker.Value.EnterManualAsync(token).ConfigureAwait(false);
    internal static void RunNow(string id) { Worker.Value.Resume(id, immediately: true); Start(); }
    internal static void TogglePause(string id)
    {
        if (Store(id).Read().State == HistoryMaintenanceState.Paused) { Worker.Value.Resume(id); Start(); }
        else Worker.Value.Pause(id);
    }
    internal static void BackupAuthorized(string id) { if (Worker.IsValueCreated) Worker.Value.Wake(id); }
    internal static void ConfigurationChanged(string id) => RequestAndStart(id, "configuration");
    internal static void ReclamationPending(string id) => RequestAndStart(id, "reclamation");
    private static void RequestAndStart(string id, string reason)
    {
        try { Worker.Value.Request(Store(id), reason + ":" + Guid.NewGuid().ToString("N"), recheckAll: reason == "configuration"); Start(); }
        catch (Exception ex) { ReportFailure(id, ex); }
    }
    private static async Task<HistoryMaintenanceState> ExecuteAsync(HistoryMaintenanceJob job, IProgress<string> progress, CancellationToken token)
    {
        using var activity = HostActivity.Current.Begin();
        using var limits = HistoryMaintenanceExecution.Enter();
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterHistoryAsync(new(job.ConfigId), token, maintenance: true).ConfigureAwait(false);
        var config = await UiDispatcherService.RunOnUiAsync(() => Task.FromResult(
            ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(c => c.Id == job.ConfigId) is { } current
                ? ConfigSnapshotMapper.Copy(current) : null)).ConfigureAwait(false);
        if (config is null) return HistoryMaintenanceState.Completed;
        if (MigrationSetupStateStore.IsBackupPending(ConfigService.ConfigDirectory, config.Id, config.CloudAdoptionPermissionId))
            return HistoryMaintenanceState.WaitingForAuthorization;
        ConfigMutationProtection.RequireWritable(config);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        await ProjectBackupRelocationService.RecoverAsync(config, runtime, token, insideOperation: true).ConfigureAwait(false);
        if (runtime.CloudJobs.HasHeldPayloads()) return HistoryMaintenanceState.WaitingForCloud;
        var restore = await NativeHistoryApplicationService.CreateRestoreServiceAsync(config, token).ConfigureAwait(false);
        await restore.RecoverInsideConfigurationAsync(operation, token).ConfigureAwait(false);
        progress.Report("reclaiming");
        var deferred = job.GroupFaults.Where(f => f.IsDeferred(DateTimeOffset.UtcNow)).ToDictionary(f => f.GroupId);
        var journals = new HistoryChainRewriteJournalStore(runtime);
        var recovery = await journals.RecoverMaintenanceAsync(deferred.Keys.ToHashSet(), token).ConfigureAwait(false);
        var report = await NativeHistoryApplicationService.RunAutomaticCleanupAsync(config, progress, token, deferred, recovery.Blocked).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (report is not null && report.Issues.Count != 0)
            throw new InvalidOperationException(string.Join("; ", report.Issues.Concat(report.Sources.SelectMany(s => s.Issues)).Select(i => i.Code + ": " + i.Detail)));
        var groupState = Store(job.ConfigId).RecordGroupResults(job, report ?? new HistoryCleanupReport(),
            DateTimeOffset.UtcNow, out var incidents);
        foreach (var incident in incidents) NotifyGroupFault(job.ConfigId, job.JobId, incident);
        if (recovery.MoreWork) return HistoryMaintenanceState.RetryPending;
        if (report is not null && (report.NativeCollectionIds.Count > 0 || report.Sources.Any(s => s.DeletedArchives > 0 || s.Status == "Deferred")))
            return HistoryMaintenanceState.RetryPending;
        if (System.IO.Directory.Exists(Plugin.Runtime.Artifacts.NativeArtifactStore.ForConfig(config.DestinationPath, config.Id))
            && Plugins.V3.NativeArtifactHostService.Store(config).HasPendingCollections) return HistoryMaintenanceState.RetryPending;
        if (!groupState.GroupFaults.IsEmpty)
            return groupState.GroupFaults.Any(f => f.Failures < 3) ? HistoryMaintenanceState.WaitingForGroupRetry : HistoryMaintenanceState.GroupsNeedAttention;
        if (report?.Status == "NeedsCompaction") return HistoryMaintenanceState.NeedsCompaction;
        return HistoryMaintenanceState.Completed;
    }
    private static string DescribeGroupFault(HistoryCleanupGroupFault fault, string configId)
        => EncryptionService.SanitizeForLog(string.Join("\n", fault.Issues.Select(i => string.IsNullOrEmpty(i.Detail)
            ? I18n.GetString("Retention_Reason_" + i.Code) : I18n.GetString("Retention_Reason_" + i.Code) + "\n" + i.Detail)), configId);

    private static void NotifyGroupFault(string configId, string jobId, HistoryCleanupGroupFault fault)
        => UiDispatcherService.Enqueue(() => NotificationService.ShowInfoBar(new InAppNotificationRequest
        {
            RecordId = "retention-fault:" + fault.IncidentId,
            Target = new(NotificationTargetKind.Tasks, "retention:" + jobId, ConfigId: configId),
            Title = I18n.Format("Maintenance_GroupFault", fault.Name),
            Message = I18n.GetString("Maintenance_GroupFaultDetail"),
            TechnicalDetails = DescribeGroupFault(fault, configId),
            Severity = NotificationSeverity.Warning, Category = NotificationCategory.Attention, KeepInCenter = true, AlertOnce = true
        }));

    private static void Publish(HistoryMaintenanceJob job)
    {
        UiDispatcherService.Enqueue(() =>
        {
            var key = "retention:" + job.JobId;
            var task = BackupService.ActiveTasks.FirstOrDefault(t => t.IsMaintenance && t.ConfigId == job.ConfigId);
            if (task is not null && task.OperationId != key)
            {
                BackupService.ActiveTasks.Remove(task);
                task = null;
            }
            if (task is null)
            {
                task = new BackupTask { ConfigId = job.ConfigId, JobId = job.JobId, OperationId = key,
                    Kind = BackupTaskKind.Retention, IconGlyph = "\uE74D" };
                BackupService.ActiveTasks.Insert(0, task);
            }
            var name = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(c => c.Id == job.ConfigId)?.Name ?? job.ConfigId;
            var attention = job.State == HistoryMaintenanceState.NeedsAttention && task.MaintenanceState != HistoryMaintenanceState.NeedsAttention;
            task.FolderName = I18n.Format("Maintenance_TaskName", name);
            task.MaintenanceState = job.State;
            task.Status = I18n.GetString("Maintenance_State_" + job.State);
            task.ErrorMessage = job.State == HistoryMaintenanceState.NeedsAttention ? EncryptionService.SanitizeForLog(job.Diagnostic, job.ConfigId) : "";
            task.IsSuccess = job.GroupFaults.IsEmpty && job.State != HistoryMaintenanceState.NeedsAttention;
            task.IsCompleted = !job.HasPending || job.State is HistoryMaintenanceState.NeedsCompaction or HistoryMaintenanceState.NeedsAttention;
            task.IsIndeterminate = job.IsExecuting;
            task.Log = I18n.Format("Maintenance_JobDetail", job.JobId, job.RequestedGeneration, job.ProcessedGeneration);
            foreach (var fault in job.GroupFaults)
                task.Log += "\n" + I18n.Format("Maintenance_GroupFault", fault.Name) + "\n"
                    + DescribeGroupFault(fault, job.ConfigId);
            if (attention)
                NotificationService.ShowInfoBar(new InAppNotificationRequest
                {
                    RecordId = key, Target = new(NotificationTargetKind.Tasks, key, ConfigId: job.ConfigId),
                    Title = task.FolderName, Message = I18n.GetString("Maintenance_Attention"),
                    TechnicalDetails = task.ErrorMessage, Severity = NotificationSeverity.Warning,
                    Category = NotificationCategory.Attention, KeepInCenter = true, AlertOnce = true, AutoCloseMs = 8000
                });
        });
    }
    private static void ReportFailure(string id, Exception error)
        => LogService.LogWarning(EncryptionService.SanitizeForLog(error.Message, id), nameof(HistoryMaintenanceService));
}
