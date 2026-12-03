using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using System.Collections.Generic;
using FolderRewind.History.Retention;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    public static HistoryCleanupReport? ReadCleanupReport(string configId)
        => new HistoryCleanupReportStore(HistoryRepositoryPaths.ForConfigDirectory(ConfigService.ConfigDirectory, new(configId)).LocalStateRoot).Read();

    public static async Task<HistoryCleanupReport?> RunManualCleanupAsync(string configId, string expectedRevision,
        HistoryRetentionBenefitPolicy policy, IProgress<HistoryChainRewriteProgress>? progress, CancellationToken token)
    {
        using var limits = HistoryMaintenanceExecution.Enter();
        await using var manual = await HistoryMaintenanceService.EnterManualAsync(token).ConfigureAwait(false);
        progress?.Report(new("waiting", 0, 0));
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(configId, token).ConfigureAwait(false);
        var config = await UiDispatcherService.RunOnUiAsync(() => Task.FromResult(
            ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(c => c.Id == configId))).ConfigureAwait(false);
        if (config is null || config.ConfigRevision != expectedRevision)
            throw new InvalidOperationException(I18n.GetString("Retention_ConfigChanged"));
        ConfigMutationProtection.RequireWritable(config);
        progress?.Report(new("planning", 0, 0));
        try
        {
            return await RunCleanupInsideOperationAsync(config, policy, HistoryCleanupExecutionMode.ManualRewrite, progress, token, operation).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                var paths = HistoryRepositoryPaths.ForConfigDirectory(ConfigService.ConfigDirectory, new(configId));
                var native = Directory.Exists(Plugin.Runtime.Artifacts.NativeArtifactStore.ForConfig(config.DestinationPath, configId))
                    ? Plugins.V3.NativeArtifactHostService.Store(config) : null;
                if (HistoryChainRewriteJournalStore.HasPending(paths.LocalStateRoot)
                    || native is not null && (native.HasPendingCollections || native.PendingCollectionReceipts().Count > 0))
                    HistoryMaintenanceService.ReclamationPending(configId);
            }
            catch (Exception error)
            {
                LogService.LogWarning(EncryptionService.SanitizeForLog(error.Message, configId), nameof(NativeHistoryApplicationService));
                HistoryMaintenanceService.ReclamationPending(configId);
            }
        }
    }

    internal static Task<HistoryCleanupReport?> RunAutomaticCleanupAsync(BackupConfig config,
        IProgress<string> progress, CancellationToken token,
        IReadOnlyDictionary<string, HistoryCleanupGroupFault>? deferredFaults = null,
        IReadOnlyDictionary<SourceId, HistoryCleanupIssue>? pendingRecovery = null)
        => RunCleanupInsideOperationAsync(config, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly,
            new MaintenanceProgress(progress), token, deferredFaults: deferredFaults, pendingRecovery: pendingRecovery);

    private sealed class MaintenanceProgress(IProgress<string> target) : IProgress<HistoryChainRewriteProgress>
    { public void Report(HistoryChainRewriteProgress value) => target.Report(value.Stage); }

    private static async Task<HistoryCleanupReport?> RunCleanupInsideOperationAsync(BackupConfig config,
        HistoryRetentionBenefitPolicy policy, HistoryCleanupExecutionMode mode, IProgress<HistoryChainRewriteProgress>? progress, CancellationToken token,
        NativeHistoryConfigurationOperationGate.Lease? recoveryOperation = null,
        IReadOnlyDictionary<string, HistoryCleanupGroupFault>? deferredFaults = null,
        IReadOnlyDictionary<SourceId, HistoryCleanupIssue>? pendingRecovery = null)
    {
        bool automatic = mode == HistoryCleanupExecutionMode.AutomaticPruneOnly;
        try
        {
            if (recoveryOperation is not null)
            {
                var recovery = await CreateRestoreServiceAsync(config, token).ConfigureAwait(false);
                await recovery.RecoverInsideConfigurationAsync(recoveryOperation, token).ConfigureAwait(false);
            }
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
            var archive = new SevenZipHistoryArchiveBackend(config, freezeInput: true);
            var engine = RewriteEngine(archive, config, runtime);
            var catalog = (await runtime.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value;
            // A shared assessment scope is safe for prune-only work: its reads are
            // retained roots. Manual rewrites must release old dependency reads first.
            using var verification = !automatic ? null : HistoryChainRewriteVerification.Create((catalog?.Entries ?? [])
                .Where(e => e.Locator.Kind == History.LocalState.LocalReplicaLocatorKind.ControlledAbsolutePath)
                .Select(e => e.Locator.AbsolutePath).Append(config.DestinationPath), reuseRetentionWitnesses: true);
            async Task<IRepresentationEnvironment> Environment(CancellationToken ct) => await BuildEnvironmentAsync(runtime, ct).ConfigureAwait(false);
            var planner = new HistoryRetentionPlanner(runtime, engine, Environment, new FileSystemHistoryLocalPayloadStore(), verification);
            Func<IReadOnlySet<SourceId>, CancellationToken, Task<IReadOnlyList<NativeArtifactCollectionResult>>>? collectArtifacts = Directory.Exists(Plugin.Runtime.Artifacts.NativeArtifactStore.ForConfig(config.DestinationPath, config.Id))
                ? (excluded, ct) => NativeArtifactRetention.CollectAsync(runtime, planner, Plugins.V3.NativeArtifactHostService.Store(config, archive), config.Archive.KeepCount, ct, deferAcknowledgment: true, excludedSources: excluded)
                : null;
            var result = await new HistoryCleanupCoordinator(runtime, engine, archive, planner, GetRewriteBackupRoot(config), collectArtifacts)
                .ExecuteAsync(config.Archive.KeepCount, config.Archive.MaxSmartBackupsPerFull, policy, mode,
                    progress, token, deferredFaults, pendingRecovery).ConfigureAwait(false);
            if (result is not null)
            {
                LogService.LogInfo($"[Retention] {result.Status}; deleted {result.Sources.Sum(s => s.DeletedArchives)} archives; "
                    + $"net released {result.Sources.Sum(s => s.ReclaimedBytes - s.CreatedBytes)} bytes.", nameof(NativeHistoryApplicationService));
                foreach (var issue in result.Issues) LogService.LogWarning($"[Retention] {issue.Code}: {issue.Detail}", nameof(NativeHistoryApplicationService));
            }
            return result;
        }
        catch (Exception ex)
        {
            var report = new HistoryCleanupReport
            {
                KeepCount = config.Archive.KeepCount, Policy = policy, Trigger = automatic ? "Automatic" : "Manual",
                Status = ex is OperationCanceledException && token.IsCancellationRequested ? "Canceled" : "Incomplete",
                FinishedAtUtc = DateTimeOffset.UtcNow
            };
            report.Issues.Add(new("GlobalStateUnavailable", EncryptionService.SanitizeForLog(ex.Message, config.Id)));
            try { new HistoryCleanupReportStore(HistoryRepositoryPaths.ForConfigDirectory(ConfigService.ConfigDirectory, new(config.Id)).LocalStateRoot).Save(report); }
            catch (Exception write) when (write is IOException or UnauthorizedAccessException)
            { report.Issues.Add(new("ReportWriteFailed", write.Message)); }
            return report;
        }
    }
}
