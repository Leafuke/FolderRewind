using FolderRewind.History.Representation;
using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.History.Migration;
using FolderRewind.History.Legacy;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Application;

public static class NativeHistoryCoreGateway
{
    private static readonly HistoryRuntimeManager Runtimes = new((detail, source) => LogService.LogWarning(detail, source));
    private static readonly ConcurrentDictionary<string, string> Failed = new(StringComparer.Ordinal);

    public static async Task InitializeAsync(AppConfig appConfig, string configDirectory, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(
            appConfig.BackupConfigs.Where(item => item is not null).ToArray(),
            configDirectory,
            cancellationToken).ConfigureAwait(false);
        if (appConfig.Legacy182UpgradePending)
        {
            NotificationService.ShowInfo(I18n.GetString("LegacyMigration_Notice"));
            await ConfigService.UpdateAndSaveAsync((current, edit) =>
                edit.Set(() => current.Legacy182UpgradePending, v => current.Legacy182UpgradePending = v, false)).ConfigureAwait(false);
        }
    }

    public static async Task InitializeAsync(
        IReadOnlyList<BackupConfig> configs,
        string configDirectory,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LegacyHistoryRecord>? legacy = null;
        foreach (var config in configs)
        {
            if (config.StorageMode != BackupStorageMode.VersionHistory) continue;
            if (DataMigrationService.IsAwaitingHistory(config))
            { Failed[new HistoryConfigId(config.Id).Value] = I18n.GetString("Migration_AwaitingHistory"); continue; }
            try
            {
                var runtime = await EnsureReadyAsync(config, configDirectory, legacy, cancellationToken).ConfigureAwait(false);
                await (await NativeHistoryApplicationService.CreateRestoreServiceAsync(config, cancellationToken).ConfigureAwait(false))
                    .RecoverIncompleteAsync(cancellationToken).ConfigureAwait(false);
                await ProjectBackupRelocationService.RecoverAsync(config, runtime, cancellationToken).ConfigureAwait(false);
                await new LegacyTakeoverService(configDirectory, new HistoryConfigId(config.Id))
                    .ResumeAsync(runtime, MigrationSources(config), config.DestinationPath, cancellationToken).ConfigureAwait(false);
                CloudSyncService.ResumeCloudJobs(config);
                HistoryMaintenanceService.Initialize(config, runtime);
            }
            catch
            {
                // EnsureReadyAsync records a per-configuration diagnostic. A failed legacy
                // migration must not prevent unrelated configurations from starting.
            }
        }
    }

    public static async Task<HistoryRuntime> EnsureReadableAsync(BackupConfig config, CancellationToken cancellationToken = default)
    {
        RequireVersionHistory(config);
        var identity = new HistoryConfigId(config.Id);
        var directory = ConfigService.ConfigDirectory;
        var runtime = await Runtimes.GetOrCreateAsync(identity, (_, token) => Task.Run(() =>
        {
            var paths = HistoryRepositoryPaths.ForConfigDirectory(directory, identity);
            // Reading an existing repository must not trigger legacy takeover or persist a binding.
            var descriptor = HistoryRepositoryDescriptor.Parse(File.ReadAllBytes(paths.DescriptorPath));
            if (descriptor.ConfigId != identity) throw new HistoryIntegrityConflictException("Repository identity differs from configuration.");
            return new FileHistoryRepository(identity, paths) { StorageOwnership = ProjectArchiveStorage.Ownership };
        }, token), cancellationToken).ConfigureAwait(false);
        NativeHistoryApplicationService.AttachInteropReplay(config, runtime);
        await Task.Run(() => runtime.RefreshLocalStateHealthAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        return runtime;
    }

    public static Task<HistoryRuntime> EnsureReadyAsync(
        BackupConfig config,
        CancellationToken cancellationToken = default)
        => EnsureReadyAsync(config, ConfigService.ConfigDirectory, legacy: null, cancellationToken);

    public static async Task<HistoryRuntime> EnsureReadyAsync(
        string configId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = new HistoryConfigId(configId);
        var config = await UiDispatcherService.RunOnUiAsync(() => Task.FromResult(
            ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(item => identity.Matches(item.Id))))
            .ConfigureAwait(false);
        if (config is null)
            throw new InvalidOperationException($"Native History configuration '{configId}' does not exist.");
        return await EnsureReadyAsync(config, cancellationToken).ConfigureAwait(false);
    }

    public static void EnsureReady(string configId)
    {
        var id = new HistoryConfigId(configId);
        if (Runtimes.TryGet(id, out _)) return;
        throw new InvalidOperationException(
            "Native History is not ready for this configuration. " + Failed.GetValueOrDefault(id.Value, "Initialization has not completed."));
    }

    public static HistoryRuntime GetRequiredRuntime(string configId)
    {
        var id = new HistoryConfigId(configId);
        if (Runtimes.TryGet(id, out var runtime) && runtime is not null) return runtime;
        EnsureReady(configId);
        throw new InvalidOperationException("Native History runtime lookup failed after readiness validation.");
    }

    public static bool TryGetRuntime(HistoryConfigId configId, out HistoryRuntime? runtime)
        => Runtimes.TryGet(configId, out runtime);

    public static async Task DetachActiveConfigAsync(
        string configId,
        CancellationToken cancellationToken = default)
    {
        var id = new HistoryConfigId(configId);
        await HistoryMaintenanceService.StopForConfigAsync(configId, cancellationToken).ConfigureAwait(false);
        await CloudSyncService.StopOfflineCopiesAsync(configId, cancellationToken).ConfigureAwait(false);
        Failed.TryRemove(id.Value, out _);
        var runtime = await Runtimes.RemoveAsync(id, cancellationToken).ConfigureAwait(false);
        if (runtime is null)
            return;

        await using (await runtime.MutationGate.EnterAsync(cancellationToken).ConfigureAwait(false))
        {
            // Removing an active configuration only detaches its in-process runtime.
            // Repository packs, payloads, local replica state, and credentials stay on disk.
        }
        await runtime.DisposeAsync().ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<string>> ListBackupFilesAsync(
        string configId,
        SourceId sourceId,
        CancellationToken cancellationToken = default)
    {
        var (entries, references) = await QueryBackupFileReferencesAsync(configId, sourceId, cancellationToken).ConfigureAwait(false);
        return entries.Where(item => !item.IsSuppressed).Select(item => references[item.VersionId]).ToArray();
    }

    public static async Task<IReadOnlyDictionary<VersionId, string>> GetBackupFileReferencesAsync(
        string configId, SourceId sourceId, CancellationToken cancellationToken = default)
        => (await QueryBackupFileReferencesAsync(configId, sourceId, cancellationToken).ConfigureAwait(false)).References;

    private static async Task<(IReadOnlyList<TimelineEntrySummary> Entries, IReadOnlyDictionary<VersionId, string> References)>
        QueryBackupFileReferencesAsync(string configId, SourceId sourceId, CancellationToken cancellationToken)
    {
        var runtime = await EnsureReadyAsync(configId, cancellationToken).ConfigureAwait(false);
        return await new HistoryPresentationQueryService(runtime)
            .QueryFileReferencesAsync(sourceId, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> SetVersionPinAsync(string configId, SourceId sourceId, VersionId versionId,
        bool pinned, CancellationToken cancellationToken = default)
    {
        var runtime = await EnsureReadyAsync(configId, cancellationToken).ConfigureAwait(false);
        if (await runtime.Query.GetVersionAsync(versionId, cancellationToken).ConfigureAwait(false) is not { } version
            || version.SourceId != sourceId || !version.ConfigId.Matches(configId)) return false;
        await runtime.Annotations.SetPinAsync(new(HistoryAnnotationTargetKind.Version, versionId.Value), pinned, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public static async Task<IReadOnlyList<TimelineEntrySummary>> ListVersionsAsync(string configId, SourceId sourceId, bool includeSuppressed = false,
        CancellationToken cancellationToken = default)
    {
        var runtime = await EnsureReadyAsync(configId, cancellationToken).ConfigureAwait(false);
        return (await new HistoryPresentationQueryService(runtime).QueryAsync(sourceId, includeSuppressed, cancellationToken).ConfigureAwait(false)).Timeline;
    }

    public static async Task<TimelineEntrySummary?> FindVersionByFileAsync(string configId, SourceId sourceId, string fileName,
        CancellationToken cancellationToken = default)
    {
        var entries = await ListVersionsAsync(configId, sourceId, true, cancellationToken).ConfigureAwait(false);
        var id = HistoryVersionFileSelector.FindUnique(entries.Select(item => (item.VersionId, item.FileName)), fileName);
        if (id is null) return null;
        var version = await GetRequiredRuntime(configId).Query.GetVersionAsync(id.Value, cancellationToken).ConfigureAwait(false);
        return version is not null && version.SourceId == sourceId && version.ConfigId.Matches(configId)
            ? entries.First(item => item.VersionId == id) : null;
    }

    public static async Task<TimelineEntrySummary?> FindVersionByIdAsync(string configId, SourceId sourceId, VersionId versionId,
        CancellationToken cancellationToken = default)
    {
        var runtime = await EnsureReadyAsync(configId, cancellationToken).ConfigureAwait(false);
        var version = await runtime.Query.GetVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (version is null || version.SourceId != sourceId || !version.ConfigId.Matches(configId)) return null;
        return (await new HistoryPresentationQueryService(runtime)
            .QueryAsync(sourceId, includeSuppressed: true, cancellationToken).ConfigureAwait(false))
            .Timeline.FirstOrDefault(item => item.VersionId == versionId);
    }

    // The orchestrator has already recovered this runtime under the configuration gate.
    // Keep the health refresh BEFORE CommitAsync enters its mutation gate: capture may have
    // exposed a new pending journal since preflight. Commit also checks health/local state itself.
    internal static async Task<HistoryCommitBatch> CommitBackupInsideOperationAsync(
        HistoryRuntime runtime, NativeHistoryConfigurationOperationGate.Lease operation,
        HistoryConfigSnapshot configSnapshot, IEnumerable<SourceCaptureResult> results,
        BackupInvocationKind kind, DateTimeOffset startedAtUtc, string? comment = null,
        CancellationToken cancellationToken = default, HistoryCommitIntent intent = HistoryCommitIntent.AdvanceBranch,
        HistorySafetySnapshotIntent? safetySnapshotIntent = null, bool protect = false,
        HistoryWorkingStatePreservation? preservation = null, HistoryHandoffCaptureCommit? handoff = null)
    {
        operation.Require(runtime.ConfigId);
        if (runtime.ConfigId != configSnapshot.ConfigId) throw new InvalidOperationException("Backup runtime belongs to another configuration.");
        cancellationToken.ThrowIfCancellationRequested();
        await runtime.RefreshLocalStateHealthAsync(cancellationToken).ConfigureAwait(false);
        return await CommitBackupCoreAsync(runtime, configSnapshot, results, kind, startedAtUtc, comment,
            cancellationToken, intent, safetySnapshotIntent, protect, preservation, handoff).ConfigureAwait(false);
    }

    private static async Task<HistoryCommitBatch> CommitBackupCoreAsync(
        HistoryRuntime runtime, HistoryConfigSnapshot configSnapshot, IEnumerable<SourceCaptureResult> results,
        BackupInvocationKind kind, DateTimeOffset startedAtUtc, string? comment, CancellationToken cancellationToken,
        HistoryCommitIntent intent, HistorySafetySnapshotIntent? safetySnapshotIntent, bool protect, HistoryWorkingStatePreservation? preservation,
        HistoryHandoffCaptureCommit? handoff)
    {
        var workspace = (await runtime.WorkspaceStore.LoadAsync(cancellationToken).ConfigureAwait(false)).Value;
        long revision = workspace?.StateRevision ?? -1;
        var baselines = workspace?.SourceBaselines.ToDictionary(item => item.SourceId) ?? [];
        var normalized = new List<SourceCaptureResult>();
        foreach (var result in results)
        {
            baselines.TryGetValue(result.SourceId, out var baseline);
            var tips = baseline?.BaseVersionId is { } baseId
                ? await runtime.Query.GetMaterializationPolicyTipsAsync(baseId, cancellationToken).ConfigureAwait(false)
                : [];
            normalized.Add(new SourceCaptureResult(
                result.SourceId, result.Outcome, result.CaptureScope, result.StateFingerprint,
                result.ExistingVersionId, result.RepresentationCandidate, result.LocalReplicaCandidate,
                result.PayloadCandidate, result.ConcurrencyFence?.WorkspaceRevision ?? revision,
                result.ConcurrencyFence is { } fence ? fence.BaseVersionId : result.ExpectedBaseVersionId ?? baseline?.BaseVersionId, result.CleanupHandle,
                result.Diagnostics, result.ConcurrencyFence?.PolicyTips ?? tips.Select(item => item.UpdateId).ToImmutableArray(), result.BaselineCandidate,
                result.EffectiveSourceBoundary, result.VersionMetadataCandidates)
                { ReservedVersionId = result.ReservedVersionId,
                    CommitParticipant = result.CommitParticipant, CapturedDirectory = result.CapturedDirectory,
                    SourceEqualityUnconfirmed = result.SourceEqualityUnconfirmed });
        }
        var committed = await runtime.Commit.CommitAsync(new HistoryCommitRequest(
            configSnapshot,
            new HistoryBackupInvocation(
                intent == HistoryCommitIntent.AdvanceBranch && FolderRewind.Services.KnotLink.MinecraftInteropService.Active.Value is { Kind: "backup" or "backupAll" } work
                    ? new RunId(work.GuidId) : RunId.New(), startedAtUtc, DateTimeOffset.UtcNow, kind, HistoryProvenance.Native("app"), comment ?? string.Empty),
            workspace,
            normalized,
            branchCreationIntent: preservation?.Branch,
            intent: intent,
            affectedSourceIds: normalized.Select(item => item.SourceId),
            safetySnapshotIntent: safetySnapshotIntent, protect: protect,
            validateProtectedReuse: protect ? async (id, token) =>
            {
                var config = await UiDispatcherService.RunOnUiAsync(() => Task.FromResult(
                    ConfigService.CurrentConfig.BackupConfigs.Single(c => configSnapshot.ConfigId.Matches(c.Id)))).ConfigureAwait(false);
                var restore = await NativeHistoryApplicationService.CreateRestoreServiceAsync(config, token).ConfigureAwait(false);
                var assessment = await restore.AssessVersionAsync(id, MaterializationFidelity.Exact,
                    FolderRewind.History.Representation.AssessmentDepth.Deep, token).ConfigureAwait(false);
                return assessment.Readiness == HistoryReadiness.Ready && assessment.Selected is not null;
            } : null) { WorkingStatePreservation = preservation, HandoffCapture = handoff }, cancellationToken).ConfigureAwait(false);
        foreach (var result in normalized.Where(item => item.BaselineCandidate is not null))
        {
            var version = committed.NewVersions.Single(item => item.SourceId == result.SourceId);
            var representation = committed.NewRepresentations.Single(item => item.VersionId == version.VersionId
                && item.RepresentationId == result.RepresentationCandidate!.RepresentationId);
            try
            {
                await runtime.CaptureBaselines.SaveAsync(
                    result.SourceId,
                    result.BaselineCandidate! with { ContentRealizationId =
                        (await runtime.WorkspaceStore.LoadAsync(CancellationToken.None).ConfigureAwait(false)).Value!
                            .GetSourceState(result.SourceId).ContentRealizationId },
                    version.VersionId,
                    representation,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogService.LogWarning(
                    $"Native History committed, but the disposable capture baseline cache was not updated: {ex.Message}",
                    nameof(NativeHistoryCoreGateway));
            }
        }
        return committed;
    }

    internal static Task<SourceCaptureBaseline?> LoadCaptureBaselineInsideOperationAsync(
        HistoryRuntime runtime, NativeHistoryConfigurationOperationGate.Lease operation, SourceId sourceId,
        CancellationToken cancellationToken = default)
    {
        operation.Require(runtime.ConfigId);
        cancellationToken.ThrowIfCancellationRequested();
        return LoadCaptureBaselineCoreAsync(runtime, sourceId, cancellationToken);
    }

    private static async Task<SourceCaptureBaseline?> LoadCaptureBaselineCoreAsync(
        HistoryRuntime runtime, SourceId sourceId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var baseline = await runtime.CaptureBaselines.LoadAsync(sourceId, cancellationToken).ConfigureAwait(false);
            if (baseline is null) return null;
            var workspaceLoad = await runtime.WorkspaceStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (workspaceLoad.Status is DeviceLocalStateStatus.Corrupt or DeviceLocalStateStatus.Inaccessible)
                throw new InvalidOperationException($"Workspace recovery is required: {workspaceLoad.Diagnostic}");
            if (SourceCaptureBaselinePolicy.IsApplicableToWorkspace(baseline, workspaceLoad.Value)
                && await HistoryCaptureBaselineRepair.IsLocallyAvailableAsync(runtime, baseline, cancellationToken).ConfigureAwait(false))
            {
                return baseline.BaseRepresentationKind == RepresentationKind.PluginArtifact
                    && baseline.ContentRealizationId != workspaceLoad.Value!.GetSourceState(sourceId).ContentRealizationId
                    ? baseline with { RequiresContentValidation = true } : baseline;
            }

            if (await runtime.CaptureBaselines.RemoveAsync(
                    sourceId,
                    baseline.Revision,
                    cancellationToken).ConfigureAwait(false))
            {
                LogService.LogWarning(
                    $"Discarded stale capture baseline for Source '{sourceId}' because it no longer matches the active Workspace.",
                    nameof(NativeHistoryCoreGateway));
                return null;
            }
        }
        return null;
    }

    private static async Task<HistoryRuntime> EnsureReadyAsync(
        BackupConfig config,
        string configDirectory,
        IReadOnlyList<LegacyHistoryRecord>? legacy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        RequireVersionHistory(config);
        var configId = new HistoryConfigId(config.Id);
        using var recoveryScope = !Runtimes.TryGet(configId, out _) && NotificationOperationScope.Current is null
            ? new NotificationOperationScope(new(NotificationTargetKind.History, ConfigId: config.Id), context: new("", "Recovery")) : null;
        using var recoveryDiagnostics = recoveryScope is not null ? new BusinessOperationDiagnostics("Recovery") : null;
        try
        {
            var runtime = await Runtimes.GetOrCreateAsync(
                configId,
                (_, token) => OpenRepositoryAsync(config, configDirectory, legacy, token),
                cancellationToken).ConfigureAwait(false);
            NativeHistoryApplicationService.AttachInteropReplay(config, runtime);
            // Cached Runtime instances can acquire a pending journal after initialization.
            // Report readiness now; the caller's config-operation recovery entry owns repair.
            await runtime.RefreshLocalStateHealthAsync(cancellationToken).ConfigureAwait(false);
            HistoryMaintenanceService.Attach(config, runtime);
            Failed.TryRemove(configId.Value, out _);
            recoveryDiagnostics?.Complete("Ready", detail: "config=" + config.Id);
            return runtime;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            recoveryDiagnostics?.Complete("Canceled");
            throw;
        }
        catch (Exception ex)
        {
            recoveryDiagnostics?.Complete("Failed", LogLevel.Error, "failureStage=initialization");
            Failed[configId.Value] = ex.Message;
            LogService.LogError(
                $"Failed to initialize History Workspace for config '{configId.Value}': {ex.Message}",
                nameof(NativeHistoryCoreGateway),
                ex);
            throw;
        }
    }

    private static async Task<FileHistoryRepository> OpenRepositoryAsync(
        BackupConfig config,
        string configDirectory,
        IReadOnlyList<LegacyHistoryRecord>? legacy,
        CancellationToken cancellationToken)
    {
        var configId = new HistoryConfigId(config.Id);
        if (DataMigrationService.IsAwaitingHistory(config)) throw new InvalidOperationException(I18n.GetString("Migration_AwaitingHistory"));
        if (config.HistoryRepositoryBinding is { } oldBinding && oldBinding.FormatVersion != HistoryRepositoryDescriptor.CurrentFormatVersion)
            throw new HistoryRepositoryBindingException(HistoryRepositoryBindingStatus.CompatibilityBlocked,
                I18n.Format("History_DevelopmentFormatUnsupported", oldBinding.FormatVersion));
        if (config.HistoryRepositoryBinding is null)
        {
            var prepared = new LegacyTakeoverService(configDirectory, configId).Prepare(MigrationSources(config), config.DestinationPath);
            if (prepared.Input.Entries.Length > 0)
            {
                var migration = await new LegacyHistoryMigrationService().MigrateAsync(prepared.Input,
                    (version, _) => PersistBinding(config, version), cancellationToken).ConfigureAwait(false);
                if (!migration.IsReady || migration.Repository is null)
                {
                    new LegacyTakeoverService(configDirectory, configId).SaveReport(prepared.Report with
                    { OperationStatus = migration.Status.ToString(), Diagnostic = migration.Diagnostic });
                    throw new InvalidOperationException(migration.Diagnostic);
                }
                migration.Repository.CloudAdmissionExpected = config.Cloud.Enabled && config.Cloud.WritableEvidence.Length != 0;
                migration.Repository.StorageOwnership = ProjectArchiveStorage.Ownership;
                return migration.Repository;
            }
        }
        var binding = await new HistoryRepositoryBindingService(configDirectory).EnsureAsync(
            config,
            _ => PersistConfig(),
            cancellationToken).ConfigureAwait(false);
        if (!binding.IsReady || binding.Repository is null)
            throw new HistoryRepositoryBindingException(binding.Status, binding.Diagnostic);
        binding.Repository.CloudAdmissionExpected = config.Cloud.Enabled && config.Cloud.WritableEvidence.Length != 0;
        binding.Repository.StorageOwnership = ProjectArchiveStorage.Ownership;
        return binding.Repository;
    }

    private static void RequireVersionHistory(BackupConfig config)
    {
        if (config.StorageMode != BackupStorageMode.VersionHistory)
            throw new InvalidOperationException(I18n.GetString("FolderCopy_HistoryUnavailable"));
    }

    internal static LegacyMigrationSourceSnapshot[] MigrationSources(BackupConfig config)
        => config.SourceFolders.Select(folder =>
        {
            BackupStoragePathService.TryResolveBackupStoragePaths(config.DestinationPath, folder.DisplayName,
                folder.Path, out _, out var directory, out _);
            return new LegacyMigrationSourceSnapshot(Source(folder), folder.Path, folder.DisplayName, directory);
        }).ToArray();

    public static async Task<LegacyTakeoverReport> RecheckLegacyAsync(BackupConfig config, CancellationToken token = default)
    {
        var store = new LegacyTakeoverService(ConfigService.ConfigDirectory, new HistoryConfigId(config.Id));
        try
        {
            var runtime = await EnsureReadyAsync(config, token).ConfigureAwait(false);
            var sources = MigrationSources(config);
            return await Task.Run(() => store.ResumeAsync(runtime, sources, config.DestinationPath, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // A migration failure must not also hide the report and its retry/selection controls.
            var report = store.ReadReport();
            report = report with { Diagnostic = report.OperationStatus + ": " + ex.Message };
            try { store.SaveReport(report); } catch (Exception io) when (io is IOException or UnauthorizedAccessException) { }
            return report;
        }
    }
    private static SourceId Source(ManagedFolder folder)
        => Guid.TryParse(folder.Id, out var id) && id != Guid.Empty
            ? new SourceId(id)
            : throw new InvalidDataException("ManagedFolder has no stable SourceId.");



    private static Task PersistBinding(BackupConfig config, int version)
    {
        return PersistBindingAsync(config, version);
    }

    private static async Task PersistBindingAsync(BackupConfig config, int version)
    {
        var result = await ConfigService.UpdateAndSaveAsync((current, edit) =>
        {
            var liveConfig = current.BackupConfigs.FirstOrDefault(item =>
                string.Equals(item.Id, config.Id, StringComparison.OrdinalIgnoreCase));
            if (liveConfig is null)
            {
                throw new InvalidOperationException("History configuration was removed during initialization.");
            }

            edit.Set(() => liveConfig.HistoryRepositoryBinding, v => liveConfig.HistoryRepositoryBinding = v,
                new HistoryRepositoryBinding { FormatVersion = version });
        }).ConfigureAwait(false);
        if (!result.Success) throw result.Exception ?? new IOException(result.ErrorMessage);
    }

    private static async Task PersistConfig()
    {
        var result = await ConfigService.SaveAsync().ConfigureAwait(false);
        if (!result.Success) throw result.Exception ?? new IOException(result.ErrorMessage);
    }
}
