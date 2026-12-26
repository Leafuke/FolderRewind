using CommunityToolkit.Mvvm.Input;
using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel
{
    private bool CanSendWorldHandoff() => CanExecuteOperation() && CanUsePerSourceActions && _currentConfig is { } config
        && NativeHistoryApplicationService.HasWorldHandoffProvider(config);

    private bool CanSendMergedWorldHandoff(NativeHistoryVersionViewItem? item) => item?.CanSendMergedHandoff == true && CanSendWorldHandoff();

    [RelayCommand(CanExecute = nameof(CanSendWorldHandoff))]
    private Task SendCurrentWorldHandoffAsync(CancellationToken token)
        => ExecuteOperationAsync("world handoff send", async ct =>
        {
            if (_currentConfig is not { } config || _currentFolder is not { } folder || !Guid.TryParse(folder.Id, out var source)) return;
            if (!await VerifyPasswordIfRequiredAsync(config, ct)) return;
            await ReviewAndSendWorldHandoffAsync(config, new(source), null, null, ct);
        }, token);

    [RelayCommand(CanExecute = nameof(CanSendMergedWorldHandoff))]
    private Task SendMergedWorldHandoffAsync(NativeHistoryVersionViewItem? item, CancellationToken token)
        => ExecuteOperationAsync("world handoff merge send", async ct =>
        {
            if (item?.CanSendMergedHandoff != true || _currentConfig is not { } config) return;
            if (!await VerifyPasswordIfRequiredAsync(config, ct)) return;
            var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, ct);
            var checkpoints = (await runtime.Query.GetAllCheckpointsAsync(ct)).Where(point => point.VersionId == item.VersionId)
                .Select(point => point.CheckpointId).ToHashSet();
            var choices = (await runtime.Query.GetAllBranchUpdatesAsync(ct)).Where(update => update.SourceId == item.SourceId
                && update.Reason == BranchUpdateReason.Merged && update.MergeProvenance is not null && !update.IsDeleted
                && update.TargetCheckpointId is { } target && checkpoints.Contains(target)).ToArray();
            var selected = choices.Length == 1 ? choices[0] : null;
            if (choices.Length > 1)
            {
                var decision = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_MergeTitle"),
                    I18n.GetString("HistoryHandoff_MergeChoose"), choices.Select(update => new HistoryChoiceOption(update.UpdateId.ToString(),
                        update.Name + " · " + update.UpdateId)).ToArray(), I18n.GetString("Common_Confirm")), ct);
                if (decision.Outcome != HistoryInteractionOutcome.Primary) return;
                selected = choices.SingleOrDefault(update => update.UpdateId.ToString() == decision.Value);
            }
            if (selected is null) { _interactions.Notify(HistoryNotificationKind.Warning, I18n.GetString("HistoryHandoff_SelectionChanged")); return; }
            await ReviewAndSendWorldHandoffAsync(config, item.SourceId, selected.BranchId, selected.UpdateId, ct);
        }, token);

    [RelayCommand(CanExecute = nameof(CanUseWorldHandoffOutbox))]
    private Task WorldHandoffOutboxAsync(CancellationToken token)
        => ExecuteOperationAsync("world handoff outbox", async ct =>
        {
            if (_currentConfig is not { } config || _currentFolder is not { } folder || !Guid.TryParse(folder.Id, out var source)) return;
            var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, ct);
            var pending = runtime.HandoffSends.Read().Where(item => !item.IsTerminal && item.Basis.SourceId.Value == source).ToArray();
            if (pending.Length == 0) { _interactions.Notify(HistoryNotificationKind.Info, I18n.GetString("HistoryHandoff_NoPending")); return; }
            var options = pending.Select(item => new HistoryChoiceOption(item.ReceiptId.ToString("N"),
                I18n.GetString("HistoryHandoff_Phase_" + item.Phase) + " · " + UserDisplayFormatter.ShortDateTime(item.CreatedAtUtc.ToLocalTime()) + " · " + item.ReceiptId.ToString("N")[..8])).ToArray();
            var decision = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_OutboxTitle"), I18n.GetString("HistoryHandoff_OutboxHelp"), options,
                I18n.GetString("HistoryHandoff_Retry"), I18n.GetString("HistoryHandoff_Abandon")), ct);
            if (decision.Outcome == HistoryInteractionOutcome.Cancelled || !Guid.TryParseExact(decision.Value, "N", out var id)) return;
            try
            {
                WorldHandoffSendResult result;
                if (decision.Outcome == HistoryInteractionOutcome.Secondary)
                {
                    if (!await _interactions.ConfirmAsync(I18n.GetString("HistoryHandoff_Abandon"), I18n.GetString("HistoryHandoff_AbandonReview"),
                        I18n.GetString("Common_Confirm"), true, ct)) return;
                    result = await CloudSyncService.AbandonWorldHandoffSendAsync(config, id, ct);
                }
                else result = await CloudSyncService.ResumeWorldHandoffSendAsync(config, id, ct);
                NotifyWorldHandoff(result);
                await RefreshCurrentHistoryAsync(ct);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or HistoryCommitConflictException)
            { _interactions.Notify(HistoryNotificationKind.Warning, WorldHandoffFailureText(error.Message, "HistoryHandoff_RetryPending")); }
        }, token);

    private bool CanUseWorldHandoffOutbox() => CanExecuteOperation() && CanUsePerSourceActions && _currentConfig is not null;

    private async Task ReviewAndSendWorldHandoffAsync(BackupConfig config, SourceId source, BranchId? branch, BranchUpdateId? merged, CancellationToken token)
    {
        try
        {
            var review = await CloudSyncService.PreviewWorldHandoffSendAsync(config, source, branch, merged, token);
            var bytes = review.EstimatedBytes is { } estimate ? OfflineBytes(estimate) : I18n.GetString("HistoryOffline_UnknownSize");
            var text = I18n.Format(merged is null ? "HistoryHandoff_CurrentReview" : "HistoryHandoff_MergeReview", review.SourceName,
                CloudCommandSecurity.Redact(review.Target.RemoteRoot), bytes);
            if (!await _interactions.ConfirmAsync(I18n.GetString(merged is null ? "HistoryHandoff_CurrentTitle" : "HistoryHandoff_MergeTitle"),
                text, I18n.GetString("HistoryHandoff_Send"), cancellationToken: token)) return;
            SetOperationStatus("HistoryHandoff_Sending");
            NotifyWorldHandoff(await CloudSyncService.CommitWorldHandoffSendAsync(config, review, token));
            await RefreshCurrentHistoryAsync(token);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or HistoryCommitConflictException)
        { _interactions.Notify(HistoryNotificationKind.Warning, WorldHandoffFailureText(error.Message, "HistoryHandoff_RetryPending")); }
    }

    private void NotifyWorldHandoff(WorldHandoffSendResult result)
    {
        if (result.State == WorldHandoffSendState.Published)
            _interactions.Notify(HistoryNotificationKind.Success, I18n.GetString("HistoryHandoff_ReadyToReceive"));
        else if (result.State == WorldHandoffSendState.Abandoned)
            _interactions.Notify(HistoryNotificationKind.Info, I18n.GetString("HistoryHandoff_Abandoned"));
        else if (result.WaitCanceled)
            _interactions.Notify(HistoryNotificationKind.Info, I18n.GetString("HistoryHandoff_WaitCanceled"));
        else _interactions.Notify(HistoryNotificationKind.Warning, WorldHandoffFailureText(result.Diagnostic,
            result.State == WorldHandoffSendState.Conflict ? "HistoryHandoff_ReceiptConflict" : "HistoryHandoff_RetryPending"));
    }

    private static string WorldHandoffFailureText(string diagnostic, string fallback)
    {
        if (diagnostic.Contains("plugin.stopped_source_in_use", StringComparison.Ordinal)) return I18n.GetString("OperationDiagnostic_StoppedSourceInUse");
        if (diagnostic.Contains("stopped_source_layout_unsupported", StringComparison.Ordinal)) return I18n.GetString("OperationDiagnostic_StoppedWorldLayoutUnsupported");
        if (diagnostic.Contains("stopped_source_scope_incomplete", StringComparison.Ordinal) || diagnostic.Contains("handoff.capture-incomplete", StringComparison.Ordinal))
            return I18n.GetString("OperationDiagnostic_StoppedWorldScopeIncomplete");
        if (diagnostic.Contains("handoff.provider-required", StringComparison.Ordinal) || diagnostic.Contains("stopped_source_protection_unavailable", StringComparison.Ordinal))
            return I18n.GetString("OperationDiagnostic_StoppedSourceProtectionUnavailable");
        if (diagnostic.Contains("handoff.selection-changed", StringComparison.Ordinal) || diagnostic.Contains("plugin.stopped_source_binding_changed", StringComparison.Ordinal))
            return I18n.GetString("HistoryHandoff_SelectionChanged");
        if (diagnostic.Contains("handoff.merge-checkout-required", StringComparison.Ordinal)) return I18n.GetString("HistoryHandoff_MergeCheckoutRequired");
        if (diagnostic.Contains("plugin.stopped_source_protection_unknown", StringComparison.Ordinal) || diagnostic.Contains("stopped_source_environment_unknown", StringComparison.Ordinal))
            return I18n.GetString("OperationDiagnostic_StoppedSourceProtectionUnknown");
        if (diagnostic.Contains("handoff.remote-closure-unverified", StringComparison.Ordinal)) return I18n.GetString("HistoryHandoff_RemoteUnverified");
        var cloud = CloudFailurePresentation.Kind("", diagnostic);
        return cloud is "Authentication" or "Permission" or "Offline" or "Timeout" or "Connection" ? CloudFailurePresentation.Message(cloud) : I18n.GetString(fallback);
    }
}
