using FolderRewind.History.Application;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class BackupService
{
    internal static BackupTaskCollection UserBackupRuns { get; } = new();
    private static readonly ConcurrentDictionary<string, UserBackupRun> CancellableRuns = new(StringComparer.Ordinal);
    private static int _activeBackupOperations;

    internal static bool HasActiveBackupOperations => Volatile.Read(ref _activeBackupOperations) != 0;

    private sealed class BackupOperationActivity : IDisposable
    {
        public BackupOperationActivity() => Interlocked.Increment(ref _activeBackupOperations);
        public void Dispose() => Interlocked.Decrement(ref _activeBackupOperations);
    }

    internal static void RequestUserBackupCancellation(BackupTask task)
    {
        if (task is { IsBackupRun: true, OperationId: { } id }
            && CancellableRuns.TryGetValue(id, out var run) && run.Cancellation.TryRequestCancellation())
            run.UpdateStageOnUi();
    }

    private static bool CanOfferRunCancellation(BackupConfig config, BackupInvocationOptions? options, HistoryCommitIntent intent)
        => options is { Source: BackupInvocationSource.Manual or BackupInvocationSource.Automatic or BackupInvocationSource.PluginHotkey, Protect: false,
                RequestSemanticCheckpoint: false, ConfigurationHandoff: null }
            && intent == HistoryCommitIntent.AdvanceBranch
            && (config.StorageMode == BackupStorageMode.FolderCopy || config.Kind?.OwnerId == "folderrewind.core"
                && !NativeHistoryArtifactTransformPolicy.IsIncremental(config.ArtifactTransformPolicy));

    private sealed class UserBackupRun(string operationId, BackupConfig config, ManagedFolder? source)
    {
        private readonly BackupTask _task = new()
        {
            IsBackupRun = true,
            ConfigId = config.Id,
            FolderId = source?.Id,
            OperationId = operationId,
            FolderName = source is null ? config.Name : I18n.Format("BackupTasks_RunSource", config.Name, source.DisplayName),
            BackupRunScope = I18n.GetString(source is null ? "BackupTasks_RunAllSources" : "BackupTasks_RunOneSource"),
            Status = I18n.GetString("BackupTasks_RunPreparing")
        };

        public BackupRunCancellation Cancellation { get; } = new();
        public BackupTransactionExecutionResult? Result { get; set; }

        public async Task RegisterAsync()
        {
            if (!CancellableRuns.TryAdd(operationId, this))
                throw new InvalidOperationException("Duplicate backup operation identity.");
            await RunOnUIAsync(() => UserBackupRuns.Insert(0, _task)).ConfigureAwait(false);
        }

        public Task UpdateStageAsync() => RunOnUIAsync(UpdateStageOnUi);

        public void UpdateStageOnUi()
        {
            var stage = Cancellation.Stage;
            if (stage == BackupRunStage.Finished) return;
            _task.BackupRunStage = stage;
            _task.Status = I18n.GetString(stage switch
            {
                BackupRunStage.Capturing => "Setup_BackupRunning",
                BackupRunStage.Canceling => "BackupTasks_RunCanceling",
                BackupRunStage.Committing => "BackupTasks_RunCommitting",
                _ => "BackupTasks_RunPreparing"
            });
        }

        public async Task FinishAsync()
        {
            CancellableRuns.TryRemove(operationId, out _);
            try { await Cancellation.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { LogService.LogError("Backup cancellation callback failed.", nameof(BackupService), error); }

            var result = Result;
            var outcome = result?.Outcome ?? OperationOutcome.Failed;
            await RunOnUIAsync(() =>
            {
                _task.BackupRunStage = BackupRunStage.Finished;
                _task.IsCanceled = outcome == OperationOutcome.Canceled;
                _task.IsSuccess = result?.HistoryRecoveryRequired != true
                    && outcome is OperationOutcome.Success or OperationOutcome.SuccessWithWarnings or OperationOutcome.NoChanges;
                _task.WarningDiagnostics = result is null ? [] : result.CompletionDiagnostics
                    .Concat(result.SourceOutcomes.SelectMany(source => source.WarningDiagnostics))
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning).ToArray();
                _task.IsIndeterminate = false;
                _task.Status = I18n.GetString(result?.CancellationCleanupFailed == true ? "BackupTasks_RunCancelCleanupFailed" :
                    "NotificationCenter_Result_" + (outcome switch
                    {
                        OperationOutcome.Canceled => "Canceled",
                        _ when result?.HistoryRecoveryRequired == true => "RecoveryRequired",
                        OperationOutcome.NoChanges => "NoChanges",
                        OperationOutcome.Success => "Success",
                        OperationOutcome.SuccessWithWarnings => "Warning",
                        _ => "Failed"
                    }));
                if ((!_task.IsSuccess && !_task.IsCanceled) || result?.CancellationCleanupFailed == true)
                    _task.ErrorMessage = result?.Diagnostic ?? _task.Status;
                _task.IsCompleted = true;
            }).ConfigureAwait(false);
        }
    }
}
