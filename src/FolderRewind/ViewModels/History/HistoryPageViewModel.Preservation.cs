using CommunityToolkit.Mvvm.Input;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel
{
    public IAsyncRelayCommand PreserveWorkingStateCommand { get; }

    private Task PreserveWorkingStateCommandAsync(CancellationToken token)
        => ExecuteOperationAsync("preserve local changes", async ct =>
        {
            if (_currentConfig is not { } config || _currentFolder is not { } folder) return;
            var review = await ReadPreservationReviewAsync(config, folder, ct);
            if (review is null)
            {
                ShowInteractionWarning(I18n.GetString("History_Preserve_Unavailable"));
                return;
            }
            await CapturePreservationAsync(config, review, ct);
        }, token);

    private async Task OfferWorkingStatePreservationAsync(HistoryCheckoutPlan plan, CancellationToken token)
    {
        if (_currentConfig is not { } config || _currentFolder is not { } folder || plan.Checkpoint is not { } checkpoint
            || !Guid.TryParse(folder.Id, out var id) || checkpoint.SourceId.Value != id)
            return;
        var review = await ReadPreservationReviewAsync(config, folder, token);
        var restoreElsewhere = I18n.GetString("History_Preserve_RestoreElsewhere");
        var choice = await _interactions.ChooseAsync(new(
            I18n.GetString("History_Preserve_Title"),
            I18n.GetString(review is null ? "History_Preserve_Unavailable" : "History_Preserve_Required"), [],
            review is null ? restoreElsewhere : I18n.GetString("History_Preserve_Title"),
            review is null ? null : restoreElsewhere), token);
        if (choice.Outcome == HistoryInteractionOutcome.Secondary || review is null && choice.Outcome == HistoryInteractionOutcome.Primary)
        {
            var version = checkpoint.VersionId;
            await ExportVersionAtNewLocationAsync(config, folder, version, version.ToString(), version.ToString(), string.Empty,
                partial: false, token);
        }
        else if (review is not null && choice.Outcome == HistoryInteractionOutcome.Primary)
            await CapturePreservationAsync(config, review, token);
    }

    private static async Task<NativeHistoryApplicationService.WorkingStatePreservationReview?> ReadPreservationReviewAsync(
        BackupConfig config, ManagedFolder folder, CancellationToken token)
    {
        if (!Guid.TryParse(folder.Id, out var source) || source == Guid.Empty) return null;
        try
        {
            return await NativeHistoryApplicationService.PlanWorkingStatePreservationAsync(config, new(source), token);
        }
        catch (Exception error) when (error is HistoryCommitConflictException or HistoryBranchCommandException or InvalidOperationException
            or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task CapturePreservationAsync(BackupConfig config,
        NativeHistoryApplicationService.WorkingStatePreservationReview review, CancellationToken token)
    {
        var name = await _interactions.RequestTextAsync(I18n.GetString("History_Preserve_Title"),
            I18n.Format("History_Preserve_Review", review.History.Anchor.TargetCheckpointId!.Value.ToString(), review.History.Directory.LogicalPath),
            I18n.Format("History_Preserve_SuggestedName", Guid.NewGuid().ToString("N")[..6]), cancellationToken: token);
        if (string.IsNullOrWhiteSpace(name) || !await VerifyPasswordIfRequiredAsync(config, token)) return;
        try
        {
            var capture = await NativeHistoryApplicationService.PreserveWorkingStateAsync(config, review, name, token);
            _interactions.Notify(HistoryNotificationKind.Success,
                I18n.Format("History_Preserve_Saved", capture.NewBranchUpdates[0].Name));
            await RefreshCurrentHistoryAsync(token);
        }
        catch (Exception error) when (error is HistoryCommitConflictException or HistoryBranchCommandException or InvalidOperationException
            or IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            ShowInteractionWarning(I18n.GetString("History_Preserve_Failed"));
        }
    }
}
