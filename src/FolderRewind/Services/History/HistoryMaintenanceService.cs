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
            if (!store.Read().HasPending && (config.Archive.KeepCount > 0
                || HistoryChainRewriteJournalStore.HasPending(runtime.Repository.Paths.LocalStateRoot)
                || System.IO.Directory.Exists(Plugin.Runtime.Artifacts.NativeArtifactStore.ForConfig(config.DestinationPath, config.Id))))
                worker.Request(store, "startup:" + runtime.Repository.Paths.RepositoryRoot + ":" + DateTimeOffset.UtcNow.ToUnixTimeSeconds());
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
                    if (change.RetentionRelevant && change.Kind is (HistoryChangeKind.TransactionCommitted or HistoryChangeKind.CloudUnionChanged or HistoryChangeKind.PacksImported))
                        Worker.Value.Request(Store(config.Id), "history:" + incarnation + ":" + change.Sequence);
                }
                catch (Exception ex) { LogService.LogWarning(ex.Message, nameof(HistoryMaintenanceService)); }
            });
            Action wake = () => { if (Worker.IsValueCreated) Worker.Value.Wake(config.Id); };
            runtime.CloudJobs.CleanupUnblocked += wake;
            Subscriptions[config.Id] = (feed, runtime.CloudJobs, wake);
        }
    }
    internal static Task RequestAsync(string configId, string marker)
    {
        Worker.Value.Request(Store(configId), marker);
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
        try { Worker.Value.Request(Store(id), reason + ":" + Guid.NewGuid().ToString("N")); Start(); }
        catch (Exception ex) { ReportFailure(id, ex); }
    }
    private static async Task<HistoryMaintenanceState> ExecuteAsync(HistoryMaintenanceJob job, IProgress<string> progress, CancellationToken token)
    {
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
        var cloud = runtime.CloudJobs.Read();
        if (cloud.Jobs.Any(j => j.Protection == History.Cloud.CloudProtectionDisposition.Held)) return HistoryMaintenanceState.WaitingForCloud;
        runtime.CloudJobs.RequireKnownProtection();
        var restore = await NativeHistoryApplicationService.CreateRestoreServiceAsync(config, token).ConfigureAwait(false);
        await restore.RecoverInsideConfigurationAsync(operation, token).ConfigureAwait(false);
        progress.Report("reclaiming");
        var pendingFiles = HistoryChainRewriteJournalStore.PendingRetiredFiles(runtime.Repository.Paths.LocalStateRoot);
        var journals = new HistoryChainRewriteJournalStore(runtime);
        await journals.RecoverAsync(token).ConfigureAwait(false);
        if (HistoryChainRewriteJournalStore.HasPending(runtime.Repository.Paths.LocalStateRoot) && !journals.SharedStorageProtected)
        {
            if (HistoryChainRewriteJournalStore.PendingRetiredFiles(runtime.Repository.Paths.LocalStateRoot) >= pendingFiles)
                throw new InvalidOperationException(journals.WitnessVerificationFailed
                    ? I18n.GetString("Maintenance_WitnessUnavailable")
                    : "[maintenance.reclamation-blocked] Archive reclamation could not safely make progress.");
            return HistoryMaintenanceState.RetryPending;
        }
        var report = await NativeHistoryApplicationService.RunAutomaticCleanupAsync(config, progress, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (report is not null && (report.Issues.Count != 0 || report.Sources.Any(s => s.Issues.Count != 0 || s.Status is "Blocked" or "Incomplete" or "CleanupPending")))
            throw new InvalidOperationException(string.Join("; ", report.Issues.Concat(report.Sources.SelectMany(s => s.Issues)).Select(i => i.Code + ": " + i.Detail)));
        if (journals.SharedStorageProtected)
            throw new InvalidOperationException(I18n.GetString("Maintenance_SharedArchiveProtected"));
        if (report is not null && (report.NativeCollectionIds.Count > 0 || report.Sources.Any(s => s.DeletedArchives > 0)))
            return HistoryMaintenanceState.RetryPending;
        if (System.IO.Directory.Exists(Plugin.Runtime.Artifacts.NativeArtifactStore.ForConfig(config.DestinationPath, config.Id))
            && Plugins.V3.NativeArtifactHostService.Store(config).HasPendingCollections) return HistoryMaintenanceState.RetryPending;
        if (report?.Status == "NeedsCompaction") return HistoryMaintenanceState.NeedsCompaction;
        return HistoryMaintenanceState.Completed;
    }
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
            task.IsSuccess = job.State != HistoryMaintenanceState.NeedsAttention;
            task.IsCompleted = !job.HasPending || job.State is HistoryMaintenanceState.NeedsCompaction or HistoryMaintenanceState.NeedsAttention;
            task.IsIndeterminate = job.IsExecuting;
            task.Log = I18n.Format("Maintenance_JobDetail", job.JobId, job.RequestedGeneration, job.ProcessedGeneration);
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
