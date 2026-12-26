using CommunityToolkit.Mvvm.Input;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel
{
    private readonly IHistoryInteractionService _interactions;
    private readonly HistoryInteractionController _interactionController;
    private int _operationBusy;

    public HistoryPageViewModel()
        : this(new HistoryInteractionService(MainWindowService.GetXamlRoot))
    {
    }

    internal HistoryPageViewModel(IHistoryInteractionService interactions)
    {
        _interactions = interactions ?? throw new ArgumentNullException(nameof(interactions));
        _interactionController = new HistoryInteractionController(interactions);
        InitializeWorkspaceRepairCommands();

        ChangeSelectionCommand = new AsyncRelayCommand<HistorySelectionRequest>(
            ChangeSelectionCommandAsync,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        ChangeViewModeCommand = new AsyncRelayCommand<HistoryViewMode>(
            ChangeViewModeCommandAsync,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        RetryCommand = new AsyncRelayCommand(RetryCommandAsync, CanExecuteOperation);
        ViewVersionCommand = new RelayCommand<NativeHistoryVersionViewItem>(ViewVersion);
        PreviewWorldCommand = new RelayCommand<NativeHistoryVersionViewItem>(PreviewWorld,
            item => item?.CanPreviewWorld == true && CanExecuteItemOperation(item));
        EditVersionCommentCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(EditVersionCommentCommandAsync, CanExecuteItemOperation);
        ToggleVersionImportantCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(ToggleVersionImportantCommandAsync, CanExecuteItemOperation);
        CreateBranchFromVersionCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(CreateBranchFromVersionCommandAsync, CanExecuteItemOperation);
        UploadVersionCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(UploadVersionCommandAsync, CanExecuteItemOperation);
        DownloadVersionCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(DownloadVersionCommandAsync, CanExecuteItemOperation);
        ManageOfflineVersionCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(ManageOfflineVersionCommandAsync, CanExecuteItemOperation);
        SetOfflineSourceCommand = new AsyncRelayCommand(SetOfflineSourceCommandAsync, () => CanExecuteOperation() && CanUsePerSourceActions);
        ReleaseOfflineCacheCommand = new AsyncRelayCommand(ReleaseOfflineCacheCommandAsync, () => CanExecuteOperation() && _currentConfig is not null);
        ShareProjectCommand = new AsyncRelayCommand(ShareProjectCommandAsync, () => CanExecuteOperation() && _currentConfig is not null);
        RestoreVersionCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(RestoreVersionCommandAsync, CanExecuteItemOperation);
        ExportVersionCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>((item, token) => item is null ? Task.CompletedTask
            : ExecuteOperationAsync("version export", ct => ExportVersionCoreAsync(item, ct), token), CanExecuteItemOperation);
        DeleteVersionCommand = new AsyncRelayCommand<NativeHistoryVersionViewItem>(DeleteVersionCommandAsync, CanExecuteItemOperation);
        CancelOperationCommand = new RelayCommand(CancelCurrentOperationCommands, () => IsOperationBusy);

        EditRunCommentCommand = new AsyncRelayCommand<BackupRunViewItem>(EditRunCommentCommandAsync, CanExecuteItemOperation);
        ToggleRunImportantCommand = new AsyncRelayCommand<BackupRunViewItem>(ToggleRunImportantCommandAsync, CanExecuteItemOperation);
        CreateBranchFromRunSourceCommand = new AsyncRelayCommand<BackupRunSourceViewItem>(CreateBranchFromRunSourceCommandAsync, CanExecuteItemOperation);
        RestoreRunSourceCommand = new AsyncRelayCommand<BackupRunSourceViewItem>((item, token) => item is null ? Task.CompletedTask
            : ExecuteOperationAsync("run source restore", ct => RestoreRunSourceCoreAsync(item, ct), token), CanExecuteItemOperation);
        ShowRunSourceHistoryCommand = new AsyncRelayCommand<BackupRunSourceViewItem>(ShowRunSourceHistoryAsync, CanExecuteItemOperation);
        RestoreRunCommand = new AsyncRelayCommand<BackupRunViewItem>(RestoreRunCommandAsync, CanExecuteItemOperation);
        DeleteRunCommand = new AsyncRelayCommand<BackupRunViewItem>(DeleteRunCommandAsync, CanExecuteItemOperation);

        MergeBranchCommand = new AsyncRelayCommand(MergeBranchCommandAsync, () => CanExecuteOperation() && CanUsePerSourceActions);
        CompareWorkingStateCommand = new AsyncRelayCommand(CompareWorkingStateAsync, () => CanExecuteOperation() && CanUsePerSourceActions);
        CheckoutBranchCommand = new AsyncRelayCommand(CheckoutBranchCommandAsync, () => CanExecuteOperation() && CanStartCheckoutSelectedBranch);
        PreserveWorkingStateCommand = new AsyncRelayCommand(PreserveWorkingStateCommandAsync, () => CanExecuteOperation() && CanUsePerSourceActions);
        ReceiveHandoffCommand = new AsyncRelayCommand(ReceiveHandoffCommandAsync,
            () => CanExecuteOperation() && CanUsePerSourceActions && CanUseCloudHistoryActions);
        ReconcileBranchCommand = new AsyncRelayCommand(ReconcileBranchCommandAsync, () => CanExecuteOperation() && CanReconcileSelectedBranch);
        RenameBranchCommand = new AsyncRelayCommand(RenameBranchCommandAsync, () => CanExecuteOperation() && CanRenameSelectedBranch);
        DeleteBranchCommand = new AsyncRelayCommand(DeleteBranchCommandAsync, () => CanExecuteOperation() && CanDeleteSelectedBranch);
        ManageSafetySnapshotsCommand = new AsyncRelayCommand(ManageSafetySnapshotsCommandAsync, CanExecuteOperation);
        ClearMissingCommand = new AsyncRelayCommand(ClearMissingCommandAsync, () => CanExecuteOperation() && HasMissing);
        ScanRecoverCommand = new AsyncRelayCommand(ScanRecoverCommandAsync, () => CanExecuteOperation() && CanUsePerSourceActions);
    }

    internal sealed record HistorySelectionRequest(
        BackupConfig Config,
        ManagedFolder? Folder,
        bool RefreshHistory,
        bool PersistSelection);

    internal IAsyncRelayCommand<HistorySelectionRequest> ChangeSelectionCommand { get; }
    internal IAsyncRelayCommand<HistoryViewMode> ChangeViewModeCommand { get; }
    public IAsyncRelayCommand RetryCommand { get; }
    public IRelayCommand<NativeHistoryVersionViewItem> ViewVersionCommand { get; }
    public IRelayCommand<NativeHistoryVersionViewItem> PreviewWorldCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> EditVersionCommentCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> ToggleVersionImportantCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> CreateBranchFromVersionCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> UploadVersionCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> DownloadVersionCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> ManageOfflineVersionCommand { get; }
    public IAsyncRelayCommand SetOfflineSourceCommand { get; }
    public IAsyncRelayCommand ReleaseOfflineCacheCommand { get; }
    public IAsyncRelayCommand ShareProjectCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> RestoreVersionCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> ExportVersionCommand { get; }
    public IAsyncRelayCommand<NativeHistoryVersionViewItem> DeleteVersionCommand { get; }
    public IRelayCommand CancelOperationCommand { get; }
    public IAsyncRelayCommand<BackupRunViewItem> EditRunCommentCommand { get; }
    public IAsyncRelayCommand<BackupRunViewItem> ToggleRunImportantCommand { get; }
    public IAsyncRelayCommand<BackupRunSourceViewItem> CreateBranchFromRunSourceCommand { get; }
    public IAsyncRelayCommand<BackupRunSourceViewItem> RestoreRunSourceCommand { get; }
    public IAsyncRelayCommand<BackupRunSourceViewItem> ShowRunSourceHistoryCommand { get; }
    public IAsyncRelayCommand<BackupRunViewItem> RestoreRunCommand { get; }
    public IAsyncRelayCommand<BackupRunViewItem> DeleteRunCommand { get; }
    public IAsyncRelayCommand MergeBranchCommand { get; }
    public IAsyncRelayCommand CheckoutBranchCommand { get; }
    public IAsyncRelayCommand CompareWorkingStateCommand { get; }
    public IAsyncRelayCommand ReconcileBranchCommand { get; }
    public IAsyncRelayCommand RenameBranchCommand { get; }
    public IAsyncRelayCommand DeleteBranchCommand { get; }
    public IAsyncRelayCommand ManageSafetySnapshotsCommand { get; }
    public IAsyncRelayCommand ClearMissingCommand { get; }
    public IAsyncRelayCommand ScanRecoverCommand { get; }

    public bool IsOperationBusy => Volatile.Read(ref _operationBusy) != 0;

    private bool CanExecuteOperation() => !IsOperationBusy;

    private bool CanExecuteItemOperation<T>(T? item) where T : class
        => item is not null && CanExecuteOperation();

    private async Task ChangeSelectionCommandAsync(
        HistorySelectionRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return;
        }

        CancelCurrentOperationCommands();
        try
        {
            await SetCurrentSelectionAsync(
                request.Config,
                request.Folder,
                request.RefreshHistory,
                request.PersistSelection,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportLoadFailure(ex);
            LogService.LogError("Could not load project history.", nameof(HistoryPageViewModel), ex);
        }
    }

    private async Task ChangeViewModeCommandAsync(HistoryViewMode mode, CancellationToken cancellationToken)
    {
        try
        {
            await SetHistoryViewModeAsync(mode, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportOperationFailure("view mode", ex);
        }
    }

    private async Task RetryCommandAsync(CancellationToken cancellationToken)
        => await ExecuteOperationAsync(
            "retry",
            RefreshCurrentHistoryAsync,
            cancellationToken);

    private void PreviewWorld(NativeHistoryVersionViewItem? item)
    {
        if (item is null || _currentConfig is not { } config || !item.CanPreviewWorld) return;
        var folder = config.SourceFolders.FirstOrDefault(f => Guid.TryParse(f.Id, out var id) && id == item.SourceId.Value);
        if (folder is null || !Services.Plugins.V3.PluginV3SpatialPreview.CanPreview(config)) return;
        NavigationService.NavigateTo("SpatialPreview", new SpatialPreviewNavigationParameter(config.Id, item.SourceId.Value)
            { VersionId = item.VersionId.Value });
    }

    public void CompareWorld(NativeHistoryVersionViewItem? item)
    {
        if (item is null || _currentConfig is not { } config || !item.CanPreviewWorld || !CanExecuteItemOperation(item)) return;
        NavigationService.NavigateTo("SpatialWorkspace", new SpatialWorkspaceNavigationParameter(config.Id, item.SourceId.Value, SpatialWorkspaceMode.Compare) { VersionId = item.VersionId.Value });
    }

    public void CompareVersions(NativeHistoryVersionViewItem? item, bool withParent)
    {
        if (_currentConfig is not { } config || item is null || !item.CanCompareVersion) return;
        NavigationService.NavigateTo("HistoryComparison", new HistoryComparisonNavigation(config.Id, item.SourceId,
            item.VersionId, item.ParentVersionIds, withParent, Branches.ToDictionary(b => b.BranchId, b => b.DisplayName)));
    }

    private void ViewVersion(NativeHistoryVersionViewItem? item)
    {
        if (item is null || TryRevealBackupFile(item, out var errorMessage))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            _interactions.Notify(HistoryNotificationKind.Warning, errorMessage);
        }
    }

    private Task EditVersionCommentCommandAsync(
        NativeHistoryVersionViewItem? item,
        CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "version comment",
                async token =>
                {
                    _ = await _interactionController.RequestTextAndExecuteAsync(
                        I18n.GetString("History_EditComment_Title"),
                        I18n.GetString("History_EditComment_Placeholder"),
                        item.Comment,
                        (comment, operationToken) => UpdateCommentAsync(item, comment, operationToken),
                        I18n.GetString("Common_Failed"),
                        token);
                },
                cancellationToken);

    private Task ToggleVersionImportantCommandAsync(
        NativeHistoryVersionViewItem? item,
        CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "version pin",
                async token => _ = await ToggleImportantAsync(item, token),
                cancellationToken);

    private Task CreateBranchFromVersionCommandAsync(
        NativeHistoryVersionViewItem? item,
        CancellationToken cancellationToken)
        => item?.BranchableCheckpointId is not { } checkpointId
            ? Task.CompletedTask
            : CreateBranchFromCheckpointCommandAsync(checkpointId, cancellationToken);

    private Task CreateBranchFromRunSourceCommandAsync(
        BackupRunSourceViewItem? item,
        CancellationToken cancellationToken)
        => item?.CheckpointId is not { } checkpointId
            ? Task.CompletedTask
            : CreateBranchFromCheckpointCommandAsync(checkpointId, cancellationToken);

    private Task CreateBranchFromCheckpointCommandAsync(
        CheckpointId checkpointId,
        CancellationToken cancellationToken)
        => ExecuteOperationAsync(
            "branch create",
            async token =>
            {
                var created = await _interactionController.RequestTextAndExecuteAsync(
                    I18n.GetString("History_Branch_CreateFromHereTitle"),
                    I18n.GetString("History_Branch_CreateFromHereTitle"),
                    string.Empty,
                    (name, _) => CreateBranchAsync(checkpointId, name),
                    I18n.GetString("History_Branch_NoCheckpoint"),
                    token,
                    allowEmpty: false);
                if (created)
                {
                    await RefreshCurrentHistoryAsync(token);
                }
            },
            cancellationToken);

    private Task RenameBranchCommandAsync(CancellationToken cancellationToken)
    {
        var branch = SelectedBranch;
        return branch is null || !branch.CanRename
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "branch rename",
                async token =>
                {
                    var renamed = await _interactionController.RequestTextAndExecuteAsync(
                        I18n.GetString("History_Branch_RenameTitle"),
                        I18n.GetString("History_Branch_RenameTitle"),
                        branch.Name,
                        (name, _) => RenameBranchAsync(branch, name),
                        I18n.GetString("Common_Failed"),
                        token,
                        allowEmpty: false);
                    if (renamed)
                    {
                        await RefreshCurrentHistoryAsync(token);
                    }
                },
                cancellationToken);
    }

    private Task DeleteBranchCommandAsync(CancellationToken cancellationToken)
    {
        var branch = SelectedBranch;
        return branch is null || !branch.CanDelete
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "branch delete",
                async token =>
                {
                    if (await DeleteBranchAsync(branch))
                    {
                        await RefreshCurrentHistoryAsync(token);
                    }
                },
                cancellationToken);
    }

    private Task MergeBranchCommandAsync(CancellationToken cancellationToken)
    {
        OpenMergeWorkspace();
        return Task.CompletedTask;
    }

    private Task CheckoutBranchCommandAsync(CancellationToken cancellationToken)
    {
        var branch = SelectedBranch;
        return branch is null || !branch.CanStartCheckout
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "branch checkout",
                token => CheckoutBranchCoreAsync(branch, token),
                cancellationToken);
    }

    private async Task CheckoutBranchCoreAsync(BranchViewItem branch, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = await PlanCheckoutBranchTipAsync(branch);
            if (plan is null)
            {
                return;
            }

            switch (plan.Readiness)
            {
                case HistoryCheckoutReadiness.Ready:
                case HistoryCheckoutReadiness.ProtectionRequired:
                    var targetName = plan.Update?.Name ?? branch.Name;
                    var review = new List<HistoryReviewField>
                    {
                        new(I18n.GetString("History_Checkout_Project"), _currentConfig?.Name ?? string.Empty),
                        new(I18n.GetString("History_Checkout_CurrentBranch"), Branches.FirstOrDefault(b => b.IsActive)?.Name ?? I18n.GetString("History_Branch_CurrentNotEstablished")),
                        new(I18n.GetString("History_Checkout_TargetBranch"), targetName)
                    };
                    var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(_currentConfig!, cancellationToken);
                    var versions = await runtime.Query.GetAllVersionsAsync(cancellationToken);
                    var labels = await HistoryVersionLabels.ReadAsync(runtime, versions, cancellationToken);
                    foreach (var source in plan.Sources)
                    {
                        if (source.Binding is not { } binding) continue;
                        review.Add(new(I18n.GetString(source.Action == HistoryCheckoutSourceAction.Restore
                            ? "History_Checkout_RestoreDirectory" : "History_Checkout_PreserveDirectory"), binding.TargetDirectory));
                        if (source.Action == HistoryCheckoutSourceAction.Restore && source.VersionId is { } version)
                            {
                            review.Add(new(I18n.GetString("History_Checkout_TargetVersion"), labels.GetValueOrDefault(version, version.ToString())));
                            review.Add(new(I18n.GetString("HistoryVersion_Identity"), version.ToString(), InDetails: true));
                        }
                    }
                    var decision = await _interactions.ChooseAsync(new HistoryChoiceRequest(
                        I18n.GetString("History_Branch_CheckoutTitle"),
                        I18n.Format(plan.RequiresProtection ? "History_Branch_CheckoutProtectionContent" : "History_Branch_CheckoutContent",
                            _currentConfig?.Name ?? string.Empty, targetName), [],
                        I18n.GetString(plan.RequiresProtection ? "History_Branch_CheckoutProtectedPrimary" : "History_Branch_CheckoutPrimary"),
                        null, IsDestructive: true, Fields: review), cancellationToken);
                    if (decision.Outcome != HistoryInteractionOutcome.Primary)
                    {
                        return;
                    }
                    var restore = await CheckoutBranchTipAsync(branch);
                    if (restore?.Succeeded == true)
                    {
                        await RefreshCurrentHistoryAsync(cancellationToken);
                        return;
                    }
                    if (restore?.CheckoutPlan is { Readiness: HistoryCheckoutReadiness.WorkingStatePreservationRequired } preservation)
                    {
                        await OfferWorkingStatePreservationAsync(preservation, cancellationToken);
                        return;
                    }
                    ShowInteractionWarning(restore?.Diagnostic ?? plan.Diagnostic);
                    return;

                case HistoryCheckoutReadiness.PreparationRequired:
                    if (!await _interactions.ConfirmAsync(
                            I18n.GetString("History_Checkout_PrepareTitle"),
                            I18n.GetString("History_Checkout_PrepareContent"),
                            I18n.GetString("History_Checkout_PreparePrimary"),
                            true,
                            cancellationToken))
                    {
                        return;
                    }
                    var prepared = await PrepareCheckoutBranchTipAsync(branch);
                    if (prepared?.Readiness is not (HistoryCheckoutReadiness.Ready
                        or HistoryCheckoutReadiness.ProtectionRequired))
                    {
                        ShowInteractionWarning(prepared?.Diagnostic);
                        return;
                    }
                    continue;

                case HistoryCheckoutReadiness.ConfigurationMappingRequired:
                    if (!await RepairMissingSourcesCommandAsync(plan, cancellationToken))
                    {
                        return;
                    }
                    continue;

                case HistoryCheckoutReadiness.ConfigurationBoundaryChangeRequired:
                    if (!await RepairFirstBoundaryCommandAsync(plan, cancellationToken))
                    {
                        return;
                    }
                    continue;

                case HistoryCheckoutReadiness.StalePlan:
                    continue;

                default:
                    ShowInteractionWarning(plan.Diagnostic);
                    return;
            }
        }

        ShowInteractionWarning(I18n.GetString("History_CheckoutReadiness_StalePlan"));
    }

    private async Task<bool> RepairMissingSourcesCommandAsync(
        HistoryCheckoutPlan plan,
        CancellationToken cancellationToken)
    {
        foreach (var missing in plan.MissingHistoricalSources)
        {
            var expectedRevision = CurrentConfigRevision;
            if (expectedRevision is null)
            {
                return false;
            }

            var path = await _interactions.RequestTextAsync(
                I18n.GetString("History_Checkout_MissingSourceTitle"),
                I18n.Format(
                    "History_Checkout_MissingSourceDescription",
                    missing.Descriptor.DisplayName,
                    missing.SuggestedPath),
                missing.SuggestedPath,
                cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var result = await RepairMissingSourceAsync(missing, path.Trim(), expectedRevision, cancellationToken);
            if (!_isActive || cancellationToken.IsCancellationRequested) return false;
            if (!result.Succeeded)
            {
                ShowInteractionWarning(result.Diagnostic);
                return false;
            }
        }

        await RefreshCurrentHistoryAsync(cancellationToken);
        return true;
    }

    private async Task<bool> RepairFirstBoundaryCommandAsync(
        HistoryCheckoutPlan plan,
        CancellationToken cancellationToken)
    {
        var mismatch = plan.BoundaryMismatches.FirstOrDefault();
        var expectedRevision = CurrentConfigRevision;
        if (mismatch is null || expectedRevision is null)
        {
            return false;
        }

        var confirmed = await _interactions.ConfirmAsync(
            I18n.GetString("History_Checkout_BoundaryTitle"),
            I18n.Format(
                "History_Checkout_BoundaryDescription",
                _currentConfig?.SourceFolders.FirstOrDefault(folder => Guid.TryParse(folder.Id, out var source) && source == mismatch.SourceId.Value)?.DisplayName ?? I18n.GetString("History_SourceUnavailable"),
                FormatBoundary(mismatch.CurrentBoundary),
                FormatBoundary(mismatch.HistoricalBoundary)),
            I18n.GetString("History_Checkout_RepairBoundaryPrimary"),
            true,
            cancellationToken);
        if (!confirmed)
        {
            return false;
        }

        var result = await RepairHistoricalBoundaryAsync(mismatch, expectedRevision, cancellationToken);
        if (!_isActive || cancellationToken.IsCancellationRequested) return false;
        if (!result.Succeeded)
        {
            ShowInteractionWarning(result.Diagnostic);
            return false;
        }

        await RefreshCurrentHistoryAsync(cancellationToken);
        return true;
    }

    private Task ReconcileBranchCommandAsync(CancellationToken cancellationToken)
    {
        var branch = SelectedBranch;
        return branch is null || !branch.CanReconcile
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "branch reconcile",
                async token =>
                {
                    var result = await _interactions.ChooseAsync(
                        new HistoryChoiceRequest(
                            I18n.GetString("History_Branch_SelectTipTitle"),
                            I18n.GetString("History_Branch_PreserveTips"),
                            branch.Tips
                                .Select(tip => new HistoryChoiceOption(tip.UpdateId.ToString(), I18n.Format("History_BranchTipName", tip.Name, UserDisplayFormatter.LongDateTime(tip.CreatedAtUtc.ToLocalTime()))))
                                .ToArray(),
                            I18n.GetString("Common_Ok")),
                        token);
                    if (result.Outcome != HistoryInteractionOutcome.Primary
                        || result.Value is null
                        || !Guid.TryParse(result.Value, out var updateId))
                    {
                        return;
                    }

                    try
                    {
                        if (await ReconcileBranchAsync(branch, new BranchUpdateId(updateId)))
                        {
                            await RefreshCurrentHistoryAsync(token);
                        }
                    }
                    catch (HistoryBranchCommandException ex)
                    {
                        ShowInteractionWarning(ex.Message);
                        await RefreshCurrentHistoryAsync(token);
                    }
                },
                cancellationToken);
    }

    private Task EditRunCommentCommandAsync(BackupRunViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "run comment",
                async token =>
                {
                    _ = await _interactionController.RequestTextAndExecuteAsync(
                        I18n.GetString("History_EditComment_Title"),
                        I18n.GetString("History_EditComment_Placeholder"),
                        item.Comment,
                        (comment, operationToken) => UpdateRunCommentAsync(item, comment, operationToken),
                        I18n.GetString("Common_Failed"),
                        token);
                },
                cancellationToken);

    private Task ToggleRunImportantCommandAsync(BackupRunViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "run pin",
                async token => _ = await ToggleRunImportantAsync(item, token),
                cancellationToken);

    private Task RestoreVersionCommandAsync(NativeHistoryVersionViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync("version restore", token => RestoreVersionCoreAsync(item, token), cancellationToken);

    private async Task ExportVersionCoreAsync(NativeHistoryVersionViewItem item, CancellationToken token)
    {
        var config = _currentConfig;
        var folder = _currentFolder;
        if (config is null || folder is null) return;
        await ExportVersionAtNewLocationAsync(config, folder, item.VersionId, item.AutomationIdentity,
            item.DateDisplay + " " + item.TimeDisplay, item.Comment, item.IsPartialBackup, token);
    }

    private async Task ExportVersionAtNewLocationAsync(BackupConfig config, ManagedFolder folder, VersionId version,
        string identity, string versionDisplay, string comment, bool partial, CancellationToken token)
    {
        if (!await VerifyPasswordIfRequiredAsync(config, token)) return;
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token);
        var assessment = await NativeHistoryApplicationService.PreviewExportAsync(config, version, token);
        if (assessment.Selected is not { } selected)
        {
            _interactions.Notify(HistoryNotificationKind.Warning, GetReadinessMessage(assessment.Readiness));
            return;
        }
        using var held = await runtime.Offline.HoldAsync(selected.RepresentationId, token);
        if (assessment.Readiness == HistoryReadiness.PreparationRequired)
        {
            var plan = await CloudSyncService.CreateOfflineCopyService(config, runtime).PreviewAsync(version, token, selected.RepresentationId);
            if (plan is null)
            {
                _interactions.Notify(HistoryNotificationKind.Warning, I18n.GetString("HistoryOffline_Unavailable"));
                return;
            }
            var text = I18n.Format("HistoryOffline_Preview", identity, plan.Closure.Length, plan.Missing.Length,
                plan.EstimatedBytes is { } bytes ? OfflineBytes(bytes) : I18n.GetString("HistoryOffline_UnknownSize"));
            if (!await _interactions.ConfirmAsync(I18n.GetString("HistoryShare_VersionTitle"), text, I18n.GetString("Common_Confirm"), cancellationToken: token)) return;
            var status = await CloudSyncService.PrepareOfflineVersionAsync(config, runtime, plan, persistPin: null, token);
            if (status != HistoryOfflineStatus.Ready)
            { _interactions.Notify(HistoryNotificationKind.Warning, OfflineStatusText(status)); return; }
        }
        else if (assessment.Readiness != HistoryReadiness.Ready)
        {
            _interactions.Notify(HistoryNotificationKind.Warning, GetReadinessMessage(assessment.Readiness));
            return;
        }
        var parent = await _interactions.PickFolderAsync(token);
        if (string.IsNullOrWhiteSpace(parent)) return;
        var destination = System.IO.Path.Combine(parent, "FolderRewind-restored-" + Guid.NewGuid().ToString("N"));
        var choice = await _interactions.ChooseAsync(new HistoryChoiceRequest(
            I18n.GetString("HistoryShare_VersionTitle"),
            partial ? I18n.GetString("Export_PartialNotice") : I18n.GetString("Restore_NewLocationHelp"), [],
            I18n.GetString("Common_Confirm"), Fields: ReviewFields(folder.DisplayName, versionDisplay, comment, destination)), token);
        if (choice.Outcome != HistoryInteractionOutcome.Primary) return;
        SetOperationStatus("Restore_Progress");
        token.ThrowIfCancellationRequested();
        await NativeHistoryApplicationService.ExportVersionAsync(config, folder, version, destination, token, selected.RepresentationId);
        _interactions.Notify(HistoryNotificationKind.Success, I18n.Format("Export_Completed", destination));
    }

    private async Task RestoreVersionCoreAsync(
        NativeHistoryVersionViewItem item,
        CancellationToken cancellationToken)
    {
        var config = _currentConfig;
        var folder = _currentFolder;
        if (config is null || folder is null
            || !await VerifyPasswordIfRequiredAsync(config, cancellationToken))
        {
            return;
        }

        var preview = await NativeHistoryApplicationService.PreviewVersionRestoreAsync(config, folder, item.VersionId, cancellationToken);
        var prepareCloud = preview.Assessment.Readiness == HistoryReadiness.PreparationRequired
            && NativeHistoryApplicationService.CanDownloadBeforeRestore(config);
        if ((!prepareCloud && preview.Assessment.Readiness != HistoryReadiness.Ready) || preview.Assessment.Selected is null)
        {
            _interactions.Notify(HistoryNotificationKind.Warning, GetReadinessMessage(preview.Assessment.Readiness));
            return;
        }
        var boundary = preview.Version.EffectiveSourceBoundary;
        var currentBoundary = EffectiveSourceBoundaryFactory.Create(folder.Path, folder.SourceScope, config.Filters);
        var risk = I18n.GetString(config.Archive.BackupBeforeRestore ? "Restore_SafetyEnabled" : "Restore_SafetyDisabled");
        if (boundary.Fingerprint != currentBoundary.Fingerprint) risk += "\n" + I18n.GetString("Restore_BoundaryDifference");
        if (prepareCloud) risk += "\n" + I18n.GetString("Restore_CloudDownloadConfirmation");
        var fields = ReviewFields(folder.DisplayName, item.DateDisplay + " " + item.TimeDisplay, item.Comment, folder.Path).ToList();
        var restrictedLegacy = preview.Version.BoundaryConfidence == HistoricalBoundaryConfidence.Unknown;
        fields.Add(new(I18n.GetString("Restore_FieldScope"), restrictedLegacy
            ? I18n.GetString("LegacyMigration_BoundaryUnknown") : FormatBoundary(boundary)));
        if (restrictedLegacy) risk += "\n" + I18n.GetString("LegacyMigration_Boundary");
        var mode = await ChooseRestoreModeAsync(item.IsPartialBackup || restrictedLegacy, false, risk, cancellationToken, fields);
        if (mode is null)
        {
            return;
        }

        SetOperationStatus("Restore_Progress");
        if (NotificationOperationScope.Current is { } notification)
            notification.Target = notification.Target with { ConfigId = config.Id, FolderId = folder.Id, VersionId = item.VersionId.ToString() };
        HistoryRestoreResult result;
        try
        {
            result = await NativeHistoryApplicationService.RestoreVersionWithCloudAsync(
                config, folder, item.VersionId, mode.Value, cancellationToken, preview.ConfigSignature);
        }
        catch (NativeHistoryApplicationService.RestorePreflightException failure)
        {
            _interactions.NotifyRestoreCompleted(folder.DisplayName, false, NormalizeDiagnostic(failure.Message));
            return;
        }
        _interactions.NotifyRestoreCompleted(
            folder.DisplayName,
            result?.Succeeded == true,
            result?.Succeeded == true ? RestoreWarningDetail(result) : NormalizeDiagnostic(result?.Diagnostic));
    }

    private Task RestoreRunCommandAsync(BackupRunViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync("run restore", token => RestoreRunCoreAsync(item, token), cancellationToken);

    private async Task RestoreRunCoreAsync(BackupRunViewItem item, CancellationToken cancellationToken)
    {
        var config = _currentConfig;
        if (config is null || !await VerifyPasswordIfRequiredAsync(config, cancellationToken))
        {
            return;
        }

        var options = await NativeHistoryApplicationService.GetRunRestoreOptionsAsync(config, item.RunId, cancellationToken);
        var selected = await _interactions.SelectManyAsync(I18n.GetString("History_Run_SelectRestoreSources"),
            I18n.GetString("History_Run_SelectRestoreSourcesHint"), options.Select(option => new HistorySelectionOption(
                option.SourceId.ToString(), I18n.Format("History_Run_RestoreSourceReview", option.Name,
                    option.VersionId?.ToString()[..8] ?? "—", option.BranchName, option.Diagnostic), option.CanRestore)).ToArray(), cancellationToken);
        if (selected is null || selected.Count == 0) return;
        var selectedIds = selected.Select(SourceId.Parse).ToHashSet();
        var mode = await ChooseRestoreModeAsync(options.Any(option => selectedIds.Contains(option.SourceId) && option.IsPartial),
            isRun: true, I18n.GetString(config.Archive.BackupBeforeRestore ? "Restore_SafetyEnabled" : "Restore_SafetyDisabled"),
            cancellationToken, ReviewFields(config.Name, item.DateDisplay + " " + item.TimeDisplay, item.Comment,
                string.Join("\n", config.SourceFolders.Where(folder => selectedIds.Contains(new SourceId(Guid.Parse(folder.Id)))).Select(folder => folder.Path))));
        if (mode is null) return;

        SetOperationStatus("Restore_Progress");
        if (NotificationOperationScope.Current is { } notification)
            notification.Target = notification.Target with { ConfigId = config.Id, FolderId = null, RunId = item.RunId.ToString() };
        var result = await NativeHistoryApplicationService.RestoreRunAsync(config, item.RunId,
            selectedIds.ToArray(), mode.Value, cancellationToken);
        _interactions.NotifyRestoreCompleted(config.Name, result.Succeeded, result.Succeeded ? RestoreWarningDetail(result) : NormalizeDiagnostic(result.Diagnostic));
        if (result.Succeeded) await RefreshCurrentHistoryAsync(cancellationToken);
    }

    private async Task RestoreRunSourceCoreAsync(BackupRunSourceViewItem item, CancellationToken token)
    {
        var config = _currentConfig;
        if (config is null || !item.CanRestore || !await VerifyPasswordIfRequiredAsync(config, token)) return;
        var folder = config.SourceFolders.FirstOrDefault(source => Guid.TryParse(source.Id, out var id) && id == item.SourceId.Value);
        if (folder is null || item.VersionId is not { } versionId)
        {
            ShowInteractionWarning(I18n.GetString("Restore_NotReady"));
            return;
        }

        var scope = await NativeHistoryApplicationService.GetRestoreCaptureScopeAsync(config, item.SourceId, versionId, token);
        if (scope is null)
        {
            ShowInteractionWarning(I18n.GetString("Restore_NotReady"));
            return;
        }

        var partial = scope == CaptureScope.PartialSource;
        var impact = I18n.GetString(partial ? "History_Restore_OverwriteImpact" : "History_Restore_CleanImpact");
        var safety = I18n.GetString(config.Archive.BackupBeforeRestore ? "Restore_SafetyEnabled" : "Restore_SafetyDisabled");
        if (!await _interactions.ConfirmAsync(I18n.GetString("History_Run_RestoreSource"),
            I18n.Format("History_Run_RestoreSourceConfirm", item.Name, item.VersionDisplay, item.BranchName, folder.Path, impact, safety),
            I18n.GetString(partial ? "Restore_Overwrite" : "History_RestoreConfirm_Primary"), true, token)) return;
        if (NotificationOperationScope.Current is { } notification)
            notification.Target = notification.Target with { ConfigId = config.Id, FolderId = item.SourceId.ToString(), RunId = item.RunId.ToString() };
        var result = await NativeHistoryApplicationService.RestoreRunAsync(config, item.RunId,
            [item.SourceId], BackupService.RestoreMode.Clean, token);
        _interactions.NotifyRestoreCompleted(item.Name, result.Succeeded, result.Succeeded ? RestoreWarningDetail(result) : NormalizeDiagnostic(result.Diagnostic));
        if (result.Succeeded) await RefreshCurrentHistoryAsync(token);
    }

    private async Task ShowRunSourceHistoryAsync(BackupRunSourceViewItem? item, CancellationToken token)
    {
        if (item is null || _currentConfig is not { } config) return;
        var folder = config.SourceFolders.FirstOrDefault(f => Guid.TryParse(f.Id, out var id) && id == item.SourceId.Value);
        if (folder is null) return;
        _viewMode = HistoryViewMode.PerSource;
        await ConfigService.UpdateAndSaveAsync((current, edit) =>
        {
            var settings = current.GlobalSettings;
            edit.Set(() => settings.LastHistoryViewMode, v => settings.LastHistoryViewMode = v, HistoryViewMode.PerSource);
        }, cancellationToken: token);
        NotifyViewModeChanged();
        await SetCurrentSelectionAsync(config, folder, true, true, token);
    }

    private async Task<BackupService.RestoreMode?> ChooseRestoreModeAsync(
        bool partial, bool isRun, string risk, CancellationToken cancellationToken,
        IReadOnlyList<HistoryReviewField>? fields = null)
    {
        var message = I18n.GetString(partial ? "Restore_PartialHelp" : "Restore_ModesHelp") + "\n\n" + risk;
        var result = await _interactions.ChooseAsync(new HistoryChoiceRequest(
            I18n.GetString(partial ? "History_PartialRestore_Title" : isRun ? "History_Run_RestoreTitle" : "History_RestoreConfirm_Title"),
            message, [], I18n.GetString(partial ? "Restore_Overwrite" : "History_RestoreConfirm_Primary"),
            partial ? null : I18n.GetString("Restore_Overwrite"), IsDestructive: true, Fields: fields), cancellationToken);
        return result.Outcome switch
        {
            HistoryInteractionOutcome.Primary => partial ? BackupService.RestoreMode.Overwrite : BackupService.RestoreMode.Clean,
            HistoryInteractionOutcome.Secondary => BackupService.RestoreMode.Overwrite,
            _ => null
        };
    }

    private static IReadOnlyList<HistoryReviewField> ReviewFields(string content, string time, string note, string target)
    {
        var fields = new List<HistoryReviewField> { new(I18n.GetString("Restore_FieldContent"), content), new(I18n.GetString("Restore_FieldTime"), time) };
        if (!string.IsNullOrWhiteSpace(note)) fields.Add(new(I18n.GetString("Restore_FieldNote"), note));
        fields.Add(new(I18n.GetString("Restore_FieldTarget"), target));
        return fields;
    }

    private static string GetReadinessMessage(HistoryReadiness readiness) => I18n.GetString(readiness switch
    {
        HistoryReadiness.PreparationRequired => "History_NativeReadiness_PreparationRequired",
        _ => "Restore_NotReady"
    });

    private string _operationStatus = string.Empty;
    public string OperationStatus => _operationStatus;
    private void SetOperationStatus(string key) { _operationStatus = I18n.GetString(key); OnPropertyChanged(nameof(OperationStatus)); }

    private async Task<bool> VerifyPasswordIfRequiredAsync(
        BackupConfig config,
        CancellationToken cancellationToken)
    {
        if (!config.IsEncrypted)
        {
            return true;
        }

        var password = await _interactions.RequestTextAsync(
            I18n.GetString("Encryption_RestorePasswordTitle"),
            I18n.GetString("Encryption_EnterPasswordPlaceholder"),
            isPassword: true,
            cancellationToken: cancellationToken);
        if (password is not null && (EncryptionService.VerifyPassword(config.Id, password)
            || await BackupPasswordPreparationService.VerifyAndStoreAsync(ConfigSnapshotMapper.Copy(config), password, cancellationToken)))
        {
            return true;
        }

        if (password is not null)
        {
            _interactions.Notify(HistoryNotificationKind.Error, I18n.GetString("Encryption_WrongPasswordDesc"));
        }
        return false;
    }

    private Task DeleteRunCommandAsync(BackupRunViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "run delete",
                async token =>
                {
                    if (item.IsImportant && !await ConfirmDeleteImportantAsync(token))
                    {
                        return;
                    }

                    _ = await _interactionController.ConfirmAndExecuteAsync(
                        I18n.GetString("History_Run_DeleteTitle"),
                        I18n.GetString("History_Run_DeleteContent"),
                        I18n.GetString("History_Run_HideConfirmButton"),
                        _ => DeleteRunAsync(item),
                        I18n.GetString("History_Run_DeleteFailed"),
                        true,
                        token);
                },
                cancellationToken);

    private Task DeleteVersionCommandAsync(NativeHistoryVersionViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync("version delete", token => DeleteVersionCoreAsync(item, token), cancellationToken);

    private async Task DeleteVersionCoreAsync(
        NativeHistoryVersionViewItem item,
        CancellationToken cancellationToken)
    {
        if (item.IsImportant && !await ConfirmDeleteImportantAsync(cancellationToken))
        {
            return;
        }

        var localDeletionBlocker = item.HasLocalFile
            ? await GetLocalDeletionBlockerAsync(item)
            : null;
        var options = new List<HistoryChoiceOption>
        {
            new(((int)BackupDeleteMode.RecordOnly).ToString(CultureInfo.InvariantCulture),
                I18n.GetString("History_DeleteMode_RecordOnly"))
        };
        if (item.HasLocalFile && string.IsNullOrWhiteSpace(localDeletionBlocker))
        {
            options.Add(new(
                ((int)BackupDeleteMode.LocalArchiveOnly).ToString(CultureInfo.InvariantCulture),
                I18n.GetString("History_DeleteMode_LocalOnly")));
            options.Add(new(
                ((int)BackupDeleteMode.LocalArchiveAndRecord).ToString(CultureInfo.InvariantCulture),
                I18n.GetString("History_DeleteMode_LocalAndRecord")));
        }

        var choice = await _interactions.ChooseAsync(
            new HistoryChoiceRequest(
                I18n.GetString("History_DeleteConfirm_Title"),
                string.IsNullOrWhiteSpace(localDeletionBlocker)
                    ? I18n.Format("History_DeleteConfirm_Content", item.FileName)
                    : $"{I18n.Format("History_DeleteConfirm_Content", item.FileName)}\n\n{localDeletionBlocker}",
                options,
                I18n.GetString("History_Rewrite_Continue"),
                InitialValue: item.HasLocalFile && string.IsNullOrWhiteSpace(localDeletionBlocker)
                    ? ((int)BackupDeleteMode.LocalArchiveAndRecord).ToString(CultureInfo.InvariantCulture)
                    : ((int)BackupDeleteMode.RecordOnly).ToString(CultureInfo.InvariantCulture),
                IsDestructive: true),
            cancellationToken);
        if (choice.Outcome != HistoryInteractionOutcome.Primary
            || !int.TryParse(choice.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawMode)
            || !Enum.IsDefined(typeof(BackupDeleteMode), rawMode))
        {
            return;
        }

        var progress = new Progress<FolderRewind.History.Retention.HistoryChainRewriteProgress>(update =>
            SetOperationStatus(update.Stage switch
            {
                "analyze" => "History_Rewrite_Analyzing",
                "verify" => "History_Rewrite_Verifying",
                "ready" => "History_Rewrite_Ready",
                _ => "History_Rewrite_Preparing"
            }));
        var result = await DeleteVersionAsync(item, (BackupDeleteMode)rawMode,
            async (prepared, token) => await _interactions.ConfirmAsync(
                I18n.GetString("History_DeleteConfirm_Title"),
                prepared.IsNative ? I18n.Format("History_NativeDelete_Confirm", item.FileName) : I18n.Format("History_Rewrite_Confirm", item.FileName, prepared.RewrittenVersions,
                    (prepared.CreatedBytes / 1048576d).ToString("N2", CultureInfo.CurrentCulture),
                    (prepared.ReclaimedBytes / 1048576d).ToString("N2", CultureInfo.CurrentCulture),
                    (prepared.NetReleasedBytes / 1048576d).ToString("N2", CultureInfo.CurrentCulture)),
                I18n.GetString("Common_Ok"), true, token), progress, cancellationToken);
        if (result.Success && !string.IsNullOrWhiteSpace(result.Message))
            _interactions.Notify(HistoryNotificationKind.Warning, result.Message);
        if (!result.Success)
        {
            _interactions.Notify(
                HistoryNotificationKind.Error,
                string.IsNullOrWhiteSpace(result.Message)
                    ? I18n.GetString("BackupService_Task_Failed")
                    : result.Message);
            return;
        }

        await RefreshCurrentHistoryAsync(cancellationToken);
    }

    private Task UploadVersionCommandAsync(NativeHistoryVersionViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "cloud upload",
                async token =>
                {
                    token.ThrowIfCancellationRequested();
                    await PublishSelectedAsync(_currentConfig!, item.VersionId, token);
                },
                cancellationToken);

    private Task DownloadVersionCommandAsync(NativeHistoryVersionViewItem? item, CancellationToken cancellationToken)
        => item is null
            ? Task.CompletedTask
            : ExecuteOperationAsync(
                "cloud download",
                token => PrepareOfflineVersionCoreAsync(item, keep: false, token),
                cancellationToken);

    private Task ClearMissingCommandAsync(CancellationToken cancellationToken)
        => ExecuteOperationAsync(
            "clear missing",
            async token =>
            {
                var count = GetMissingCount();
                if (count <= 0)
                {
                    return;
                }

                var cleared = await _interactionController.ConfirmAndExecuteAsync(
                    I18n.GetString("History_ClearMissingConfirm_Title"),
                    I18n.GetString("History_ClearMissingConfirm_Content"),
                    I18n.GetString("History_ClearMissingConfirm_Primary"),
                    async _ => await ClearMissingEntriesAsync() >= 0,
                    I18n.GetString("Common_Failed"),
                    true,
                    token);
                if (cleared)
                {
                    await RefreshCurrentHistoryAsync(token);
                }
            },
            cancellationToken);

    private Task ScanRecoverCommandAsync(CancellationToken cancellationToken)
        => ExecuteOperationAsync(
            "scan recover",
            async token =>
            {
                if (_currentConfig is null || _currentFolder is null)
                {
                    _interactions.Notify(
                        HistoryNotificationKind.Warning,
                        I18n.GetString("History_ScanRecover_SelectFirst"));
                    return;
                }

                var path = await _interactions.PickFolderAsync(token);
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                var recovered = await ScanAndRecoverHistoryAsync(path);
                if (recovered > 0)
                {
                    _interactions.Notify(
                        HistoryNotificationKind.Success,
                        I18n.Format("History_ScanRecover_ResultSuccess", recovered));
                    await RefreshCurrentHistoryAsync(token);
                }
                else
                {
                    _interactions.Notify(
                        HistoryNotificationKind.Info,
                        I18n.GetString("History_ScanRecover_ResultNone"));
                }
            },
            cancellationToken);

    private Task ManageSafetySnapshotsCommandAsync(CancellationToken cancellationToken)
        => ExecuteOperationAsync(
            "safety snapshot",
            async token =>
            {
                var config = _currentConfig;
                if (config is null)
                {
                    return;
                }
                if (ActiveSafetySnapshots.Count == 0)
                {
                    _interactions.Notify(
                        HistoryNotificationKind.Info,
                        I18n.GetString("History_SafetySnapshot_None"));
                    return;
                }

                var result = await _interactions.ChooseAsync(
                    new HistoryChoiceRequest(
                        I18n.GetString("History_SafetySnapshot_Title"),
                        string.Empty,
                        ActiveSafetySnapshots
                            .Select(item => new HistoryChoiceOption(item.SnapshotId.ToString(), item.DisplayName))
                            .ToArray(),
                        I18n.GetString("History_SafetySnapshot_RestorePrimary"),
                        I18n.GetString("History_SafetySnapshot_ReleaseSecondary"),
                        IsDestructive: true),
                    token);
                var snapshot = ActiveSafetySnapshots.FirstOrDefault(
                    item => string.Equals(item.SnapshotId.ToString(), result.Value, StringComparison.Ordinal));
                if (snapshot is null)
                {
                    return;
                }

                if (result.Outcome == HistoryInteractionOutcome.Primary)
                {
                    if (!await VerifyPasswordIfRequiredAsync(config, token))
                    {
                        return;
                    }
                    var targets = await NativeHistoryApplicationService.GetSafetySnapshotRestoreTargetsAsync(config, snapshot.SnapshotId, token);
                    if (targets.Count == 0)
                    {
                        ShowInteractionWarning(I18n.GetString("Restore_NotReady"));
                        return;
                    }

                    if (!await _interactions.ConfirmAsync(I18n.GetString("History_SafetySnapshot_RestoreTitle"),
                        I18n.Format("History_SafetySnapshot_RestoreConfirm", snapshot.DisplayName, string.Join("\n", targets)),
                        I18n.GetString("History_RestoreConfirm_Primary"), true, token))
                    {
                        return;
                    }

                    var restore = await RestoreSafetySnapshotAsync(snapshot);
                    if (restore?.Succeeded != true)
                    {
                        ShowInteractionWarning(restore?.Diagnostic);
                        return;
                    }
                }
                else if (result.Outcome == HistoryInteractionOutcome.Secondary)
                {
                    if (!await _interactions.ConfirmAsync(I18n.GetString("History_SafetySnapshot_ReleaseTitle"),
                        I18n.Format("History_SafetySnapshot_ReleaseConfirm", snapshot.DisplayName),
                        I18n.GetString("History_SafetySnapshot_ReleaseConfirmButton"), true, token))
                    {
                        return;
                    }

                    if (!await ReleaseSafetySnapshotAsync(snapshot))
                    {
                        ShowInteractionWarning(I18n.GetString("History_SafetySnapshot_AlreadyReleased"));
                    }
                }
                else
                {
                    return;
                }

                await RefreshCurrentHistoryAsync(token);
            },
            cancellationToken);

    private Task<bool> ConfirmDeleteImportantAsync(CancellationToken cancellationToken)
        => _interactions.ConfirmAsync(
            I18n.GetString("History_DeleteImportant_Title"),
            I18n.GetString("History_DeleteImportant_Content"),
            I18n.GetString("History_DeleteImportant_Continue"),
            true,
            cancellationToken);

    private async Task ExecuteOperationAsync(
        string operationName,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _operationBusy, 1, 0) != 0)
        {
            return;
        }

        using var notificationOperation = new NotificationOperationScope(new(NotificationTargetKind.History,
            ConfigId: _currentConfig?.Id, FolderId: _currentFolder?.Id));
        var isRestore = operationName.Contains("restore", StringComparison.OrdinalIgnoreCase);

        SetOperationStatus("History_OperationProgress");
        NotifyCommandStateChanged();
        OnPropertyChanged(nameof(IsOperationBusy));
        try
        {
            ErrorMessage = string.Empty;
            await operation(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (isRestore && !notificationOperation.ResultReported)
                NotificationService.ShowInfoBar(new InAppNotificationRequest
                {
                    Title = I18n.GetString("NotificationUI_Result_Canceled"),
                    Content = new(NotificationOperationKind.Restore, NotificationTrigger.Manual, NotificationResultKind.Canceled,
                        _currentConfig?.Name ?? "", _currentFolder?.DisplayName ?? ""),
                    Message = I18n.GetString("NotificationCenter_Result_Canceled"), KeepInCenter = true,
                    Category = NotificationCategory.Cancellation,
                    Target = notificationOperation.Target, ResultKey = "canceled"
                });
        }
        catch (Exception ex)
        {
            ReportOperationFailure(operationName, ex);
            if (isRestore && !notificationOperation.ResultReported) NotificationService.ShowError(NormalizeDiagnostic(ex.Message));
        }
        finally
        {
            Interlocked.Exchange(ref _operationBusy, 0);
            OnPropertyChanged(nameof(IsOperationBusy));
            NotifyCommandStateChanged();
        }
    }

    private static string? RestoreWarningDetail(HistoryRestoreResult result)
        => result.Status == HistoryRestoreStatus.CommittedWithPostActionWarning
            ? NormalizeDiagnostic(result.PostActionDiagnostic ?? result.Diagnostic) : null;

    private void NotifyCommandStateChanged()
    {
        CancelOperationCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
        RepairWorkspaceCommand.NotifyCanExecuteChanged();
        RetryRecoveryCommand.NotifyCanExecuteChanged();
        EditVersionCommentCommand.NotifyCanExecuteChanged();
        ToggleVersionImportantCommand.NotifyCanExecuteChanged();
        CreateBranchFromVersionCommand.NotifyCanExecuteChanged();
        UploadVersionCommand.NotifyCanExecuteChanged();
        DownloadVersionCommand.NotifyCanExecuteChanged();
        ManageOfflineVersionCommand.NotifyCanExecuteChanged();
        SetOfflineSourceCommand.NotifyCanExecuteChanged();
        ReleaseOfflineCacheCommand.NotifyCanExecuteChanged();
        ShareProjectCommand.NotifyCanExecuteChanged();
        SendCurrentWorldHandoffCommand.NotifyCanExecuteChanged();
        SendMergedWorldHandoffCommand.NotifyCanExecuteChanged();
        WorldHandoffOutboxCommand.NotifyCanExecuteChanged();
        RestoreVersionCommand.NotifyCanExecuteChanged();
        ExportVersionCommand.NotifyCanExecuteChanged();
        PreviewWorldCommand.NotifyCanExecuteChanged();
        DeleteVersionCommand.NotifyCanExecuteChanged();
        EditRunCommentCommand.NotifyCanExecuteChanged();
        ToggleRunImportantCommand.NotifyCanExecuteChanged();
        CreateBranchFromRunSourceCommand.NotifyCanExecuteChanged();
        RestoreRunCommand.NotifyCanExecuteChanged();
        RestoreRunSourceCommand.NotifyCanExecuteChanged();
        ShowRunSourceHistoryCommand.NotifyCanExecuteChanged();
        DeleteRunCommand.NotifyCanExecuteChanged();
        MergeBranchCommand.NotifyCanExecuteChanged();
        CheckoutBranchCommand.NotifyCanExecuteChanged();
        PreserveWorkingStateCommand.NotifyCanExecuteChanged();
        ReceiveHandoffCommand.NotifyCanExecuteChanged();
        CompareWorkingStateCommand.NotifyCanExecuteChanged();
        ReconcileBranchCommand.NotifyCanExecuteChanged();
        RenameBranchCommand.NotifyCanExecuteChanged();
        DeleteBranchCommand.NotifyCanExecuteChanged();
        ManageSafetySnapshotsCommand.NotifyCanExecuteChanged();
        ClearMissingCommand.NotifyCanExecuteChanged();
        ScanRecoverCommand.NotifyCanExecuteChanged();
    }

    private void CancelHistoryCommands()
    {
        ChangeSelectionCommand.Cancel();
        ChangeViewModeCommand.Cancel();
        CancelCurrentOperationCommands();
    }

    private void CancelCurrentOperationCommands()
    {
        RetryCommand.Cancel();
        RepairWorkspaceCommand.Cancel();
        RetryRecoveryCommand.Cancel();
        EditVersionCommentCommand.Cancel();
        ToggleVersionImportantCommand.Cancel();
        CreateBranchFromVersionCommand.Cancel();
        UploadVersionCommand.Cancel();
        DownloadVersionCommand.Cancel();
        ManageOfflineVersionCommand.Cancel();
        SetOfflineSourceCommand.Cancel();
        ReleaseOfflineCacheCommand.Cancel();
        ShareProjectCommand.Cancel();
        SendCurrentWorldHandoffCommand.Cancel();
        SendMergedWorldHandoffCommand.Cancel();
        WorldHandoffOutboxCommand.Cancel();
        RestoreVersionCommand.Cancel();
        ExportVersionCommand.Cancel();
        DeleteVersionCommand.Cancel();
        EditRunCommentCommand.Cancel();
        ToggleRunImportantCommand.Cancel();
        CreateBranchFromRunSourceCommand.Cancel();
        RestoreRunCommand.Cancel();
        RestoreRunSourceCommand.Cancel();
        ShowRunSourceHistoryCommand.Cancel();
        DeleteRunCommand.Cancel();
        MergeBranchCommand.Cancel();
        CheckoutBranchCommand.Cancel();
        PreserveWorkingStateCommand.Cancel();
        ReceiveHandoffCommand.Cancel();
        CompareWorkingStateCommand.Cancel();
        CancelWorkingComparison();
        ReconcileBranchCommand.Cancel();
        RenameBranchCommand.Cancel();
        DeleteBranchCommand.Cancel();
        ManageSafetySnapshotsCommand.Cancel();
        ClearMissingCommand.Cancel();
        ScanRecoverCommand.Cancel();
    }

    private static string FormatBoundary(EffectiveSourceBoundarySnapshot boundary)
        => boundary.ScopeMode == EffectiveBoundaryScopeMode.All && boundary.Rules.IsEmpty
            ? I18n.GetString("Restore_ScopeAll")
            : I18n.Format("Restore_ScopeRules", boundary.ScopeRules.Length, boundary.Rules.Length);

    private void ShowInteractionWarning(string? diagnostic)
        => _interactions.Notify(
            HistoryNotificationKind.Warning,
            NormalizeDiagnostic(diagnostic));

    private static string NormalizeDiagnostic(string? diagnostic)
        => string.IsNullOrWhiteSpace(diagnostic)
            ? I18n.GetString("History_NativeAction_NotAvailable")
            : diagnostic;
}
