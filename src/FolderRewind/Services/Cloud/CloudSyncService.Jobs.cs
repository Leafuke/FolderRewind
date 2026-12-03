using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class CloudSyncService
{
    private static readonly NotificationExecutionOrigins NotificationOrigins = new(TimeProvider.System);
    private static readonly ConcurrentDictionary<string, CloudWorker> CloudWorkers = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> JobCancellation = new(StringComparer.Ordinal);
    private static readonly CancellationTokenSource CloudStopping = new();
    private sealed class CloudWorker
    {
        public CloudJobWakeSignal Wake { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
    }

    internal static CloudJobTarget FreezeTarget(BackupConfig config)
    {
        var settings = CloudConnectionCatalog.Resolve(config);
        var profile = ConfigService.CurrentConfig.CloudConnections.Single(p => p.Id == settings.ConnectionProfileId);
        var credential = settings.RcloneConfigPath;
        var root = settings.RemoteBasePath;
        var working = settings.WorkingDirectory;
        if (TryResolveRcloneRuntime(settings, out _, out var effectiveWorking, out _)) working = effectiveWorking;
        var revision = "";
        var credentialRevision = "";
        try
        {
            if (Path.IsPathFullyQualified(credential) && File.Exists(credential))
            {
                var bytes = RcloneExecutionContext.ReadConfigurationBytes(credential);
                revision = RcloneCredentialRefresh.TargetRevision(bytes);
                credentialRevision = Convert.ToHexString(SHA256.HashData(bytes));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { /* 缺凭据也先保留接纳证据；不把本地成功变成没有 Job。解析/认证失败由执行阶段明确暂停。 */ }
        return new(profile.Id, profile.ProfileRevision,
            settings.BindingRevision, root, new HistoryConfigId(config.Id).Value, revision,
            Convert.ToHexString(SHA256.HashData(HistoryRepositoryDescriptor.Create(new(config.Id)).ToCanonicalBytes())), credentialRevision, working);
    }

    internal static bool HasAutomaticCloudPermission(BackupConfig config) => config.StorageMode == BackupStorageMode.VersionHistory
        && config.Cloud.Enabled && config.Cloud.WritableEvidence.Length != 0
        && !CloudAdoptionCloudPermissionService.IsPending(config);

    internal static async Task PrepareCloudAdmissionAsync(BackupConfig config, HistoryRuntime runtime, CancellationToken token)
    {
        await using var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
        try
        {
            // 仅接纳此机器今后的备份提交；升级、开启开关不自动追认旧 History 或导入 Pack。
            runtime.CloudJobs.ConfigureAdmission(HasAutomaticCloudPermission(config)
                ? FreezeTarget(config) : null, config.Cloud.PublishMetadataOnly);
        }
        catch (Exception ex) { runtime.CloudJobs.ObserveFailure(ex); }
    }
    internal static async Task InitializeMissingCloudAdmissionAsync(BackupConfig config, CancellationToken token)
    {
        RequireMigrationCloudPermission(config);
        if (config.Cloud.WritableEvidence.Length == 0) throw new InvalidOperationException(I18n.GetString("CloudJob_WriteVerificationRequired"));
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        await using var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
        runtime.CloudJobs.InitializeMissingAdmissionFromNow(FreezeTarget(config), config.Cloud.PublishMetadataOnly);
    }
    internal static async Task CloseCloudAdmissionAsync(BackupConfig config, CancellationToken token)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        await using var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
        // 配置目标变更必须先闭合原区间；失败时配置保存失败，不能留下未知投递位置。
        runtime.CloudJobs.ConfigureAdmission(null);
    }
    private static bool IsFrozenTargetCurrent(HistoryCloudJob job, out BackupConfig? current)
        => IsFrozenTargetCurrent(job.Target, out current);

    private static bool IsFrozenTargetCurrent(CloudJobTarget frozen, out BackupConfig? current)
    {
        current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(p => new HistoryConfigId(frozen.ConfigId).Matches(p.Id));
        if (current is null || current.Cloud.LegacyConversionRequired) return false;
        var target = FreezeTarget(current);
        if (!target.SameLocation(frozen)) return false;
        var settings = CloudConnectionCatalog.Resolve(current);
        return RcloneCredentialRefresh.AcceptsFrozenRevision(settings.RcloneConfigPath, frozen.CredentialRevision,
            RcloneExecutionContext.ReadConfigurationBytes(settings.RcloneConfigPath));
    }

    private static bool AutomaticPublicationPaused(HistoryCloudJob job, BackupConfig? current)
        => job.Automatic && (current?.Cloud.Enabled != true || current.Cloud.PublishMetadataOnly != job.MetadataOnly);
    internal static void ResumeCloudJobs(BackupConfig config)
    {
        if (config.StorageMode != BackupStorageMode.VersionHistory) return;
        ResumeOfflineCopies(config);
        lock (AutomaticSyncLock)
        {
            if (_automaticSyncStopping) return;
            if (CloudWorkers.TryGetValue(config.Id, out var active))
            { active.Wake.Set(); return; }
            var worker = new CloudWorker();
            CloudWorkers[config.Id] = worker;
            worker.Task = Task.Run(async () =>
            {
                try { await RunPendingJobsAsync(config, worker.Wake, CloudStopping.Token).ConfigureAwait(false); }
                finally
                {
                    lock (AutomaticSyncLock)
                    {
                        CloudWorkers.TryRemove(config.Id, out _);
                        // Covers a request arriving after the last read but before worker removal.
                        if (worker.Wake.TryConsume() && !_automaticSyncStopping) ResumeCloudJobs(config);
                    }
                }
            });
            TaskObserver.Observe(worker.Task, nameof(CloudSyncService));
        }
    }
    private static async Task RunPendingJobsAsync(BackupConfig config, CloudJobWakeSignal wake, CancellationToken token)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config.Id, token).ConfigureAwait(false);
        // A late callback may race unsubscription/worker removal: Resume also restarts that worker.
        using var subscription = runtime.ChangeFeed.Subscribe(change =>
        {
            if (change.Kind == HistoryChangeKind.CloudJobChanged) ResumeCloudJobs(config);
        });
        try
        {
            var settings = RunProjectSettingsStepAsync(config.Id, null,
                () => ProjectSettingsPublicationService.ResumeAsync(runtime, config, token), token);
            var uploads = CloudJobScheduler.RunAsync(() =>
            {
                var state = runtime.CloudJobs.Read();
                return state with { Jobs = [.. state.Jobs.Where(job => !job.IsHandoff)] };
            },
                async (job, ct) => { await ExecuteCloudJobAsync(runtime, job, ct, scheduled: true).ConfigureAwait(false); },
                wake, () => _automaticSyncStopping, token);
            await Task.WhenAll(uploads, settings).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(CloudSyncService)); }
    }

    internal static async Task RetryCloudJobsAsync(BackupConfig config, CancellationToken token = default)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
        {
            foreach (var job in runtime.CloudJobs.Read().Jobs.Where(j => !j.IsHandoff && j.Protection == CloudProtectionDisposition.Held
                && j.Phase is CloudJobPhase.NeedsAttention or CloudJobPhase.Paused or CloudJobPhase.RetryableFailure or CloudJobPhase.Canceled))
            {
                if (!IsFrozenTargetCurrent(job, out _)) continue;
                CloudJobAttempt.RequestRetry(runtime.CloudJobs, job, NotificationOrigins, DateTimeOffset.UtcNow);
            }
        }
        ResumeCloudJobs(config);
    }
    internal static async Task RetryCloudJobAsync(BackupConfig project, string id, CancellationToken token)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(project, token);
        await using (var gate = await runtime.MutationGate.EnterAsync(token))
        {
            var job = runtime.CloudJobs.Read().Jobs.Single(j => j.JobId == id);
            if (!CanRetryTask(job) || !IsFrozenTargetCurrent(job, out _))
                throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
            RequireMigrationCloudPermission(project);
            CloudJobAttempt.RequestRetry(runtime.CloudJobs, job, NotificationOrigins, DateTimeOffset.UtcNow);
        }
        ResumeCloudJobs(project);
    }
    internal static bool CanRetryTask(HistoryCloudJob job) => !job.IsHandoff && job.Protection == CloudProtectionDisposition.Held
        && job.Phase is CloudJobPhase.Paused or CloudJobPhase.NeedsAttention or CloudJobPhase.RetryableFailure or CloudJobPhase.Canceled;

    internal static async Task CancelCloudJobAsync(string projectId, string jobId, bool abandonProtection, CancellationToken token = default)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(projectId, token).ConfigureAwait(false);
        await using var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
        var job = runtime.CloudJobs.Read().Jobs.Single(j => j.JobId == jobId);
        if (job.IsHandoff && abandonProtection) throw new InvalidOperationException("[handoff.abandon-via-outbox] Check the handoff receipt before releasing protection.");
        if (job.Protection != CloudProtectionDisposition.Held) return;
        if (JobCancellation.ContainsKey(jobId) || job.Phase is CloudJobPhase.Resolving or CloudJobPhase.Uploading or CloudJobPhase.Verifying or CloudJobPhase.Checking or CloudJobPhase.SyncingMetadata)
        {
            if (abandonProtection) throw new InvalidOperationException(I18n.GetString("CloudJob_RunningCannotRelease"));
            if (JobCancellation.TryGetValue(jobId, out var active)) active.Cancel();
            return;
        }
        runtime.CloudJobs.Update(job with { Phase = CloudJobPhase.Canceled,
            Protection = abandonProtection ? CloudProtectionDisposition.Abandoned : job.Protection });
        if (abandonProtection)
        {
            var config = ConfigService.CurrentConfig.BackupConfigs.Single(c => runtime.ConfigId.Matches(c.Id));
            await CompleteNativeJobTransfersAsync(config, runtime, jobId, token).ConfigureAwait(false);
        }
    }

    private static async Task<HistoryCloudBackupResult> ExecuteCloudJobAsync(HistoryRuntime runtime, HistoryCloudJob initial,
        CancellationToken token, string? explicitLocalPath = null, bool scheduled = false)
    {
        using var notificationOperation = new NotificationOperationScope(new(NotificationTargetKind.CloudProject,
            initial.JobId, initial.ProjectId, JobId: initial.JobId), context: new(initial.JobId, "Cloud"));
        using var diagnosticScope = new BusinessOperationDiagnostics("Cloud");
        HistoryCloudBackupResult Incomplete(string code)
        {
            diagnosticScope.Complete(token.IsCancellationRequested ? "Canceled" : "Blocked", token.IsCancellationRequested ? LogLevel.Info : LogLevel.Warning, "code=" + code);
            return new([], initial.Representations, null, token.IsCancellationRequested, DateTimeOffset.UtcNow) { MetadataOnly = initial.MetadataOnly };
        }
        await CommandSemaphore.WaitAsync(token).ConfigureAwait(false);
        if (_automaticSyncStopping) { CommandSemaphore.Release(); return Incomplete("cloud.job-exit-pending"); }
        NotificationTrigger? notificationTrigger = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        token = cancellation.Token; JobCancellation[initial.JobId] = cancellation;
        var job = initial;
        HistoryCloudBackupResult? delivered = null;
        BackupTask? task = null;
        try
        {
            await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
            {
                job = runtime.CloudJobs.Read().Jobs.Single(j => j.JobId == initial.JobId);
                notificationTrigger = CloudJobAttempt.TakeTrigger(job, scheduled, DateTimeOffset.UtcNow, NotificationOrigins);
                if (notificationTrigger is null) return Incomplete("cloud.job-rescheduled");
                job = job with { Phase = CloudJobPhase.Resolving, Attempt = job.Attempt + 1, Diagnostic = "", FailedPhase = null };
                runtime.CloudJobs.Update(job);
            }
            using var attemptScope = NotificationOperationScope.EnterChild(c => c with { JobAttempt = job.Attempt });
            if (!job.IsHandoff) PublishJobNotification(runtime, job.JobId, notificationTrigger.Value);
            var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(c => new HistoryConfigId(job.ProjectId).Matches(c.Id));
            if (current is not null)
            {
                var credentials = CloudConnectionCatalog.Resolve(current).RcloneConfigPath;
                if (Path.IsPathFullyQualified(credentials) && File.Exists(credentials))
                    await RcloneCredentialRefresh.PrepareStoreAsync(credentials, ConfigService.RcloneTasksDirectory, CloudConnectionCatalog.IsManaged(credentials), token).ConfigureAwait(false);
            }
            if (!IsFrozenTargetCurrent(job, out current) || current is null)
            {
                await UpdateCloudJobAsync(runtime, job with { Phase = CloudJobPhase.NeedsAttention, Diagnostic = "cloud.target-changed" }).ConfigureAwait(false);
                return Incomplete("cloud.target-changed");
            }
            if (AutomaticPublicationPaused(job, current))
            {
                await UpdateCloudJobAsync(runtime, job with { Phase = CloudJobPhase.Paused, Diagnostic = "cloud.job-paused" }).ConfigureAwait(false); return Incomplete("cloud.job-paused");
            }
            RequireMigrationCloudPermission(current);
            var profile = ConfigService.CurrentConfig.CloudConnections.SingleOrDefault(p => p.Id == job.Target.ProfileId);
            using var dependency = profile?.DependsOnLocalOpenList == true ? await OpenListRuntimeService.AcquireDependencyAsync(token).ConfigureAwait(false) : null;
            var config = await PrepareConnectionAsync(current, token).ConfigureAwait(false);
            using var context = CreateBoundConnection(config) ?? throw new InvalidOperationException(I18n.GetString("CloudSetup_ExplicitConfigRequired"));
            if (config.Cloud.WritableEvidence != context.TargetRevisionEvidence + "|" + context.RemoteRoot)
                throw new InvalidOperationException("[connection.write-verification-required] " + I18n.GetString("CloudJob_WriteVerificationRequired"));
            context.TargetGuard = () =>
            {
                if (!IsFrozenTargetCurrent(job, out var now) || now is null || AutomaticPublicationPaused(job, now)
                    || now.Cloud.WritableEvidence != context.TargetRevisionEvidence + "|" + context.RemoteRoot)
                    throw new InvalidOperationException("[cloud.target-changed] " + I18n.GetString("CloudJob_TargetChanged"));
                RequireMigrationCloudPermission(now);
            };
            using var connection = new RcloneExecutionScope(context, owns: false);
            await RunOnUIAsync(() =>
            {
                task = CloudJobTaskRegistry.BeginAttempt(BackupService.ActiveTasks, config.Id, job.JobId, config.Name);
                task.Status = I18n.GetString(job.MetadataOnly ? "CloudPublication_PublishingCatalog" : "CloudJob_Uploading");
            }).ConfigureAwait(false);
            var activeTask = task ?? throw new InvalidOperationException("Cloud task was not registered on the UI owner.");
            var transport = new RcloneNativeHistoryTransport(context, config.Cloud.TimeoutSeconds, config.Cloud.VerifyAfterUpload || job.IsHandoff);
            var metadata = new HistoryMetadataSyncService(runtime, transport);
            var publication = new HistoryCloudPublicationService(runtime, transport, context.IsDirectWebDav);
            await publication.RequireExistingAsync(job.Target, token).ConfigureAwait(false);
            await RunProjectSettingsStepAsync(config.Id, job.JobId,
                () => ProjectSettingsPublicationService.PrepareAsync(runtime, job, config, context, token), token).ConfigureAwait(false);
            transport.BeforeLocalUpload = async ct =>
            {
                await publication.RequireExistingAsync(job.Target, ct).ConfigureAwait(false);
                transport.BeforeLocalUpload = null;
            };
            await runtime.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
            var graph = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(r => r.RepresentationId);
            var closure = job.Representations.SelectMany(id => ExactReplicaPreparation.Closure(graph[id], graph)).Select(r => r.RepresentationId).Distinct().ToArray();
            var intents = job.UploadIntents.ToDictionary(i => i.RepresentationId);
            foreach (var id in closure) if (!intents.ContainsKey(id)) intents.Add(id, new(id, ReplicaId.New(), null));
            job = job with { UploadIntents = [.. intents.Values], Phase = job.MetadataOnly ? CloudJobPhase.SyncingMetadata : CloudJobPhase.Uploading };
            await UpdateCloudJobAsync(runtime, job).ConfigureAwait(false); // 稳定 ReplicaId 必须先于对应远端写入落盘。
            async Task ObservePhaseAsync(CloudJobPhase phase, CancellationToken ct)
            {
                await using (var gate = await runtime.MutationGate.EnterAsync(ct).ConfigureAwait(false))
                {
                    if (job.Phase == phase) return;
                    job = job with { Phase = phase };
                    runtime.CloudJobs.Update(job);
                }
                await RunOnUIAsync(() => activeTask.Status = I18n.GetString("CloudJob_Phase_" + phase)).ConfigureAwait(false);
            }
            transport.ObserveJobPhase = ObservePhaseAsync;
            var publishedPacks = 0;
            async Task<HistoryMetadataSyncResult> SyncMetadataAsync(CancellationToken ct)
            {
                await ObservePhaseAsync(CloudJobPhase.SyncingMetadata, ct).ConfigureAwait(false);
                var anchor = await publication.RequireExistingAsync(job.Target, ct).ConfigureAwait(false);
                var synced = await metadata.SyncExistingAsync(ct).ConfigureAwait(false);
                publishedPacks += synced.UploadedPacks;
                if (synced.Succeeded && anchor is null)
                    await publication.RequireExistingAsync(job.Target, ct).ConfigureAwait(false);
                return synced;
            }
            var service = new HistoryCloudBackupService(runtime, transport, SyncMetadataAsync);
            var catalog = (await runtime.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value;
            Task<string?> LocalPath(RepresentationId id, CancellationToken _) => Task.FromResult(
                explicitLocalPath is not null && job.Representations.Length == 1 && job.Representations[0] == id ? explicitLocalPath
                    : catalog?.Entries.Where(e => e.RepresentationId == id && e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath)
                        .Select(e => e.Locator.AbsolutePath).FirstOrDefault(File.Exists));
            HistoryReplicaPayloadProtocol payloads = new(LocalPath);
            if (closure.Any(id => graph[id].Kind == RepresentationKind.PluginArtifact)) payloads = new NativeArtifactReplicaService(Plugins.V3.NativeArtifactHostService.Store(config),
                new HistoryReplicaSyncService(runtime, transport, SyncMetadataAsync))
                .ForJob(runtime, job, LocalPath, config.Id);
            var result = job.MetadataOnly
                ? new HistoryCloudBackupResult([], [], await SyncMetadataAsync(token).ConfigureAwait(false), false, DateTimeOffset.UtcNow) { MetadataOnly = true }
                : await service.UploadClosureAsync(job.Representations, LocalPath, token, id => intents[id].ReplicaId,
                async (manifest, ct) =>
                {
                    var intent = intents[manifest.RepresentationId];
                    if (intent.Manifest is { } previous && !HistoryCloudReplicaValidity.Matches(manifest, previous))
                        throw new InvalidDataException("[cloud.payload-changed] Payload differs from the durable upload intent.");
                    intents[manifest.RepresentationId] = intent with { Manifest = manifest };
                    await using var gate = await runtime.MutationGate.EnterAsync(ct).ConfigureAwait(false);
                    job = job with { UploadIntents = [.. intents.Values] }; runtime.CloudJobs.Update(job);
                }, payloads).ConfigureAwait(false);
            var failureDetail = "";
            if (result.Complete)
            {
                await publication.VerifyPublishedAsync(job.Target, job.PackId, result.Items, token).ConfigureAwait(false);
                context.TargetGuard();
                await using var gate = await runtime.MutationGate.EnterAsync(CancellationToken.None).ConfigureAwait(false);
                job = job with
                {
                    Phase = CloudJobPhase.Succeeded,
                    Protection = job.IsHandoff ? CloudProtectionDisposition.Held : CloudProtectionDisposition.Released,
                    PublishedPacks = publishedPacks,
                    PublishedRepresentations = [.. result.Items.Where(item => item.ReplicaId is not null && item.RemoteCheck is not null)
                        .Select(item => new CloudPublishedRepresentationEvidence(item.RepresentationId, item.ReplicaId!.Value, item.RemoteCheck!.Value))]
                };
                runtime.CloudJobs.Update(job); // 成功终态与解除保护一并原子持久化。
                delivered = result;
                try { if (!job.MetadataOnly && !job.IsHandoff) await CompleteNativeJobTransfersAsync(config, runtime, job.JobId, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup) { LogService.LogWarning(CloudCommandSecurity.Redact(cleanup.Message), nameof(CloudSyncService)); }
            }
            else
            {
                var diagnostic = result.Canceled ? "cloud.job-canceled" : string.Join("\n", result.Items.Where(i => i.State == HistoryCloudItemState.Failed).Select(i => i.Diagnostic));
                if (result.Missing.Count > 0) diagnostic += "\n[cloud.payload-missing] " + string.Join(", ", result.Missing);
                if (result.Metadata?.Succeeded == false) diagnostic += "\n[cloud.metadata-sync-failed] " + result.Metadata.Diagnostic;
                failureDetail = CloudCommandSecurity.Redact(diagnostic);
                await RecordJobFailureAsync(runtime, job, diagnostic, result.Canceled).ConfigureAwait(false);
            }
            if (result.Complete && !job.IsHandoff) await PublishDisplayAfterSuccessAsync(runtime, context, config, job, publication).ConfigureAwait(false);
            await RunOnUIAsync(() =>
            {
                activeTask.IsCompleted = true; activeTask.IsSuccess = result.Complete; activeTask.IsIndeterminate = false;
                activeTask.Status = I18n.GetString(result.Complete ? job.IsHandoff ? "HistoryHandoff_PayloadUploaded" : job.MetadataOnly ? "CloudPublication_CatalogPublished" : "CloudJob_Phase_Succeeded"
                    : result.Canceled ? "CloudJob_Phase_Canceled" : "CloudJob_ProtectedPending");
                activeTask.ErrorMessage = result.Complete ? "" : result.Canceled ? I18n.GetString("Common_Canceled")
                    : CloudFailurePresentation.Message(CloudFailurePresentation.Kind("", failureDetail));
                if (!result.Complete) activeTask.Log += "\n" + failureDetail;
            }).ConfigureAwait(false);

            if (result.Complete && !job.IsHandoff)
                await RunProjectSettingsStepAsync(config.Id, job.JobId,
                    () => ProjectSettingsPublicationService.CompleteAsync(runtime, job, config, context, token), token).ConfigureAwait(false);
            diagnosticScope.Complete(result.Complete ? "Success" : result.Canceled ? "Canceled" : "Failed",
                result.Complete || result.Canceled ? LogLevel.Info : LogLevel.Error,
                $"job={job.JobId}; jobAttempt={job.Attempt}; phase={job.Phase}; items={result.Items.Count}; missing={result.Missing.Count}");
            return result;
        }
        catch (Exception ex)
        {
            RcloneCredentialDiagnosticReporter.Report(ex, nameof(CloudSyncService));
            var diagnostic = CloudCommandSecurity.Redact(ex.Message);
            if (delivered is not null)
            {
                diagnosticScope.Complete("SuccessWithWarnings", LogLevel.Warning, $"job={job.JobId}; jobAttempt={job.Attempt}; failureStage=post-action");
                LogService.LogWarning("JobId: " + job.JobId + " " + diagnostic, nameof(CloudSyncService));
                return delivered;
            }
            try { await RecordJobFailureAsync(runtime, job, diagnostic, token.IsCancellationRequested).ConfigureAwait(false); }
            catch (Exception journal) { runtime.CloudJobs.ObserveFailure(journal); }
            if (task is not null) await RunOnUIAsync(() =>
            {
                task.IsCompleted = true; task.IsSuccess = false; task.IsIndeterminate = false;
                task.Status = I18n.GetString(token.IsCancellationRequested ? "CloudJob_Phase_Canceled" : "CloudJob_ProtectedPending");
                task.ErrorMessage = token.IsCancellationRequested ? I18n.GetString("Common_Canceled") : CloudFailurePresentation.Message(CloudFailurePresentation.Kind(ex));
                task.Log += "\n" + diagnostic;
            }).ConfigureAwait(false);
            diagnosticScope.Complete(token.IsCancellationRequested ? "Canceled" : "Failed", token.IsCancellationRequested ? LogLevel.Info : LogLevel.Error,
                $"job={job.JobId}; jobAttempt={job.Attempt}; failureStage={job.Phase}");
            diagnosticScope.Failure(ex, token.IsCancellationRequested);

            return Incomplete(diagnostic);
        }
        finally
        {
            if (!job.IsHandoff && notificationTrigger is { } trigger) PublishJobNotification(runtime, initial.JobId, trigger);
            JobCancellation.TryRemove(initial.JobId, out _); CommandSemaphore.Release();
        }
    }
    private static Task CompleteNativeJobTransfersAsync(BackupConfig config, HistoryRuntime runtime, string jobId, CancellationToken token)
    {
        if (!System.IO.Directory.Exists(Plugin.Runtime.Artifacts.NativeArtifactStore.ForConfig(config.DestinationPath, config.Id))) return Task.CompletedTask;
        return NativeArtifactReplicaService.CompleteJobAsync(Plugins.V3.NativeArtifactHostService.Store(config), jobId, token);
    }

    private static async Task UpdateCloudJobAsync(HistoryRuntime runtime, HistoryCloudJob job)
    {
        await using var gate = await runtime.MutationGate.EnterAsync(CancellationToken.None).ConfigureAwait(false);
        runtime.CloudJobs.Update(job);
    }
    private static async Task RecordJobFailureAsync(HistoryRuntime runtime, HistoryCloudJob job, string diagnostic, bool canceled)
    {
        await using var gate = await runtime.MutationGate.EnterAsync(CancellationToken.None).ConfigureAwait(false);
        job = runtime.CloudJobs.Read().Jobs.Single(j => j.JobId == job.JobId);
        if (job.Protection != CloudProtectionDisposition.Held) return;
        var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(c => new HistoryConfigId(job.ProjectId).Matches(c.Id));
        var maximumAttempts = Math.Clamp(current?.Cloud.RetryCount ?? 0, 0, 5) + 1;
        var paused = AutomaticPublicationPaused(job, current);
        var retryable = !canceled && job.Attempt < maximumAttempts && !diagnostic.Contains("[connection.", StringComparison.Ordinal)
            && !diagnostic.Contains("[cloud.target-changed]", StringComparison.Ordinal) && !diagnostic.Contains("[cloud.manifest-invalid]", StringComparison.Ordinal)
            && !diagnostic.Contains("[cloud.payload-missing]", StringComparison.Ordinal) && !diagnostic.Contains("[cloud.payload-changed]", StringComparison.Ordinal)
            && !diagnostic.Contains("[cloud.publication-", StringComparison.Ordinal);
        runtime.CloudJobs.Update(job with
        {
            Phase = paused ? CloudJobPhase.Paused : canceled ? CloudJobPhase.Canceled : retryable ? CloudJobPhase.RetryableFailure : CloudJobPhase.NeedsAttention,
            NextEligibleUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Min(900, 5 * Math.Pow(2, job.Attempt)) + Random.Shared.NextDouble() * 3),
            Diagnostic = diagnostic,
            FailedPhase = job.Phase
        });
    }
}
