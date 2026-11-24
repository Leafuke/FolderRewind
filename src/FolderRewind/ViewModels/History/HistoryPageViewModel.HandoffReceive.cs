using CommunityToolkit.Mvvm.Input;
using FolderRewind.History.Cloud;
using FolderRewind.History.LocalState;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel
{
    public IAsyncRelayCommand ReceiveHandoffCommand { get; }

    private Task ReceiveHandoffCommandAsync(CancellationToken token)
        => ExecuteOperationAsync("receive handoff", ReceiveHandoffCoreAsync, token);

    private async Task ReceiveHandoffCoreAsync(CancellationToken token)
    {
        if (_currentConfig is not { } config) return;
        if (HistoryHandoffNewLocationState.HasPending(config.Id))
        {
            await ResolvePendingHandoffLocationAsync(config, token);
            return;
        }
        if (_currentFolder is not { } folder
            || !Guid.TryParse(folder.Id, out var id) || id == Guid.Empty) return;

        SetOperationStatus("HistoryHandoff_Reading");
        var list = await CloudSyncService.ListHandoffsAsync(config, new(id), token);
        if (list.Latest.IsEmpty)
        {
            ShowInteractionWarning(I18n.GetString(list.UnverifiedReceipts == 0 ? "HistoryHandoff_None" : "HistoryHandoff_Unverified"));
            return;
        }
        var candidate = await ChooseHandoffAsync(list, token);
        if (candidate is null) return;
        var review = await NativeHistoryApplicationService.ReviewHandoffAsync(config, list.Target, candidate, token);
        var receipt = candidate.Receipt;
        var fields = new List<HistoryReviewField>
        {
            new(I18n.GetString("History_Checkout_TargetBranch"), candidate.BranchName),
            new(I18n.GetString("History_Checkout_TargetVersion"), receipt.VersionId.ToString()),
            new(I18n.GetString("HistoryHandoff_DownloadBytes"), candidate.EstimatedBytes is { } bytes ? OfflineBytes(bytes)
                : I18n.GetString("HistoryOffline_UnknownSize"))
        };
        if (receipt.Observations.TryGetValue("minecraft.dataVersion", out var worldVersion))
            fields.Add(new(I18n.GetString("HistoryHandoff_WorldVersion"), worldVersion));
        var decision = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_ReceiveTitle"),
            ReceiveReadinessText(review.Readiness), [], I18n.GetString("HistoryHandoff_Download"), Fields: fields), token);
        if (decision.Outcome != HistoryInteractionOutcome.Primary || !await VerifyPasswordIfRequiredAsync(config, token)) return;

        SetOperationStatus("HistoryHandoff_Downloading");
        var progress = new Progress<(int Done, int Total)>(count =>
        {
            if (count.Total == 0 || token.IsCancellationRequested) return;
            _operationStatus = I18n.Format("HistoryHandoff_DownloadProgress", count.Done, count.Total);
            OnPropertyChanged(nameof(OperationStatus));
        });
        using var prepared = await NativeHistoryApplicationService.DownloadHandoffAsync(config, review,
            (done, total) => ((IProgress<(int Done, int Total)>)progress).Report((done, total)), token);
        if (prepared.Status != HistoryOfflineStatus.Ready)
        {
            ShowInteractionWarning(OfflineStatusText(prepared.Status));
            return;
        }

        var canApply = prepared.Review.Readiness == HandoffReceiveReadiness.Apply;
        var canContinueElsewhere = NativeHistoryApplicationService.CanContinueInNewHandoffLocation(prepared);
        var copy = I18n.GetString("HistoryHandoff_RestoreCopy");
        IReadOnlyList<HistoryReviewField>? applyFields = null;
        if (canApply)
        {
            SetOperationStatus("HistoryHandoff_Comparing");
            var changes = await NativeHistoryApplicationService.CompareHandoffVersionsAsync(config, prepared, token);
            applyFields =
            [
                new(I18n.GetString("History_Checkout_RestoreDirectory"), review.Binding.ComparisonRoot),
                new(I18n.GetString("HistoryHandoff_Changes"), changes is { } diff
                    ? I18n.Format("HistoryHandoff_ChangeSummary", diff.Added, diff.Changed, diff.Removed)
                    : I18n.GetString("HistoryHandoff_DiffUnavailable"))
            ];
        }
        if (canContinueElsewhere)
        {
            var options = new List<HistoryChoiceOption>();
            if (canApply) options.Add(new("apply", I18n.GetString("HistoryHandoff_Apply")));
            options.Add(new("continue", I18n.GetString("HistoryHandoff_ContinueElsewhere")));
            options.Add(new("copy", copy));
            var next = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_ReceiveTitle"),
                canApply ? I18n.GetString("HistoryHandoff_ApplyReview") : I18n.GetString("HistoryHandoff_ChooseNewLocation"),
                options, I18n.GetString("Common_Confirm"), InitialValue: options[0].Value, Fields: applyFields), token);
            if (next.Outcome != HistoryInteractionOutcome.Primary) return;
            switch (next.Value)
            {
                case "apply": await ApplyHandoffCoreAsync(config, prepared, token); break;
                case "continue": await ContinueHandoffElsewhereAsync(config, prepared, token); break;
                case "copy": await RestoreHandoffCopyAsync(config, prepared, token); break;
            }
            return;
        }
        var applyOrCopy = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_ReceiveTitle"),
            canApply ? I18n.GetString("HistoryHandoff_ApplyReview") : ReceiveReadinessText(prepared.Review.Readiness), [],
            canApply ? I18n.GetString("HistoryHandoff_Apply") : copy, canApply ? copy : null,
            IsDestructive: canApply, Fields: applyFields), token);
        if (applyOrCopy.Outcome == HistoryInteractionOutcome.Secondary || !canApply && applyOrCopy.Outcome == HistoryInteractionOutcome.Primary)
            await RestoreHandoffCopyAsync(config, prepared, token);
        else if (canApply && applyOrCopy.Outcome == HistoryInteractionOutcome.Primary)
            await ApplyHandoffCoreAsync(config, prepared, token);
    }

    private async Task<HistoryHandoffCandidate?> ChooseHandoffAsync(CloudHandoffList list, CancellationToken token)
    {
        var candidates = list.Latest;
        var mayShowOlder = !list.Historical.IsEmpty;
        while (true)
        {
            var options = candidates.Select(item => new HistoryChoiceOption(ChoiceId(item), I18n.Format("HistoryHandoff_ReceiptChoice",
                item.BranchName, item.Receipt.DeviceAlias ?? I18n.GetString("HistoryHandoff_UnknownDevice"),
                item.Receipt.VersionId.ToString()[..8], item.Receipt.PublishedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))))
                .ToArray();
            var chosen = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_ReceiveTitle"),
                I18n.GetString(list.UnverifiedReceipts > 0 ? "HistoryHandoff_Unverified" : "HistoryHandoff_Select"), options,
                I18n.GetString("HistoryHandoff_Review"), mayShowOlder ? I18n.GetString("HistoryHandoff_Earlier") : null,
                options.Length == 1 ? options[0].Value : null), token);
            if (chosen.Outcome == HistoryInteractionOutcome.Secondary && mayShowOlder)
            {
                candidates = list.Historical;
                mayShowOlder = false;
                continue;
            }
            return chosen.Outcome == HistoryInteractionOutcome.Primary
                ? candidates.FirstOrDefault(item => ChoiceId(item) == chosen.Value) : null;
        }

        static string ChoiceId(HistoryHandoffCandidate item) => item.Receipt.BranchId + "/" + item.Receipt.ReceiptId.ToString("N");
    }

    private async Task ApplyHandoffCoreAsync(BackupConfig config, PreparedHandoff prepared, CancellationToken token)
    {
        SetOperationStatus("HistoryHandoff_Applying");
        var result = await ApplyUnderProtectionAsync(config, prepared, null, token);
        if (result.Status == HandoffApplyStatus.NeedsPreservation)
        {
            var name = await _interactions.RequestTextAsync(I18n.GetString("History_Preserve_Title"),
                I18n.GetString("HistoryHandoff_PreserveBeforeApply"),
                I18n.Format("History_Preserve_SuggestedName", Guid.NewGuid().ToString("N")[..6]), cancellationToken: token);
            if (string.IsNullOrWhiteSpace(name)) return;
            result = await ApplyUnderProtectionAsync(config, prepared, name, token);
        }
        if (result.Status is HandoffApplyStatus.Applied or HandoffApplyStatus.AlreadyApplied)
        {
            _interactions.Notify(HistoryNotificationKind.Success,
                I18n.GetString(result.Status == HandoffApplyStatus.Applied ? "HistoryHandoff_Applied" : "HistoryHandoff_AlreadyApplied"));
            if (!string.IsNullOrEmpty(result.Diagnostic)) ShowInteractionWarning(result.Diagnostic);
            await RefreshCurrentHistoryAsync(token);
            return;
        }
        if (result.Status == HandoffApplyStatus.RecoveryRequired)
        {
            ShowInteractionWarning(I18n.GetString("HistoryHandoff_RecoveryRequired"));
            return;
        }
        var alternative = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_ReceiveTitle"),
            string.Join("\n\n", new[] { result.Diagnostic, I18n.GetString("HistoryHandoff_NewLocationRequired") }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct()),
            [], I18n.GetString("HistoryHandoff_RestoreCopy")), token);
        if (alternative.Outcome == HistoryInteractionOutcome.Primary)
            await RestoreHandoffCopyAsync(config, prepared, token);
    }

    private static async Task<HandoffApplyResult> ApplyUnderProtectionAsync(BackupConfig config, PreparedHandoff prepared,
        string? preservationBranchName, CancellationToken token)
    {
        try { return await NativeHistoryApplicationService.ApplyHandoffAsync(config, prepared, preservationBranchName, token); }
        catch (Exception error) when (error is InvalidOperationException or IOException or History.Application.HistoryCommitConflictException)
        { return new(HandoffApplyStatus.Blocked, NormalizeDiagnostic(error.Message)); }
    }

    private async Task RestoreHandoffCopyAsync(BackupConfig config, PreparedHandoff prepared, CancellationToken token)
    {
        var parent = await _interactions.PickFolderAsync(token);
        if (string.IsNullOrWhiteSpace(parent)) return;
        var destination = Path.Combine(parent, "FolderRewind-handoff-" + Guid.NewGuid().ToString("N"));
        var check = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_RestoreCopy"), I18n.GetString("HistoryHandoff_CopyReview"),
            [], I18n.GetString("HistoryHandoff_RestoreCopy"), Fields: [new(I18n.GetString("History_Checkout_RestoreDirectory"), destination)]), token);
        if (check.Outcome != HistoryInteractionOutcome.Primary) return;
        SetOperationStatus("Restore_Progress");
        await NativeHistoryApplicationService.ExportHandoffCopyAsync(config, prepared, destination, token);
        _interactions.Notify(HistoryNotificationKind.Success, I18n.Format("HistoryHandoff_Copied", destination));
    }

    private async Task ContinueHandoffElsewhereAsync(BackupConfig config, PreparedHandoff prepared, CancellationToken token)
    {
        var parent = await _interactions.PickFolderAsync(token);
        if (string.IsNullOrWhiteSpace(parent)) return;
        var receipt = prepared.Review.Candidate.Receipt;
        var destination = Path.Combine(parent, "FolderRewind-world-" + Guid.NewGuid().ToString("N")[..12]);
        var confirmation = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_ContinueElsewhere"),
            I18n.Format("HistoryHandoff_ContinueLocationReview", prepared.Review.Candidate.BranchName), [],
            I18n.GetString("HistoryHandoff_ContinueElsewhere"), IsDestructive: true, Fields:
            [
                new(I18n.GetString("HistoryHandoff_PreviousLocation"), prepared.Review.Binding.ComparisonRoot),
                new(I18n.GetString("History_Checkout_RestoreDirectory"), destination)
            ]), token);
        if (confirmation.Outcome != HistoryInteractionOutcome.Primary) return;
        SetOperationStatus("HistoryHandoff_Applying");
        await ExecuteHandoffLocationAsync(config, receipt.SourceId.Value, async () =>
            await NativeHistoryApplicationService.ContinueHandoffInNewLocationAsync(config, prepared, destination, token), token);
    }

    private async Task ResolvePendingHandoffLocationAsync(BackupConfig config, CancellationToken token)
    {
        var pending = HistoryHandoffNewLocationState.Read(config.Id);
        if (pending is null) return;
        var decision = await _interactions.ChooseAsync(new(I18n.GetString("HistoryHandoff_ContinueElsewhere"),
            I18n.GetString("HistoryHandoff_NewBindingPending"), [], I18n.GetString("HistoryHandoff_ResumeLocation"),
            I18n.GetString("HistoryHandoff_RevertLocation"), Fields:
            [
                new(I18n.GetString("HistoryHandoff_PreviousLocation"), pending.OldPath),
                new(I18n.GetString("History_Checkout_RestoreDirectory"), pending.NewPath)
            ]), token);
        if (decision.Outcome == HistoryInteractionOutcome.Cancelled) return;
        await ExecuteHandoffLocationAsync(config, pending.Receipt.SourceId.Value, async () =>
            await NativeHistoryApplicationService.ResumeHandoffNewLocationAsync(config, decision.Outcome == HistoryInteractionOutcome.Secondary, token), token);
    }

    private async Task ExecuteHandoffLocationAsync(BackupConfig config, Guid source, Func<Task<HandoffApplyResult>> change, CancellationToken token)
    {
        HandoffApplyResult result;
        try { result = await change(); }
        catch (Exception error) when (error is InvalidOperationException or IOException or History.Application.HistoryCommitConflictException)
        {
            result = new(HistoryHandoffNewLocationState.HasPending(config.Id) ? HandoffApplyStatus.RecoveryRequired : HandoffApplyStatus.Blocked,
                NormalizeDiagnostic(error.Message));
        }
        finally
        {
            if (_currentConfig?.Id == config.Id && ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(item => item.Id == config.Id) is { } live)
            {
                _currentConfig = live;
                _currentFolder = live.SourceFolders.FirstOrDefault(item => Guid.TryParse(item.Id, out var id) && id == source) ?? _currentFolder;
            }
        }
        if (result.Status is HandoffApplyStatus.Applied or HandoffApplyStatus.BindingReverted)
        {
            _interactions.Notify(HistoryNotificationKind.Success,
                I18n.GetString(result.Status == HandoffApplyStatus.Applied ? "HistoryHandoff_Applied" : "HistoryHandoff_LocationReverted"));
            if (!string.IsNullOrWhiteSpace(result.Diagnostic)) ShowInteractionWarning(result.Diagnostic);
            await RefreshCurrentHistoryAsync(token);
        }
        else
            ShowInteractionWarning(result.Status == HandoffApplyStatus.RecoveryRequired
                ? I18n.GetString("HistoryHandoff_NewBindingPending") : result.Diagnostic);
    }

    private static string ReceiveReadinessText(HandoffReceiveReadiness readiness)
        => I18n.GetString(readiness switch
        {
            HandoffReceiveReadiness.Apply => "HistoryHandoff_Preview",
            HandoffReceiveReadiness.WaitingForPublication => "HistoryHandoff_Waiting",
            HandoffReceiveReadiness.Divergent => "HistoryHandoff_Divergent",
            HandoffReceiveReadiness.BoundaryChanged => "HistoryHandoff_BoundaryChanged",
            HandoffReceiveReadiness.ProtectionUnavailable => "OperationDiagnostic_StoppedSourceProtectionUnavailable",
            _ => "HistoryHandoff_NewLocationRequired"
        });
}
