using FolderRewind.History.Representation;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins.V3;

namespace FolderRewind.Services;

public static partial class BackupService
{
    internal sealed class BackupTransactionExecutionResult
    {
        public OperationOutcome Outcome { get; set; } = OperationOutcome.Failed;
        public bool CreatedNewArchive { get; init; }
        public string? CopyRunId { get; init; }
        public bool CopyVerification { get; init; }
        public BackupOperationResult ToOperationResult() => new(Outcome, CreatedNewArchive, HistoryRecoveryRequired)
        {
            CopyChanged = SourceOutcomes.Any(s => s.CopyResult?.Changed == true),
            UpdatedCopyFiles = SourceOutcomes.Sum(s => (s.CopyResult?.Added ?? 0) + (s.CopyResult?.Updated ?? 0))
        };
        public IReadOnlyList<BackupSourceExecutionOutcome> SourceOutcomes { get; init; } = Array.Empty<BackupSourceExecutionOutcome>();
        public HistoryCommitBatch? CommittedBatch { get; init; }
        public IReadOnlyDictionary<SourceId, string> FileReferences { get; init; } = new Dictionary<SourceId, string>();
        public SafetySnapshot? SafetySnapshot => CommittedBatch?.NewSafetySnapshot;
        public bool HistoryRecoveryRequired { get; init; }
        public string? RecoveryMessage { get; init; }
        public string? Diagnostic { get; init; }
        public bool CancellationCleanupFailed { get; init; }
        public IReadOnlyList<PluginDiagnostic> CompletionDiagnostics { get; set; } = [];

        public PluginBackupRequestResult ToPluginResult() => new(
            HistoryRecoveryRequired && Outcome != OperationOutcome.RecoveryRequired
                ? OperationOutcome.CommittedRecoveryRequired : Outcome,
            CreatedNewArchive);

        public static BackupTransactionExecutionResult Blocked(string message) => new()
        {
            Outcome = OperationOutcome.Blocked,
            CreatedNewArchive = false,
            SourceOutcomes = Array.Empty<BackupSourceExecutionOutcome>(), Diagnostic = message
        };

        public static BackupTransactionExecutionResult Canceled(IReadOnlyList<BackupSourceExecutionOutcome> outcomes,
            bool cleanupFailed = false) => new()
        {
            Outcome = OperationOutcome.Canceled,
            CreatedNewArchive = false,
            SourceOutcomes = outcomes,
            CancellationCleanupFailed = cleanupFailed
        };

        public static BackupTransactionExecutionResult Failed(IReadOnlyList<BackupSourceExecutionOutcome> outcomes, string message) => new()
        {
            Outcome = OperationOutcome.Failed,
            CreatedNewArchive = false,
            SourceOutcomes = outcomes, Diagnostic = message
        };
    }

    private sealed record BackupTerminalLifecycle(
        string EventName,
        IReadOnlyDictionary<string, string?> Fields);

    private sealed class BackupTerminalLifecycleScope(BackupTerminalLifecycle initial) : IDisposable
    {
        private BackupTerminalLifecycle _terminal = initial;
        private int _disposed;

        public void Set(BackupTerminalLifecycle terminal)
            => _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                BroadcastBackupLifecycle(_terminal.EventName, _terminal.Fields);
            }
            catch (Exception ex)
            {
                Log($"Backup terminal lifecycle broadcast failed: {ex.Message}", LogLevel.Warning);
            }
        }
    }

    /// <summary>
    /// 统一编排配置级备份事务生命周期：
    /// 1. 获取配置互斥操作门（Operation Gate）与历史就绪校验；
    /// 2. 为配置下的全部 Source 统一解析并冻结 V3 有效策略与边界（Effective Source Boundary）；
    /// 3. 执行 History boundary preflight 检查，发现未参与本次捕获但边界发生漂移的 Source 时于 Capture 前提前阻断；
    /// 4. 仅为请求的 Source 启动捕获（Capture），在此阶段获取 consistency lease 并生成/校验归档产物；
    /// 5. 组装权威 HistoryConfigSnapshot 并执行 Native History 原子提交；
    /// 6. 以 History Commit 为 durable boundary，仅对边界前的失败执行回滚清理；
    /// 7. 在 durable boundary 后执行终态处理、云同步排队与保留期清理，辅助失败只降级为 warning；
    /// 8. 保持 Failed/Blocked/Canceled 聚合结果不被 post-commit warning 覆盖；其余结果可降级为 SuccessWithWarnings。
    /// </summary>
    private static async Task<BackupTransactionExecutionResult> ExecuteBackupTransactionCoreAsync(
        BackupConfig config,
        IReadOnlyList<ManagedFolder> requestedFolders,
        BackupInvocationOptions invocationOptions,
        HistoryCommitIntent intent = HistoryCommitIntent.AdvanceBranch,
        HistorySafetySnapshotIntent? safetySnapshotIntent = null,
        CancellationToken cancellationToken = default,
        NativeHistoryConfigurationOperationGate.Lease? existingOperation = null,
        NativeHistoryApplicationService.WorkingStatePreservationCapture? preservation = null,
        NativeHistoryApplicationService.WorldHandoffCapture? strictHandoff = null,
        UserBackupRun? userRun = null)
    {
        using var timing = BackupTimingService.Begin(config?.Id ?? "");
        using var diagnostics = HistoryOperationDiagnostics.Begin(intent == HistoryCommitIntent.IndependentRecoveryPoint || invocationOptions.Protect ? "safety-snapshot" : "backup");
        if (NativeHostMutationContext.IsNestedMutationBlocked)
        {
            return BackupTransactionExecutionResult.Blocked("Nested mutation is blocked.");
        }

        if (config is null || requestedFolders is null || requestedFolders.Count == 0)
        {
            return BackupTransactionExecutionResult.Blocked("Invalid backup configuration or empty requested folders.");
        }

        invocationOptions ??= BackupInvocationOptions.Default;

        if (await Task.Run(() => MigrationSetupStateStore.IsBackupPending(ConfigService.ConfigDirectory, config.Id,
            config.CloudAdoptionPermissionId), cancellationToken).ConfigureAwait(false))
            return BackupTransactionExecutionResult.Blocked(I18n.GetString("Migration_BackupPaused"));
        if (existingOperation is null) _ = await NativeHistoryCoreGateway.EnsureReadyAsync(config, cancellationToken).ConfigureAwait(false);
        else existingOperation.Require(new(config.Id));
        await using var ownedOperation = existingOperation is null ? await NativeHistoryConfigurationOperationGate
            .EnterAsync(config.Id, cancellationToken).ConfigureAwait(false) : null;
        var operationLease = existingOperation ?? ownedOperation!;
        if (HistoryHandoffNewLocationState.HasPending(config.Id))
            return BackupTransactionExecutionResult.Blocked(I18n.GetString("HistoryHandoff_NewBindingPending"));
        if (MigrationSetupStateStore.IsBackupPending(ConfigService.ConfigDirectory, config.Id, config.CloudAdoptionPermissionId))
            return BackupTransactionExecutionResult.Blocked(I18n.GetString("Migration_BackupPaused"));
        var operationRuntime = NativeHistoryCoreGateway.GetRequiredRuntime(config.Id);
        operationLease.Require(operationRuntime.ConfigId);
        using var preservedDirectory = preservation is null ? null
            : new WindowsPhysicalDirectoryLease(preservation.Intent.Plan.Directory.LogicalPath);
        if (preservation is not null && (NativeHistoryConfigLease.Signature(config) != preservation.ConfigSignature
            || !preservation.Intent.Plan.Directory.Matches(WorkspaceSourceDirectory.FromIdentity(
                preservation.Intent.Plan.Directory.LogicalPath, preservedDirectory!.PhysicalPath, preservedDirectory.Identity))))
            throw new HistoryCommitConflictException("Configuration or physical Source changed after preservation was reviewed.");
        await ProjectBackupRelocationService.RecoverAsync(config, operationRuntime, cancellationToken, insideOperation: true).ConfigureAwait(false);
        using var journalReads = operationRuntime.Repository.Journals.BeginReadScope();
        using var captureOwnership = Plugin.Runtime.Artifacts.NativeArtifactStore.TrackConfigurationCapture(config.Id);
        if (invocationOptions.ConfigurationHandoff is { } handoff)
        {
            var valid = false;
            await RunOnUIAsync(() =>
            {
                var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(c => c.Id == config.Id);
                valid = current is not null && handoff.Matches(current, current.Id, current.ConfigRevision, current.SourceFolders.Select(f => f.Id))
                    && handoff.Matches(current, config.Id, config.ConfigRevision, config.SourceFolders.Select(f => f.Id))
                    && handoff.Matches(current, config.Id, config.ConfigRevision, requestedFolders.Select(f => f.Id))
                    && NativeHistoryConfigLease.Signature(current) == NativeHistoryConfigLease.Signature(config);
                if (valid)
                {
                    // Use the validated registration for runtime facts such as LastBackupTime.
                    config = current!; requestedFolders = current!.SourceFolders.ToArray();
                }
            }).ConfigureAwait(false);
            if (!valid) throw new InvalidOperationException(I18n.GetString("SemanticBackup_CheckpointStale"));
        }
        if (invocationOptions.RequestSemanticCheckpoint
            && (invocationOptions.Source != BackupInvocationSource.Manual
                || !NativeHistoryArtifactTransformPolicy.IsIncremental(config.ArtifactTransformPolicy)
                || NativeHistoryArtifactTransformPolicy.MustBlock(config.ArtifactTransformPolicy)
                || !ExperimentalArtifactPolicyService.SupportsConfiguration(config)))
            return BackupTransactionExecutionResult.Blocked(I18n.GetString("SemanticBackup_CheckpointUnavailable"));
        timing.MarkPhase("preflight");
        var recovery = await NativeHistoryApplicationService.CreateRestoreServiceAsync(config, cancellationToken).ConfigureAwait(false);
        await recovery.RecoverInsideConfigurationAsync(operationLease, cancellationToken).ConfigureAwait(false);
        await CloudSyncService.PrepareCloudAdmissionAsync(config, operationRuntime, cancellationToken).ConfigureAwait(false);

        var startedAtUtc = DateTimeOffset.UtcNow;
        int configIndex = GetConfigIndex(config);

        var (plan, blocked) = await ResolveSourcePlanAsync(config, requestedFolders, configIndex, cancellationToken).ConfigureAwait(false);
        if (blocked is not null) return blocked;
        var historySnapshot = plan!.Snapshot;
        var resolutions = plan.Captures;
        // Validate the entire admitted batch before opening the first input or publishing command_started.
        // AcquireAsync checks the same binding again at the actual live-read boundary.
        if (PluginV3BackupRunOwner.Current is { } coordinator && coordinator.ConfigId == config.Id
            && NativeRestoreSafetyCaptureContext.Current is null && preservation?.Intent.RevalidateStoppedSource is null && strictHandoff is null)
            foreach (var resolution in resolutions.Values) coordinator.RequireBinding(resolution);

        // 3. History Boundary Preflight
        // 在创建归档或获取快照之前检查工作区健康及请求来源的基线；未参与来源不阻断独立备份。
        var plannedSourceIds = requestedFolders
            .Where(f => Guid.TryParse(f.Id, out var id) && id != Guid.Empty)
            .Select(f => new SourceId(Guid.Parse(f.Id)))
            .ToArray();

        await operationRuntime.Commit.ValidateCapturePreflightAsync(
            historySnapshot,
            plannedSourceIds,
            preservation?.Intent,
            cancellationToken).ConfigureAwait(false);

        // 4. 发送事务级 command_started 与 command_progress（一笔备份请求只广播一次）
        BroadcastBackupLifecycle("command_started");
        using var terminalLifecycle = new BackupTerminalLifecycleScope(
            CreateFailedTerminal("transaction_interrupted", "Backup transaction was interrupted."));
        BroadcastBackupLifecycle("command_progress", new Dictionary<string, string?> { ["progress"] = "0" });

        // command_started 之后的唯一 terminal lifecycle 由作用域 owner 在方法退出时发送。
        // 默认值仅用于防御未预期异常；所有正常返回路径都会先设置更具体的终态。
        // 5. Capture / pre-durable phase。只有这一阶段的失败允许补偿删除本次 Capture 产物。
        var sourceOutcomes = new List<BackupSourceExecutionOutcome>(requestedFolders.Count);
        timing.MarkPhase("capture-coordination-scan-archive");
        HistoryCommitBatch committedBatch;
        var callerCancellation = cancellationToken;
        using var captureCancellation = userRun is null
            ? null : CancellationTokenSource.CreateLinkedTokenSource(callerCancellation, userRun.Cancellation.Token);
        try
        {
            if (userRun is not null)
            {
                cancellationToken = captureCancellation!.Token;
                userRun.Cancellation.BeginCapture();
                await userRun.UpdateStageAsync().ConfigureAwait(false);
            }

            foreach (var folder in requestedFolders)
            {
                using var sourceDiagnostics = NotificationOperationScope.EnterChild(c => c with { SourceId = folder.Id });
                diagnostics.Observe("stage", "capture");
                cancellationToken.ThrowIfCancellationRequested();
                var resolution = resolutions[folder.Id];
                var outcome = await CaptureBackupSourceAsync(
                    config,
                    folder,
                    resolution,
                    invocationOptions.Comment,
                    invocationOptions,
                    operationRuntime,
                    operationLease,
                    cancellationToken,
                    preservation?.Intent, strictHandoff?.Commit.RequireStopped).ConfigureAwait(false);
                // Take ownership before invoking provider callbacks that can fail or cancel.
                sourceOutcomes.Add(outcome);
                if (PluginV3BackupRunOwner.Current is { } run)
                {
                    await run.ReportSourceReadCompletedAsync(Guid.Parse(folder.Id), cancellationToken).ConfigureAwait(false);
                    var warnings = run.DiagnosticsForSource(Guid.Parse(folder.Id)).Where(d => d.Severity == DiagnosticSeverity.Warning).ToArray();
                    if (warnings.Length > 0)
                    {
                        outcome.WarningDiagnostics = OperationDiagnosticFormatter.Snapshot(outcome.WarningDiagnostics.Concat(warnings));
                        if (outcome.OperationOutcome == OperationOutcome.Success) outcome.OperationOutcome = OperationOutcome.SuccessWithWarnings;
                    }
                }
                if (NativeRestoreSafetyCaptureContext.Current is not null && outcome.OperationOutcome == OperationOutcome.Blocked)
                {
                    terminalLifecycle.Set(CreateFailedTerminal("restore_coordination_changed", outcome.ErrorMessage));
                    await CleanupUncommittedOutcomesAsync(sourceOutcomes).ConfigureAwait(false);
                    await FinalizeFailedBackupAsync(config, requestedFolders, sourceOutcomes, outcome.ErrorMessage).ConfigureAwait(false);
                    return new BackupTransactionExecutionResult
                    {
                        Outcome = OperationOutcome.Blocked, SourceOutcomes = sourceOutcomes, Diagnostic = outcome.ErrorMessage
                    };
                }
            }

            // 如果有被取消的 Source，执行回滚清理
            if (sourceOutcomes.Any(item => item.OperationOutcome == OperationOutcome.Canceled))
            {
                terminalLifecycle.Set(CreateCanceledTerminal());
                return await CompleteCanceledBackupAsync(config, requestedFolders, sourceOutcomes).ConfigureAwait(false);
            }

            // 提交到 Native History
            var results = sourceOutcomes.Select((outcome, index) =>
                EnsureCaptureResult(requestedFolders[index], resolutions[requestedFolders[index].Id].EffectiveBoundary, outcome)).ToArray();
            if (strictHandoff is not null && (sourceOutcomes.Count != 1 || sourceOutcomes[0].OperationOutcome != OperationOutcome.Success
                || results[0].Outcome != SourceCaptureOutcome.Captured || results[0].CaptureScope != CaptureScope.FullSource))
                throw new HistoryCommitConflictException("The stopped Source did not produce a complete, verified capture.");

            try
            {
                var signature = strictHandoff?.ConfigSignature ?? preservation?.ConfigSignature;
                await using var configGuard = signature is null ? null : await NativeHistoryConfigLease.EnterInsideOperationAsync(
                    config, signature, operationLease, cancellationToken).ConfigureAwait(false);
                if (userRun is not null)
                {
                    if (!userRun.Cancellation.TryBeginCommit())
                        throw new OperationCanceledException(cancellationToken);
                    cancellationToken = callerCancellation;
                    await userRun.UpdateStageAsync().ConfigureAwait(false);
                }
                timing.MarkPhase("history-commit");
                committedBatch = await NativeHistoryCoreGateway.CommitBackupInsideOperationAsync(
                    operationRuntime,
                    operationLease,
                    historySnapshot,
                    results,
                    MapInvocationKind(invocationOptions.Source),
                    startedAtUtc,
                    invocationOptions.Comment,
                    cancellationToken,
                    intent,
                    safetySnapshotIntent, invocationOptions.Protect, preservation?.Intent, strictHandoff?.Commit).ConfigureAwait(false);
            }
            catch (HistoryCommitOutcomeUnknownException ex)
            {
                return await ReportUnknownCommitAsync(ex, requestedFolders, sourceOutcomes, terminalLifecycle).ConfigureAwait(false);
            }
            catch (HistoryCommitRecoveryRequiredException ex)
            {
                return await ReportCommittedRecoveryAsync(ex, config, requestedFolders, sourceOutcomes, terminalLifecycle).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || userRun?.Cancellation.Stage == BackupRunStage.Canceling)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Pre-durable 失败：History Commit 未形成持久 Pack，清理本次事务产生的未提交归档产物
                terminalLifecycle.Set(CreateFailedTerminal("transaction_failed", ex.Message));
                await CleanupUncommittedOutcomesAsync(sourceOutcomes).ConfigureAwait(false);
                diagnostics.Observe("failure-stage", "history-commit");
                LogService.LogError("event=backup.commit-failed", "Backup", ex);
                await FinalizeFailedBackupAsync(config, requestedFolders, sourceOutcomes, ex.Message).ConfigureAwait(false);
                return BackupTransactionExecutionResult.Failed(sourceOutcomes, ex.Message);
            }
        }
        catch (BackupCoordinationAdmissionRequiredException)
        {
            await CleanupUncommittedOutcomesAsync(sourceOutcomes).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || userRun?.Cancellation.Stage == BackupRunStage.Canceling)
        {
            terminalLifecycle.Set(CreateCanceledTerminal());
            return await CompleteCanceledBackupAsync(config, requestedFolders, sourceOutcomes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            terminalLifecycle.Set(CreateFailedTerminal("transaction_failed", ex.Message));
            await CleanupUncommittedOutcomesAsync(sourceOutcomes).ConfigureAwait(false);
            diagnostics.Observe("failure-stage", "capture-or-preflight");
            LogService.LogError("event=backup.transaction-failed", "Backup", ex);
            await FinalizeFailedBackupAsync(config, requestedFolders, sourceOutcomes, ex.Message).ConfigureAwait(false);
            return BackupTransactionExecutionResult.Failed(sourceOutcomes, ex.Message);
        }

        timing.MarkPhase("post-commit");
        return await CompleteCommittedBackupAsync(config, requestedFolders, invocationOptions, operationRuntime, committedBatch,
            sourceOutcomes, safetySnapshotIntent, terminalLifecycle, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<BackupTransactionExecutionResult> ReportUnknownCommitAsync(
        HistoryCommitOutcomeUnknownException ex, IReadOnlyList<ManagedFolder> requestedFolders,
        IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes, BackupTerminalLifecycleScope terminalLifecycle)
    {
        var message = I18n.Format("BackupService_CommitUnknown", ex.IntendedPackId.ToString());
        terminalLifecycle.Set(new BackupTerminalLifecycle("command_failed", new Dictionary<string, string?>
        {
            ["result"] = "recovery_required", ["reason"] = "history_commit_unknown",
            ["history_recovery_required"] = "true", ["pack_id"] = ex.IntendedPackId.ToString()
        }));
        Log(message + ": " + ex.Message, LogLevel.Warning);
        try
        {
            await RunOnUIAsync(() =>
            {
                foreach (var folder in requestedFolders) { folder.ExecutionStatus = SemanticStatus.Error; folder.StatusText = message; }
                foreach (var task in sourceOutcomes.Select(item => item.Task).OfType<BackupTask>())
                {
                    task.Status = message; task.ErrorMessage = message;
                    task.IsCompleted = true; task.IsIndeterminate = false; task.IsSuccess = false;
                }
            });
        }
        catch (Exception notification) { Log("Recovery notification failed: " + notification.Message, LogLevel.Warning); }
        return new BackupTransactionExecutionResult
        {
            Outcome = OperationOutcome.RecoveryRequired, SourceOutcomes = sourceOutcomes,
            CreatedNewArchive = sourceOutcomes.Any(item => item.CreatedNewArchive),
            HistoryRecoveryRequired = true, RecoveryMessage = message
        };
    }

    private static async Task<BackupTransactionExecutionResult> ReportCommittedRecoveryAsync(
        HistoryCommitRecoveryRequiredException ex, BackupConfig config, IReadOnlyList<ManagedFolder> requestedFolders,
        IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes, BackupTerminalLifecycleScope terminalLifecycle)
    {
        // Pack 已落盘成为 durable 历史事实。Recovery warning 叠加在 Source 原结果之上。
        Log($"[NativeHistory] Commit pack '{ex.CommittedPackId}' is durable, but local state recovery is required: {ex.Message}", LogLevel.Warning);
        var recoveryOutcome = PluginBackupRequestResult.Aggregate(sourceOutcomes.Select(item => item.ToPluginResult()));
        terminalLifecycle.Set(CreateRecoveryRequiredTerminal(recoveryOutcome, sourceOutcomes, ex));
        try
        {
            _ = await FinalizeCommittedBackupAsync(
                config,
                requestedFolders,
                sourceOutcomes,
                ex).ConfigureAwait(false);
        }
        catch (Exception finalizationException)
        {
            Log($"[NativeHistory] Recovery-required post-commit finalization failed: {finalizationException.Message}", LogLevel.Warning);
        }

        return new BackupTransactionExecutionResult
        {
            Outcome = recoveryOutcome is OperationOutcome.Failed or OperationOutcome.Blocked or OperationOutcome.Canceled
                ? recoveryOutcome
                : OperationOutcome.SuccessWithWarnings,
            CreatedNewArchive = sourceOutcomes.Any(item => item.CreatedNewArchive),
            SourceOutcomes = sourceOutcomes,
            HistoryRecoveryRequired = true,
            RecoveryMessage = ex.Message
        };
    }

    private sealed record BackupSourcePlan(HistoryConfigSnapshot Snapshot,
        IReadOnlyDictionary<string, PluginV3BackupSourceResolution> Captures);

    private static async Task<(BackupSourcePlan? Plan, BackupTransactionExecutionResult? Blocked)> ResolveSourcePlanAsync(
        BackupConfig config, IReadOnlyList<ManagedFolder> requestedFolders, int configIndex, CancellationToken cancellationToken)
    {
        using var phase = HistoryOperationDiagnostics.Current?.Measure("backup-source-resolution");
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = new PluginV3BackupPolicySnapshot(config);
        var requested = requestedFolders.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var captures = new Dictionary<string, PluginV3BackupSourceResolution>(StringComparer.Ordinal);
        var boundaries = new List<HistoryConfigSourceSnapshot>(config.SourceFolders.Count);
        // Boundary checks cover every source and outrank capture-only rejections.
        foreach (var folder in config.SourceFolders)
        {
            HistoryOperationDiagnostics.Current?.Count("backup-configured-sources");
            var boundary = await snapshot.ResolveBoundaryAsync(folder, cancellationToken).ConfigureAwait(false);
            var frozen = boundary.FolderSnapshot;
            boundaries.Add(new HistoryConfigSourceSnapshot(new SourceId(frozen.FolderId),
                new SourceDescriptorSnapshot(frozen.DisplayName, frozen.Path), boundary.Boundary));
            var selected = requested.Contains(folder.Id);
            if (!selected && !boundary.IsBlocked && !snapshot.RequiresProjectCheck) continue;

            var resolution = PluginV3BackupSourceResolver.ResolveCapture(snapshot, boundary, cancellationToken);
            if (resolution.IsBoundaryBlocked)
                return (null, await BlockBackupPolicyAsync(configIndex, config, folder, resolution, boundary: true).ConfigureAwait(false));
            if (selected) captures.Add(folder.Id, resolution);
        }
        foreach (var folder in requestedFolders)
        {
            var resolution = captures[folder.Id];
            if (resolution.IsCaptureBlocked)
                return (null, await BlockBackupPolicyAsync(configIndex, config, folder, resolution, boundary: false).ConfigureAwait(false));
        }
        HistoryOperationDiagnostics.Current?.Count("backup-capture-contexts", captures.Count);
        return (new BackupSourcePlan(new HistoryConfigSnapshot(new HistoryConfigId(config.Id), boundaries), captures), null);
    }

    private static async Task<BackupTransactionExecutionResult> CompleteCommittedBackupAsync(
        BackupConfig config, IReadOnlyList<ManagedFolder> requestedFolders, BackupInvocationOptions invocationOptions,
        HistoryRuntime operationRuntime, HistoryCommitBatch committedBatch, IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes,
        HistorySafetySnapshotIntent? safetySnapshotIntent, BackupTerminalLifecycleScope terminalLifecycle,
        CancellationToken cancellationToken)
    {
        // 6. Durable boundary。到达这里后 History 已经确定事实；所有辅助失败只能降级为 warning。
        var committedOutcome = PluginBackupRequestResult.Aggregate(sourceOutcomes.Select(item => item.ToPluginResult()));
        var fileReferences = new Dictionary<SourceId, string>();
        if (!invocationOptions.Protect)
            terminalLifecycle.Set(CreateCommittedTerminal(committedOutcome, sourceOutcomes, fileReferences, hasPostCommitWarnings: false));
        bool hasPostCommitWarnings = false;
        if (committedBatch.Run.Outcome is BackupRunOutcome.Completed or BackupRunOutcome.Partial
            && committedBatch.Run.SourceResults.Any(r => r.Outcome == BackupRunSourceOutcome.Captured))
        {
            try { await HistoryMaintenanceService.RequestAsync(config.Id, committedBatch.Pack.PackId.ToString(),
                committedBatch.Run.SourceResults.Where(r => r.Outcome == BackupRunSourceOutcome.Captured).Select(r => r.SourceId.ToString()).ToHashSet()).ConfigureAwait(false); }
            catch (Exception ex)
            {
                hasPostCommitWarnings = true;
                await AddPostCommitWarningAsync(config, requestedFolders, sourceOutcomes,
                    "backup.post_commit_retention_failed", ex.Message).ConfigureAwait(false);
            }
        }
        // Internal safety checkpoints are intentionally absent from the public backup timeline.
        foreach (var result in committedBatch.Run.SourceResults.Where(item => item.VersionId is not null && safetySnapshotIntent is null))
        {
            try
            {
                var references = (await new HistoryPresentationQueryService(operationRuntime)
                    .QueryFileReferencesAsync(result.SourceId).ConfigureAwait(false)).References;
                if (!references.TryGetValue(result.VersionId!.Value, out var reference))
                    throw new InvalidOperationException(I18n.GetString("KnotLink_Error_VersionNotFound"));
                fileReferences[result.SourceId] = reference;
            }
            catch (Exception ex)
            {
                // A protocol label failure cannot roll back the committed backup or leak its payload name.
                hasPostCommitWarnings = true;
                await AddPostCommitWarningAsync(config, requestedFolders, sourceOutcomes,
                    "backup.post_commit_reference_failed", ex.Message).ConfigureAwait(false);
            }
        }
        try
        {
            hasPostCommitWarnings |= await FinalizeCommittedBackupAsync(
                config,
                requestedFolders,
                sourceOutcomes,
                fileReferences: fileReferences).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            hasPostCommitWarnings = true;
            await AddPostCommitWarningAsync(config, requestedFolders, sourceOutcomes, "backup.post_commit_finalization_failed", ex.Message).ConfigureAwait(false);
        }

        try
        {
            CloudSyncService.QueueNativeHistorySync(
                config,
                committedBatch);
            if (operationRuntime.CloudJobs.Diagnostic is not null)
            {
                hasPostCommitWarnings = true;
                await AddPostCommitWarningAsync(config, requestedFolders, sourceOutcomes, "backup.post_commit_cloud_failed",
                    operationRuntime.CloudJobs.Diagnostic.ToString() ?? string.Empty).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            hasPostCommitWarnings = true;
            await AddPostCommitWarningAsync(config, requestedFolders, sourceOutcomes, "backup.post_commit_cloud_failed", ex.Message).ConfigureAwait(false);
        }

        var durableOutcome = ResolveDurableOutcome(committedOutcome, hasPostCommitWarnings);
        if (invocationOptions.Protect)
        {
            try
            {
                var sourceResult = committedBatch.Run.SourceResults.Single();
                var version = sourceResult.VersionId
                    ?? throw new InvalidOperationException("Protected backup has no version.");
                var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, cancellationToken).ConfigureAwait(false);
                var restore = await NativeHistoryApplicationService.CreateRestoreServiceAsync(config, cancellationToken).ConfigureAwait(false);
                var assessment = await restore.AssessVersionAsync(version, MaterializationFidelity.Exact,
                    FolderRewind.History.Representation.AssessmentDepth.Deep, cancellationToken).ConfigureAwait(false);
                var entry = (await new HistoryPresentationQueryService(runtime).QueryAsync(
                    sourceResult.SourceId, includeSuppressed: true, cancellationToken).ConfigureAwait(false))
                    .Timeline.FirstOrDefault(e => e.VersionId == version);
                if (assessment.Readiness != HistoryReadiness.Ready || assessment.Selected is null
                    || entry is null || !entry.IsPinned || !fileReferences.TryGetValue(sourceResult.SourceId, out var file))
                    throw new InvalidOperationException("Protected backup is committed but readiness/protection cannot be confirmed.");
                terminalLifecycle.Set(new BackupTerminalLifecycle("command_completed", new Dictionary<string, string?>
                {
                    ["file"] = file, ["important"] = "true",
                    ["result"] = sourceOutcomes.Any(o => o.CreatedNewArchive) ? "created" : "reused"
                }));
            }
            catch (Exception ex)
            {
                terminalLifecycle.Set(CreateFailedTerminal("protection_unconfirmed", ex.Message));
                return new BackupTransactionExecutionResult { Outcome = OperationOutcome.SuccessWithWarnings,
                    SourceOutcomes = sourceOutcomes, CommittedBatch = committedBatch,
                    FileReferences = fileReferences,
                    HistoryRecoveryRequired = true, RecoveryMessage = ex.Message };
            }
        }
        else terminalLifecycle.Set(CreateCommittedTerminal(durableOutcome, sourceOutcomes, fileReferences, hasPostCommitWarnings));
        return new BackupTransactionExecutionResult
        {
            Outcome = durableOutcome,
            CreatedNewArchive = sourceOutcomes.Any(item => item.CreatedNewArchive),
            SourceOutcomes = sourceOutcomes,
            CommittedBatch = committedBatch,
            FileReferences = fileReferences
        };
    }

    private static string DescribeBlockedPolicy(IReadOnlyList<PluginDiagnostic> diagnostics, string fallback)
    {
        var diagnostic = diagnostics.LastOrDefault();
        if (diagnostic is null) return fallback;
        if (diagnostic.Code == NativeHistoryArtifactTransformPolicy.BlockedDiagnosticCode)
            return I18n.GetString("BackupService_ArtifactTransformNativeHistoryNotSupported");
        return diagnostic.Code.StartsWith("plugin.", StringComparison.Ordinal)
            ? OperationDiagnosticFormatter.Describe(diagnostic) : ExperimentalArtifactPolicyService.Describe(diagnostic);
    }

    private static async Task<BackupTransactionExecutionResult> BlockBackupPolicyAsync(
        int configIndex, BackupConfig config, ManagedFolder folder, PluginV3BackupSourceResolution resolution, bool boundary)
    {
        var reason = boundary ? "boundary_resolution_blocked" : "plugin_policy_blocked";
        var message = DescribeBlockedPolicy(resolution.Diagnostics, boundary
            ? $"The v3 plugin policy could not resolve effective boundary for folder '{folder.DisplayName}'."
            : $"The v3 plugin policy blocked backup capture for '{folder.DisplayName}'.");
        Log($"[PluginV3] {message}", LogLevel.Error);
        await ShowSourceFailureAsync(folder, null, "BackupService_Folder_BackupFailed", message);
        var fields = new Dictionary<string, string?> { ["reason"] = reason, ["error"] = message };
        if (boundary) fields["folder"] = folder.DisplayName;
        BroadcastBackupLifecycle("command_failed", fields);
        BroadcastBackupEvent(configIndex, config, folder, "backup_failed", new Dictionary<string, string?>
        {
            ["error"] = reason, ["message"] = message
        });
        return new BackupTransactionExecutionResult
        {
            Outcome = OperationOutcome.Blocked,
            SourceOutcomes = [CreateSourceOutcome(folder, BackupSourceExecutionStatus.Failed, errorMessage: message,
                operationOutcome: OperationOutcome.Blocked, errorDiagnostics: resolution.Diagnostics)]
        };
    }

    private static BackupTerminalLifecycle CreateCanceledTerminal()
        => new(
            "command_failed",
            new Dictionary<string, string?> { ["reason"] = "canceled" });

    private static BackupTerminalLifecycle CreateFailedTerminal(string reason, string error)
        => new(
            "command_failed",
            new Dictionary<string, string?>
            {
                ["reason"] = reason,
                ["error"] = error
            });

    private static BackupTerminalLifecycle CreateCommittedTerminal(
        OperationOutcome outcome,
        IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes,
        IReadOnlyDictionary<SourceId, string> fileReferences,
        bool hasPostCommitWarnings)
    {
        if (outcome is OperationOutcome.Failed or OperationOutcome.Blocked or OperationOutcome.Canceled)
        {
            var firstFailed = sourceOutcomes.FirstOrDefault(item => item.Status == BackupSourceExecutionStatus.Failed);
            var firstUnavailable = sourceOutcomes.FirstOrDefault(item => item.Status == BackupSourceExecutionStatus.Unavailable);
            return firstFailed is not null
                ? CreateFailedTerminal("source_failed", firstFailed.ErrorMessage)
                : CreateFailedTerminal("source_unavailable", firstUnavailable?.ErrorMessage ?? "Backup source is unavailable.");
        }

        var fields = new BackupOperationResult(outcome, sourceOutcomes.Any(item => item.CreatedNewArchive)).ToProtocolFields();
        if (hasPostCommitWarnings)
        {
            fields["result"] = "warning";
            fields["reason"] = "post_commit_warning";
        }
        else if (outcome == OperationOutcome.SuccessWithWarnings) fields["reason"] = "source_warning";
        var codes = sourceOutcomes.SelectMany(item => item.WarningCodes).Distinct(StringComparer.Ordinal).ToArray();
        if (codes.Length > 0) fields["warning_codes"] = string.Join(",", codes);
        if (sourceOutcomes.LastOrDefault(item => item.CreatedNewArchive)?.FolderId is { } folderId
            && fileReferences.TryGetValue(new SourceId(folderId), out var file)) fields["file"] = file;
        return new BackupTerminalLifecycle("command_completed", fields);
    }

    private static BackupTerminalLifecycle CreateRecoveryRequiredTerminal(
        OperationOutcome outcome,
        IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes,
        HistoryCommitRecoveryRequiredException ex)
    {
        if (outcome is OperationOutcome.Failed or OperationOutcome.Blocked or OperationOutcome.Canceled)
        {
            var firstFailed = sourceOutcomes.FirstOrDefault(item => item.Status == BackupSourceExecutionStatus.Failed);
            var firstUnavailable = sourceOutcomes.FirstOrDefault(item => item.Status == BackupSourceExecutionStatus.Unavailable);
            return new BackupTerminalLifecycle(
                "command_failed",
                new Dictionary<string, string?>
                {
                    ["reason"] = firstFailed is not null ? "source_failed" : "source_unavailable",
                    ["error"] = firstFailed?.ErrorMessage
                        ?? firstUnavailable?.ErrorMessage
                        ?? "Backup failed",
                    ["history_recovery_required"] = "true",
                    ["pack_id"] = ex.CommittedPackId.ToString()
                });
        }

        return new BackupTerminalLifecycle(
            "command_completed",
            new Dictionary<string, string?>
            {
                ["result"] = "warning",
                ["reason"] = "history_recovery_required",
                ["pack_id"] = ex.CommittedPackId.ToString()
            });
    }

    private static OperationOutcome ResolveDurableOutcome(
        OperationOutcome committedOutcome,
        bool hasPostCommitWarnings)
    {
        if (committedOutcome is OperationOutcome.Failed or OperationOutcome.Blocked or OperationOutcome.Canceled)
        {
            return committedOutcome;
        }

        return hasPostCommitWarnings
            ? OperationOutcome.SuccessWithWarnings
            : committedOutcome;
    }

    private static async Task<bool> FinalizeCommittedBackupAsync(
        BackupConfig config,
        IReadOnlyList<ManagedFolder> requestedFolders,
        IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes,
        HistoryCommitRecoveryRequiredException? recoveryRequired = null,
        IReadOnlyDictionary<SourceId, string>? fileReferences = null)
    {
        int configIndex = GetConfigIndex(config);
        bool anyNewFile = sourceOutcomes.Any(item => item.CreatedNewArchive);
        bool hasPostCommitWarnings = false;
        string? recoveryWarning = recoveryRequired is null
            ? null
            : I18n.Format("BackupService_Log_RecoveryRequired", recoveryRequired.CommittedPackId.ToString());

        for (int i = 0; i < requestedFolders.Count; i++)
        {
            var folder = requestedFolders[i];
            var outcome = sourceOutcomes[i];
            var task = outcome.Task;
            if (recoveryWarning is not null && outcome.Status is BackupSourceExecutionStatus.NewArchive or BackupSourceExecutionStatus.Reused)
                AddSourceWarning(outcome, "backup.history_recovery_required", recoveryWarning);
            var sourceHasWarnings = outcome.OperationOutcome == OperationOutcome.SuccessWithWarnings;
            var warningStatus = sourceHasWarnings ? I18n.GetString("BackupService_Task_CompletedWithWarnings") : null;

            try
            {
                if (outcome.Status == BackupSourceExecutionStatus.Unavailable)
                {
                    string unavailableMessage = outcome.MissingSource ? I18n.Format("BackupReceipt_MissingPath", outcome.FolderPath) : I18n.GetString("BackupService_Folder_NoMatchingFiles");
                    if (task is not null)
                    {
                        await RunOnUIAsync(() =>
                        {
                            task.Status = unavailableMessage;
                            task.Progress = 100;
                            task.IsCompleted = true;
                            task.IsIndeterminate = false;
                            task.IsSuccess = false;
                            task.ErrorMessage = outcome.ErrorMessage; task.ErrorDiagnostics = outcome.ErrorDiagnostics;
                            folder.ExecutionStatus = SemanticStatus.Error;
                            folder.StatusText = unavailableMessage;
                        });
                    }
                    Log(unavailableMessage, LogLevel.Warning);
                    BroadcastBackupEvent(configIndex, config, folder, "backup_unavailable", new Dictionary<string, string?>
                    {
                        ["reason"] = outcome.MissingSource ? "source_missing" : "no_matching_files"
                    });
                }
                else if (outcome.CreatedNewArchive)
                {
                    var completedFileName = outcome.GeneratedFileName;
                    var completedReference = outcome.FolderId is { } folderId
                        ? fileReferences?.GetValueOrDefault(new SourceId(folderId)) : null;

                    // 备份完成后检查文件大小，过小时发出警告
                    if (!string.IsNullOrEmpty(completedFileName) && !string.IsNullOrEmpty(config.DestinationPath))
                    {
                        try
                        {
                            if (TryResolveBackupStoragePaths(config.DestinationPath, folder.DisplayName, folder.Path, out _, out var backupSubDir, out _))
                            {
                                var archiveFile = Path.Combine(backupSubDir, completedFileName);
                                if (File.Exists(archiveFile))
                                {
                                    var fileSizeKB = new FileInfo(archiveFile).Length / 1024.0;
                                    var thresholdKB = ConfigService.CurrentConfig?.GlobalSettings?.FileSizeWarningThresholdKB ?? 5;
                                    if (thresholdKB > 0 && fileSizeKB < thresholdKB)
                                    {
                                        AddSourceWarning(outcome, "backup.file_too_small", I18n.Format("BackupService_Log_FileSizeTooSmall", folder.DisplayName, fileSizeKB.ToString("F1"), thresholdKB.ToString()));
                                        hasPostCommitWarnings = true;
                                        BroadcastBackupEvent(configIndex, config, folder, "backup_warning", new Dictionary<string, string?>
                                        {
                                            ["type"] = "file_too_small",
                                            ["size_kb"] = fileSizeKB.ToString("F1")
                                        });
                                    }
                                }
                            }
                        }
                        catch
                        {
                        }
                    }

                    sourceHasWarnings = outcome.WarningDiagnostics.Count > 0 || outcome.OperationOutcome == OperationOutcome.SuccessWithWarnings;
                    warningStatus = sourceHasWarnings ? I18n.GetString("BackupService_Task_CompletedWithWarnings") : null;
                    if (task is not null)
                    {
                        await RunOnUIAsync(() =>
                        {
                            task.Status = recoveryWarning ?? warningStatus ?? I18n.Format("BackupService_Task_Completed");
                            task.Progress = 100;
                            task.IsCompleted = true;
                            task.IsIndeterminate = false;
                            task.IsSuccess = true;
                            folder.ExecutionStatus = warningStatus is null ? SemanticStatus.Success : SemanticStatus.Warning;
                            folder.StatusText = warningStatus ?? I18n.Format("BackupService_Folder_BackupCompleted");
                            folder.LastBackupTime = DateTime.Now.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);
                        });
                    }
                    else
                    {
                        await RunOnUIAsync(() =>
                        {
                            folder.ExecutionStatus = warningStatus is null ? SemanticStatus.Success : SemanticStatus.Warning;
                            folder.StatusText = warningStatus ?? I18n.Format("BackupService_Folder_BackupCompleted");
                            folder.LastBackupTime = DateTime.Now.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);
                        });
                    }

                    if (recoveryRequired is null)
                    {
                        BroadcastBackupEvent(configIndex, config, folder, "backup_success", new Dictionary<string, string?>
                        {
                            ["file"] = completedReference,
                            ["has_warnings"] = sourceHasWarnings ? "true" : "false"
                        });
                    }
                    else
                    {
                        BroadcastBackupEvent(configIndex, config, folder, "backup_warning", new Dictionary<string, string?>
                        {
                            ["type"] = "history_recovery_required",
                            ["pack_id"] = recoveryRequired.CommittedPackId.ToString(),
                            ["message"] = recoveryRequired.Message
                        });
                    }
                    Log(I18n.Format("BackupService_Log_BackupSucceeded", folder.DisplayName), LogLevel.Info);
                }
                else if (outcome.Status == BackupSourceExecutionStatus.Reused)
                {
                    if (task is not null)
                    {
                        await RunOnUIAsync(() =>
                        {
                            task.Status = warningStatus ?? I18n.Format("BackupService_Task_NoChanges");
                            task.Progress = 100;
                            task.IsCompleted = true;
                            task.IsIndeterminate = false;
                            task.IsSuccess = true;
                            folder.ExecutionStatus = warningStatus is null ? SemanticStatus.Success : SemanticStatus.Warning;
                            folder.StatusText = warningStatus ?? I18n.Format("BackupService_Task_NoChanges");
                        });
                    }
                    else
                    {
                        await RunOnUIAsync(() =>
                        {
                            folder.ExecutionStatus = warningStatus is null ? SemanticStatus.Success : SemanticStatus.Warning;
                            folder.StatusText = warningStatus ?? I18n.Format("BackupService_Task_NoChanges");
                        });
                    }
                    Log(I18n.Format("BackupService_Log_BackupSkippedNoChanges", folder.DisplayName), LogLevel.Info);
                }
                else
                {
                    if (task is not null)
                    {
                        await RunOnUIAsync(() =>
                        {
                            task.Status = I18n.Format("BackupService_Task_Failed");
                            task.IsCompleted = true;
                            task.IsIndeterminate = false;
                            task.IsSuccess = false;
                            task.ErrorMessage = outcome.ErrorMessage; task.ErrorDiagnostics = outcome.ErrorDiagnostics;
                            folder.ExecutionStatus = SemanticStatus.Error;
                            folder.StatusText = I18n.Format("BackupService_Folder_BackupFailed");
                        });
                    }
                    else
                    {
                        await RunOnUIAsync(() =>
                        {
                            folder.ExecutionStatus = SemanticStatus.Error;
                            folder.StatusText = I18n.Format("BackupService_Folder_BackupFailed");
                        });
                    }
                    var failureFields = new Dictionary<string, string?>
                    {
                        ["error"] = outcome.ErrorMessage
                    };
                    if (recoveryRequired is not null)
                    {
                        failureFields["history_recovery_required"] = "true";
                        failureFields["pack_id"] = recoveryRequired.CommittedPackId.ToString();
                    }
                    BroadcastBackupEvent(configIndex, config, folder, "backup_failed", failureFields);
                }
                if (task is { IsSourceBackup: true })
                {
                    task.SourceVersionNotCreated = outcome.Status is BackupSourceExecutionStatus.Unavailable or BackupSourceExecutionStatus.Failed;
                    var result = outcome.Status switch
                    {
                        BackupSourceExecutionStatus.Unavailable => outcome.MissingSource ? "Missing" : "Empty",
                        BackupSourceExecutionStatus.Failed => "Failed",
                        _ when sourceHasWarnings => "Warning",
                        BackupSourceExecutionStatus.Reused => "NoChanges",
                        _ => "Completed"
                    };
                    await SourceBackupReceipt.RecordAsync(config.Id, folder, task, result).ConfigureAwait(false);
                }
                await PublishSourceWarningsAsync(config, folder, outcome).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                hasPostCommitWarnings = true;
                AddSourceWarning(outcome, "backup.post_commit_finalization_failed", ex.Message);
                await PublishSourceWarningsAsync(config, folder, outcome).ConfigureAwait(false);
            }
        }

        // 成功 Source 的 LastBackupTime 是否需要持久化，与整个 Run 的 terminal outcome 相互独立。
        if (anyNewFile)
        {
            var saveResult = await ConfigService.SaveAsync().ConfigureAwait(false);
            if (!saveResult.Success)
            {
                hasPostCommitWarnings = true;
                await AddPostCommitWarningAsync(config, requestedFolders, sourceOutcomes, "backup.post_commit_config_save_failed", saveResult.ErrorMessage).ConfigureAwait(false);
            }
        }

        return hasPostCommitWarnings;
    }

    private static async Task<BackupTransactionExecutionResult> CompleteCanceledBackupAsync(
        BackupConfig config, IReadOnlyList<ManagedFolder> folders, IReadOnlyList<BackupSourceExecutionOutcome> outcomes)
    {
        var cleanupSucceeded = await CleanupUncommittedOutcomesAsync(outcomes).ConfigureAwait(false);
        await FinalizeCanceledBackupAsync(config, folders, outcomes).ConfigureAwait(false);
        return BackupTransactionExecutionResult.Canceled(outcomes,
            cleanupFailed: !cleanupSucceeded || outcomes.Any(outcome => outcome.Task?.CaptureCleanupFailed == true));
    }

    private static async Task FinalizeCanceledBackupAsync(
        BackupConfig config,
        IReadOnlyList<ManagedFolder> requestedFolders,
        IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes)
    {
        string canceledMessage = I18n.GetString("Common_Canceled");
        for (int i = 0; i < sourceOutcomes.Count && i < requestedFolders.Count; i++)
        {
            var folder = requestedFolders[i];
            var task = sourceOutcomes[i].Task;
            if (task is null)
            {
                continue;
            }

            try
            {
                await RunOnUIAsync(() =>
                {
                    task.Status = canceledMessage;
                    task.IsCompleted = true;
                    task.IsIndeterminate = false;
                    task.IsSuccess = false;
                    task.IsCanceled = true;
                    task.ErrorMessage = string.Empty;
                    folder.ExecutionStatus = SemanticStatus.Neutral;
                    folder.StatusText = canceledMessage;
                });
                if (task.IsSourceBackup) await SourceBackupReceipt.RecordAsync(config.Id, folder, task, "Canceled").ConfigureAwait(false);
                await PublishSourceWarningsAsync(config, folder, sourceOutcomes[i]).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Canceled backup finalization failed for folder '{folder.DisplayName}': {ex.Message}", LogLevel.Warning);
            }
        }
    }

    private static async Task FinalizeFailedBackupAsync(
        BackupConfig config,
        IReadOnlyList<ManagedFolder> requestedFolders,
        IReadOnlyList<BackupSourceExecutionOutcome> sourceOutcomes,
        string errorMessage)
    {
        int configIndex = GetConfigIndex(config);
        for (int i = 0; i < requestedFolders.Count; i++)
        {
            var folder = requestedFolders[i];
            var outcome = i < sourceOutcomes.Count ? sourceOutcomes[i] : null;
            try
            {
                await FinalizeFailedSourceAsync(configIndex, config, folder, outcome?.Task, errorMessage).ConfigureAwait(false);
                if (outcome?.Task is { IsSourceBackup: true } failed)
                {
                    failed.SourceVersionNotCreated = true;
                    await SourceBackupReceipt.RecordAsync(config.Id, folder, failed, outcome.MissingSource ? "Missing" : "Failed").ConfigureAwait(false);
                }
                if (outcome is not null)
                    await PublishSourceWarningsAsync(config, folder, outcome).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Failed backup finalization failed for folder '{folder.DisplayName}': {ex.Message}", LogLevel.Warning);
            }
        }
    }

    private static async Task FinalizeFailedSourceAsync(
        int configIndex,
        BackupConfig config,
        ManagedFolder folder,
        BackupTask? task,
        string errorMessage)
    {
        await ShowSourceFailureAsync(folder, task, "BackupService_Folder_BackupFailed", errorMessage);
        BroadcastBackupEvent(configIndex, config, folder, "backup_failed", new Dictionary<string, string?>
        {
            ["error"] = "transaction_failed",
            ["message"] = errorMessage
        });
    }
}
