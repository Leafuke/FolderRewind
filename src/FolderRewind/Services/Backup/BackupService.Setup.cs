using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.Models;
using FolderRewind.History.Domain;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Services;

public static partial class BackupService
{
    // 与既有入口共用事务和全局任务。页面销毁不会取消已开始的备份。
    public static async Task<SetupBackupResult> BackupForSetupAsync(BackupConfig config, System.Collections.Generic.IReadOnlyList<string>? sourceIds = null)
    {
        var requested = config.SourceFolders.Where(s => sourceIds is null || sourceIds.Contains(s.Id)).ToArray();
        var result = await ExecuteBackupTransactionAsync(config, requested,
            BackupInvocationOptions.ForManual(""), cancellationToken: CancellationToken.None).ConfigureAwait(false);
        if (config.StorageMode == BackupStorageMode.FolderCopy)
        {
            var copySources = requested.Select(folder =>
            {
                var copied = result.SourceOutcomes.FirstOrDefault(source => source.FolderId == Guid.Parse(folder.Id));
                var outcome = copied?.OperationOutcome switch
                {
                    OperationOutcome.Canceled => SetupSourceOutcome.Canceled,
                    OperationOutcome.NoChanges => SetupSourceOutcome.NoChange,
                    OperationOutcome.Success or OperationOutcome.SuccessWithWarnings
                        when copied.CopyResult?.Complete == true => SetupSourceOutcome.Copied,
                    null => result.Outcome == OperationOutcome.Canceled ? SetupSourceOutcome.NotExecuted : SetupSourceOutcome.Failed,
                    _ => SetupSourceOutcome.Failed
                };
                var error = copied?.ErrorMessage ?? result.Diagnostic;
                return new SetupSourceResult(folder.Id, folder.DisplayName, outcome, null, folder.SourceScope.IsPartial
                    || (folder.BackupScopeOverride ?? config.BackupScope).IsPluginScopeEnabled,
                    string.IsNullOrWhiteSpace(error) ? [] : [error])
                {
                    CopySummary = copied?.CopyResult is { } summary
                        ? I18n.Format("FolderCopy_ResultSummary", summary.Added + summary.Updated, summary.Unchanged, summary.Retained, summary.Issues.Count)
                        : string.Empty,
                    WarningDiagnostics = OperationDiagnosticFormatter.CaptureWarnings(copied?.WarningDiagnostics ?? [], [])
                };
            }).ToArray();
            return new(copySources, null, result.CopyRunId, false, DateTimeOffset.UtcNow);
        }
        var run = result.CommittedBatch?.Run;
        var versions = result.CommittedBatch?.NewVersions;
        var sources = requested.Select(folder =>
        {
            var sourceId = new SourceId(Guid.Parse(folder.Id));
            var executed = result.SourceOutcomes.FirstOrDefault(s => s.FolderId == sourceId.Value);
            var fact = run?.SourceResults.FirstOrDefault(s => s.SourceId == sourceId);
            var version = versions?.FirstOrDefault(v => v.SourceId == sourceId);
            // 未提交的归档不能算新版本，沿用旧版本不能冒充本次捕获。
            var outcome = fact?.Outcome switch
            {
                BackupRunSourceOutcome.Captured when version is not null => SetupSourceOutcome.Captured,
                BackupRunSourceOutcome.Reused => SetupSourceOutcome.NoChange,
                BackupRunSourceOutcome.Failed or BackupRunSourceOutcome.Unavailable => SetupSourceOutcome.Failed,
                _ when result.HistoryRecoveryRequired && executed?.CreatedNewArchive == true => SetupSourceOutcome.NeedsRecovery,
                _ when executed?.OperationOutcome == OperationOutcome.Canceled => SetupSourceOutcome.Canceled,
                _ when executed is not null => SetupSourceOutcome.Failed,
                _ => SetupSourceOutcome.NotExecuted
            };
            var warnings = OperationDiagnosticFormatter.CaptureWarnings(executed?.WarningDiagnostics ?? [], fact?.Diagnostics ?? []);
            var diagnostics = (fact?.Diagnostics.Where(d => d.Severity == HistoryDiagnosticSeverity.Error).Select(d => d.Code) ?? [])
                .Concat(string.IsNullOrWhiteSpace(executed?.ErrorMessage) ? [] : new[] { executed.ErrorMessage })
                .Concat(outcome == SetupSourceOutcome.NeedsRecovery && result.Outcome == OperationOutcome.RecoveryRequired
                    && result.RecoveryMessage is { Length: > 0 } recoveryMessage ? [recoveryMessage] : [])
                .ToArray();
            return new SetupSourceResult(folder.Id, folder.DisplayName, outcome, fact?.VersionId?.ToString(),
                version?.CaptureScope == CaptureScope.PartialSource, diagnostics) { WarningDiagnostics = warnings };
        }).ToArray();
        return new(sources, sources.Length == 1 ? run?.SourceResults.SingleOrDefault()?.CheckpointId?.ToString() : null, run?.RunId.ToString(),
            result.HistoryRecoveryRequired, DateTimeOffset.UtcNow);
    }
}
