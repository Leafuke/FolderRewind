using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Legacy;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel : ViewModelBase
{
    private static readonly TimeSpan ChangeRefreshDebounce = TimeSpan.FromMilliseconds(200);
    private readonly List<NativeHistoryVersionViewItem> _allVersions = [];
    private readonly List<BackupRunViewItem> _allRuns = [];
    private readonly HashSet<VersionId> _deletingVersions = [];
    private readonly object _deleteSync = new();
    private readonly object _changeRefreshSync = new();
    private readonly LatestRequestCoordinator _selectionRequests = new();
    private readonly LatestRequestCoordinator _refreshRequests = new();
    private IDisposable? _changeSubscription;
    private CancellationTokenSource? _changeRefreshSource;
    private BackupConfig? _currentConfig;
    private ManagedFolder? _currentFolder;
    private bool _isEmpty = true;
    private bool _isLoading;
    private string _errorMessage = string.Empty;
    private string _loadErrorDetails = string.Empty;
    private HistoryLoadAction _loadErrorAction = HistoryLoadAction.Retry;
    private int _missingCount;
    private string _commentFilterText = string.Empty;
    private HistoryViewMode _viewMode = HistoryViewMode.PerSource;
    private BranchViewItem? _selectedBranch;
    private HistoryPresentationMode _presentationMode = HistoryPresentationMode.Normal;
    private readonly LatestRequestCoordinator _branchAssessmentRequests = new();
    private HistoryRuntime? _presentationRuntime;
    private long _presentationSequence = -1;
    private SourceId? _presentationSource;
    private HistoryPageCursor? _nextCursor;
    private int _filterGeneration;
    public bool HasMoreHistory => _nextCursor is not null;
    public bool CanLoadMore => HasMoreHistory && !IsLoading;
    private bool _refreshingBranches;
    private volatile bool _isActive;

    public BatchObservableCollection<NativeHistoryVersionViewItem> FilteredHistory { get; } = [];
    public BatchObservableCollection<BackupRunViewItem> FilteredRuns { get; } = [];
    public BatchObservableCollection<BranchViewItem> Branches { get; } = [];
    public bool ShowBranchTools => IsAdvancedHistory && !IsGroupedRunView;
    public bool IsAdvancedHistory => _presentationMode == HistoryPresentationMode.Advanced;
    public bool HasBranchDivergence => !IsAdvancedHistory && !IsGroupedRunView && Branches.Any(branch => branch.IsMultiTip);
    public bool IsAssessingBranch { get; private set; }

    public async Task SetPresentationModeAsync(HistoryPresentationMode mode, CancellationToken cancellationToken = default)
    {
        if (_presentationMode == mode) return;
        _presentationMode = mode;
        _branchAssessmentRequests.CancelCurrent();
        _sizeRequests.CancelCurrent();
        CancelWorkingComparison();
        if (!IsAdvancedHistory) SelectedBranch = Branches.FirstOrDefault(branch => branch.IsActive);
        OnPropertyChanged(nameof(IsAdvancedHistory));
        OnPropertyChanged(nameof(ShowBranchTools));
        OnPropertyChanged(nameof(HasBranchDivergence));
        foreach (var item in _allVersions) item.IsAdvanced = IsAdvancedHistory;
        foreach (var item in _allRuns) item.IsAdvanced = IsAdvancedHistory;
        ApplyFilter();
        if (IsAdvancedHistory) _ = AssessSelectedBranchAsync();
        await ConfigService.UpdateAndSaveAsync((config, edit) =>
        {
            var settings = config.GlobalSettings;
            edit.Set(() => settings.LastHistoryPresentationMode, v => settings.LastHistoryPresentationMode = v, mode);
        }, cancellationToken: cancellationToken);
    }
    public BatchObservableCollection<SafetySnapshotViewItem> ActiveSafetySnapshots { get; } = [];
    public IReadOnlyList<BackupConfig> Configs => ConfigService.CurrentConfig?.BackupConfigs
        .Where(c => c.StorageMode == BackupStorageMode.VersionHistory).ToArray() ?? [];
    private GlobalSettings? _observedSettings;
    private GlobalSettings? Settings => ConfigService.CurrentConfig?.GlobalSettings;
    public bool IsEmpty { get => _isEmpty; private set => SetProperty(ref _isEmpty, value); }
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value)) { OnPropertyChanged(nameof(ShowEmptyState)); OnPropertyChanged(nameof(CanLoadMore)); }
        }
    }
    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (!SetProperty(ref _errorMessage, value ?? string.Empty)) return;
            if (string.IsNullOrEmpty(value)) _loadErrorDetails = "";
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(ShowMigrationNotice));
            OnPropertyChanged(nameof(HasLoadErrorDetails));
            OnPropertyChanged(nameof(LoadErrorDetails));
            OnPropertyChanged(nameof(ShowEmptyState));
        }
    }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool ShowMigrationNotice => HasPendingMigration && !HasError;
    public string LoadErrorDetails => _loadErrorDetails;
    public bool HasLoadErrorDetails => HasError && _loadErrorDetails.Length > 0;
    public bool HasLoadErrorAction => _loadErrorAction != HistoryLoadAction.None;
    public string LoadErrorActionText => I18n.GetString(_loadErrorAction switch
    {
        HistoryLoadAction.ImportHistory => "HistoryLoad_ImportHistory",
        HistoryLoadAction.ContinueMigration => "MigrationWizard_Continue.Content",
        _ => "HistoryPage_Retry.Content"
    });
    public async Task ExecuteLoadErrorActionAsync()
    {
        if (_loadErrorAction == HistoryLoadAction.ContinueMigration) ContinueMigration();
        else if (_loadErrorAction == HistoryLoadAction.ImportHistory)
            NavigationService.NavigateTo("Migration", new MigrationWizardRequest(MigrationWizardMode.Import, DataMigrationScope.History, ConfigId: _currentConfig?.Id));
        else if (_loadErrorAction == HistoryLoadAction.Retry) await RetryCommand.ExecuteAsync(null);
    }
    private bool _awaitingHistoryImport;
    private MigrationHistoryStatus _migrationStatus;
    public bool HasPendingMigration => _migrationStatus != MigrationHistoryStatus.None;
    public string MigrationStatusMessage => I18n.GetString(_migrationStatus switch
    {
        MigrationHistoryStatus.AwaitingHistory => "Migration_AwaitingHistory",
        MigrationHistoryStatus.AwaitingRecovery => "MigrationWizard_HistoryPending",
        MigrationHistoryStatus.AwaitingPermissions => "MigrationWizard_HistoryPermissionPending",
        MigrationHistoryStatus.AwaitingCloudPermissions => "MigrationWizard_HistoryCloudPermissionPending",
        MigrationHistoryStatus.MissingArchives => "MigrationWizard_HistoryMissingArchives",
        _ => "MigrationWizard_NothingPending"
    });
    public string MigrationNoticeTitle => I18n.GetString(_migrationStatus switch
    {
        MigrationHistoryStatus.MissingArchives => "MigrationWizard_RepairArchives",
        MigrationHistoryStatus.AwaitingCloudPermissions => "MigrationWizard_CloudPermissionNoticeTitle",
        _ => "MigrationWizard_HistoryNotice.Title"
    });
    public string MigrationActionText => I18n.GetString(_migrationStatus == MigrationHistoryStatus.MissingArchives ? "MigrationWizard_RecheckArchives" : "MigrationWizard_Continue.Content");
    public void ContinueMigration() => NavigationService.NavigateTo("Migration", new MigrationWizardRequest(MigrationWizardMode.Continue, ConfigId: _currentConfig?.Id));
    private void OnMigrationWorkflowChanged() { if (_isActive) ScheduleChangeRefresh(); }
    private void ApplyMigrationStatus(MigrationHistoryStatus status)
    {
        _migrationStatus = status; IsAwaitingHistoryImport = status == MigrationHistoryStatus.AwaitingHistory;
        OnPropertyChanged(nameof(HasPendingMigration)); OnPropertyChanged(nameof(MigrationStatusMessage)); OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(MigrationNoticeTitle)); OnPropertyChanged(nameof(MigrationActionText));
        OnPropertyChanged(nameof(ShowMigrationNotice));
    }
    public bool IsAwaitingHistoryImport
    {
        get => _awaitingHistoryImport;
        private set { if (SetProperty(ref _awaitingHistoryImport, value)) OnPropertyChanged(nameof(HistoryLoadMessageTitle)); }
    }
    public string HistoryLoadMessageTitle => I18n.GetString(IsAwaitingHistoryImport ? "Migration_AwaitingHistoryTitle" : "HistoryPage_LoadError.Title");
    public bool ShowEmptyState => IsEmpty && !IsLoading && !HasError && !HasPendingMigration;
    private bool _hasHistoryInScope;
    public bool CanClearEmptySearch => _hasHistoryInScope && !string.IsNullOrWhiteSpace(CommentFilterText) && (IsGroupedRunView || _currentFolder is not null);
    public string EmptyHistoryMessage => !IsGroupedRunView && _currentFolder is null ? I18n.GetString("HistoryPage_EmptyState.Text")
        : CanClearEmptySearch ? I18n.Format("HistoryEmpty_NoMatch", (IsGroupedRunView ? _currentConfig?.Name : _currentFolder?.DisplayName) ?? "", CommentFilterText)
        : I18n.GetString("HistoryEmpty_NoVersions");
    private void NotifyEmptyHistory()
    {
        OnPropertyChanged(nameof(EmptyHistoryMessage));
        OnPropertyChanged(nameof(CanClearEmptySearch));
        OnPropertyChanged(nameof(ShowEmptyState));
    }
    public bool HasMissing => _missingCount > 0;
    public bool IsGroupedRunView => _viewMode == HistoryViewMode.ByRun;
    public bool ShowGroupedRunHistory => IsGroupedRunView;
    public bool ShowPerSourceHistory => !IsGroupedRunView;
    public bool CanUsePerSourceActions => !IsGroupedRunView && _currentFolder is not null;
    public bool HasPendingMerges { get; private set; }
    public HistoryReturnContext? CaptureReturnContext(double offset = 0) => _currentConfig is not null && _currentFolder is not null
        ? new(_currentConfig.Id, _currentFolder.Id, SelectedBranch?.BranchId, CommentFilterText, _presentationMode, offset) : null;
    public void OpenMergeWorkspace()
    {
        if (_currentConfig is null || _currentFolder is null) return;
        NavigationService.NavigateTo("Merge", new MergeNavigationParameter(_currentConfig.Id, _currentFolder.Id,
            SelectedBranch?.BranchId, ReturnContext: CaptureReturnContext()));
    }
    public bool CanUseCloudHistoryActions => _currentConfig is not null
        && CloudSyncService.CanUseHistoryCloudActions(_currentConfig);
    public bool CanOpenConfigCloudSync => CanUseCloudHistoryActions;
    public BranchViewItem? SelectedBranch
    {
        get => _selectedBranch;
        set
        {
            if (!SetProperty(ref _selectedBranch, value)) return;
            CancelWorkingComparison();
            NotifyBranchSelectionChanged();
            if (!_refreshingBranches)
            {
                ApplyFilter();
                _ = AssessSelectedBranchAsync();
            }
        }
    }
    public string CurrentBranchDisplay
    {
        get
        {
            var active = Branches.FirstOrDefault(branch => branch.IsActive);
            return active is null
                ? I18n.GetString("History_Branch_CurrentNotEstablished")
                : I18n.Format("History_Branch_CurrentFormat", active.Name);
        }
    }
    public bool CanStartCheckoutSelectedBranch => SelectedBranch?.CanStartCheckout == true;
    public bool CanReconcileSelectedBranch => SelectedBranch?.CanReconcile == true;
    public string SelectedBranchCheckoutStatusText => SelectedBranch?.CheckoutStatusText ?? string.Empty;
    public string SelectedBranchCheckoutDiagnostic => SelectedBranch?.CheckoutDiagnostic ?? string.Empty;
    public bool CanRenameSelectedBranch => SelectedBranch?.CanRename == true;
    public bool CanDeleteSelectedBranch => SelectedBranch?.CanDelete == true;

    public string CommentFilterText
    {
        get => _commentFilterText;
        set { if (SetProperty(ref _commentFilterText, value ?? string.Empty)) TaskObserver.Observe(FilterAfterDelayAsync(++_filterGeneration), nameof(HistoryPageViewModel)); }
    }

    public bool UseHistoryStatusColors
    {
        get => Settings?.UseHistoryStatusColors ?? true;
        set
        {
            if (Settings is not null)
            {
                Settings.UseHistoryStatusColors = value;
                ObservePreferenceSave(ConfigService.SaveAsync());
            }
            UpdateSemanticStatusPreferences(_allVersions); OnPropertyChanged();
        }
    }

    private static void ObservePreferenceSave(Task saveTask)
    {
        _ = saveTask.ContinueWith(
            task => LogService.LogError(
                $"[HistoryPageViewModel] Saving history preferences failed: {task.Exception?.GetBaseException().Message}",
                nameof(HistoryPageViewModel),
                task.Exception?.GetBaseException()),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    public void Initialize()
    {
        _viewMode = Settings?.LastHistoryViewMode ?? HistoryViewMode.PerSource;
        _presentationMode = Settings?.LastHistoryPresentationMode == HistoryPresentationMode.Advanced
            ? HistoryPresentationMode.Advanced : HistoryPresentationMode.Normal;
        NotifyViewModeChanged();
        OnPropertyChanged(nameof(IsAdvancedHistory));
        OnPropertyChanged(nameof(ShowBranchTools));
    }

    public async Task SetCurrentSelectionAsync(
        BackupConfig? config,
        ManagedFolder? folder,
        bool refreshHistoryIfFolder,
        bool persistSelection,
        CancellationToken cancellationToken = default)
    {
        using var request = _selectionRequests.Begin(cancellationToken);
        _isActive = true;
        ObserveSettings();
        MigrationWorkflowCoordinator.Changed -= OnMigrationWorkflowChanged;
        MigrationWorkflowCoordinator.Changed += OnMigrationWorkflowChanged;
        _refreshRequests.CancelCurrent();
        _branchAssessmentRequests.CancelCurrent();
        _sizeRequests.CancelCurrent();
        CancelWorkingComparison();
        CancelScheduledChangeRefresh();
        DisposeChangeSubscription();
        ErrorMessage = string.Empty;
        var shouldRefresh = config is not null
            && (IsGroupedRunView || (refreshHistoryIfFolder && folder is not null));
        IsLoading = shouldRefresh;
        if (!string.Equals(_currentConfig?.Id, config?.Id, StringComparison.OrdinalIgnoreCase) || _currentFolder?.Id != folder?.Id)
        {
            SelectedBranch = null;
            ApplyRecoveryState(null);
        }
        _currentConfig = config;
        _currentFolder = folder;
        var migrationStatus = config is null ? MigrationHistoryStatus.None : await MigrationWorkflowCoordinator.HistoryStatusAsync(config, request.Token);
        if (!request.IsCurrent) return;
        ApplyMigrationStatus(migrationStatus);
        if (IsAwaitingHistoryImport)
        {
            ClearPresentation(); IsLoading = false; ErrorMessage = string.Empty; NotifyContextChanged();
            return;
        }
        if (config is not null)
        {
            // New configurations/legacy takeover retain their explicit bootstrap path.
            // Bound history selection must only initialize readable metadata.
            var runtime = config.HistoryRepositoryBinding is null
                ? await NativeHistoryCoreGateway.EnsureReadyAsync(config, request.Token)
                : await NativeHistoryCoreGateway.EnsureReadableAsync(config, request.Token);
            if (!request.IsCurrent) return;
            _changeSubscription = runtime.ChangeFeed.Subscribe(_ => ScheduleChangeRefresh());
            var pending = false;
            try
            {
                pending = folder is not null && await Task.Run(() => runtime.MergeSessions.List().Any(s =>
                    string.Equals(s.Plan.Ours.SourceId.ToString(), folder.Id, StringComparison.OrdinalIgnoreCase)
                    && s.State is not (History.LocalState.MergeSessionState.Committed or History.LocalState.MergeSessionState.Abandoned)), request.Token);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { throw; }
            catch (Exception ex) { LogService.LogWarning($"Could not read pending merges: {ex.Message}", "History"); }
            if (!request.IsCurrent) return;
            HasPendingMerges = pending;
            OnPropertyChanged(nameof(HasPendingMerges));
        }
        if (!request.IsCurrent) return;
        NotifyContextChanged();
        if (shouldRefresh)
            await RefreshCurrentHistoryAsync(request.Token);
        else
        {
            ClearPresentation();
            IsLoading = false;
        }
        if (request.IsCurrent && persistSelection)
            await PersistSelectionAsync(config, folder, request.Token);
    }

    public void Suspend()
    {
        MigrationWorkflowCoordinator.Changed -= OnMigrationWorkflowChanged;
        _isActive = false;
        ++_filterGeneration;
        if (_observedSettings is not null) _observedSettings.PropertyChanged -= OnSettingsChanged;
        _observedSettings = null;
        CancelHistoryCommands();
        _selectionRequests.CancelCurrent();
        _refreshRequests.CancelCurrent();
        _branchAssessmentRequests.CancelCurrent();
        _sizeRequests.CancelCurrent();
        CancelWorkingComparison();
        CancelScheduledChangeRefresh();
        DisposeChangeSubscription();
        IsLoading = false;
    }

    public void ReportLoadFailure(Exception error)
    {
        var presentation = HistoryLoadFailurePolicy.Present(error, HasPendingMigration);
        _loadErrorAction = presentation.Action;
        _loadErrorDetails = CloudCommandSecurity.Redact(error.ToString());
        ErrorMessage = I18n.GetString(presentation.SummaryKey);
        OnPropertyChanged(nameof(LoadErrorDetails));
        OnPropertyChanged(nameof(HasLoadErrorDetails));
        OnPropertyChanged(nameof(LoadErrorActionText));
        OnPropertyChanged(nameof(HasLoadErrorAction));
        IsLoading = false;
    }

    private void ReportOperationFailure(string operation, Exception exception)
    {
        ReportLoadFailure(exception);
        if (operation is not ("view mode" or "retry"))
        {
            _loadErrorAction = HistoryLoadAction.None;
            ErrorMessage = I18n.GetString("HistoryOperation_Failed");
            OnPropertyChanged(nameof(HasLoadErrorAction));
        }
        LogService.LogError(
            $"[HistoryPageViewModel] History {operation} failed: {exception.Message}",
            nameof(HistoryPageViewModel),
            exception);
    }

    public bool TryGetCurrentSelection(out BackupConfig? config, out ManagedFolder? folder)
    { config = _currentConfig; folder = _currentFolder; return config is not null && folder is not null; }
    public bool TryGetCurrentConfig(out BackupConfig? config) { config = _currentConfig; return config is not null; }

    public bool TryResolveSelection(string? configId, string? folderPath, out BackupConfig? config, out ManagedFolder? folder)
    {
        config = !string.IsNullOrWhiteSpace(configId) ? Configs.FirstOrDefault(item => item.Id == configId) : null;
        config ??= !string.IsNullOrWhiteSpace(folderPath) ? Configs.FirstOrDefault(item => item.SourceFolders.Any(source => source.Path == folderPath)) : null;
        folder = config?.SourceFolders.FirstOrDefault(item => item.Path == folderPath); return config is not null;
    }

    public bool TryResolveLastSelection(out BackupConfig? config, out ManagedFolder? folder)
    {
        config = Configs.FirstOrDefault(item => item.Id == Settings?.LastHistoryConfigId) ?? Configs.FirstOrDefault();
        folder = config?.SourceFolders.FirstOrDefault(item => item.Path == Settings?.LastHistoryFolderPath) ?? config?.SourceFolders.FirstOrDefault();
        return config is not null;
    }

    public Task RefreshCurrentHistoryAsync(CancellationToken cancellationToken = default)
    {
        CancelScheduledChangeRefresh();
        return RefreshCurrentHistoryCoreAsync(cancellationToken, force: true);
    }

    private async Task RefreshCurrentHistoryCoreAsync(CancellationToken cancellationToken, bool force = false, bool append = false)
    {
        if (!_isActive) return;
        using var request = _refreshRequests.Begin(cancellationToken);
        _sizeRequests.CancelCurrent();
        var token = request.Token;
        var selectedBranchId = SelectedBranch?.BranchId;
        var config = _currentConfig;
        var folder = _currentFolder;
        IsLoading = true;
        ErrorMessage = string.Empty;
        _branchAssessmentRequests.CancelCurrent();
        CancelWorkingComparison();
        try
        {
            if (config is null)
            {
                if (request.IsCurrent) ClearPresentation();
                return;
            }

            var migrationStatus = await MigrationWorkflowCoordinator.HistoryStatusAsync(config, token);
            if (!request.IsCurrent || !_isActive) return;
            ApplyMigrationStatus(migrationStatus);
            if (migrationStatus == MigrationHistoryStatus.AwaitingHistory) { ClearPresentation(); return; }
            var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token);
            var workspaceState = await Task.Run(() => runtime.WorkspaceStore.LoadAsync(token), token);
            SourceId? sourceId = !IsGroupedRunView && folder is not null
                && Guid.TryParse(folder.Id, out var id)
                && id != Guid.Empty
                    ? new SourceId(id)
                    : null;
            var page = await new HistoryPresentationQueryService(runtime).QueryPageAsync(
                new HistoryPageRequest(sourceId, IsGroupedRunView, IsAdvancedHistory, selectedBranchId,
                    CommentFilterText, Cursor: append ? _nextCursor : null,
                    OutcomeNames: Enum.GetValues<BackupRunOutcome>().ToDictionary(outcome => outcome, BackupRunViewItem.GetRunOutcomeText)), token);
            var snapshot = page.Snapshot;
            var presentation = await BuildPresentationAsync(config, runtime, snapshot, token, migrationStatus);
            token.ThrowIfCancellationRequested();
            if (!request.IsCurrent || !_isActive) return;
            _nextCursor = page.Next;
            _missingCount = page.MissingCount;
            _hasHistoryInScope = page.HasHistoryInScope;
            OnPropertyChanged(nameof(HasMoreHistory));
            OnPropertyChanged(nameof(CanLoadMore));
            OnPropertyChanged(nameof(HasMissing));
            ApplyRecoveryState(runtime, workspaceState);
            _presentationRuntime = runtime;
            _presentationSequence = page.Revision;
            _presentationSource = sourceId;
            ApplyPresentation(presentation, selectedBranchId, append && !page.CursorInvalidated);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!request.IsCurrent || !_isActive) return;
            ReportLoadFailure(ex);
            LogService.LogError(
                $"[HistoryPageViewModel] History refresh failed: {ex.Message}",
                nameof(HistoryPageViewModel),
                ex);
        }
        finally
        {
            if (request.IsCurrent) IsLoading = false;
        }
    }

    public async Task SetHistoryViewModeAsync(HistoryViewMode mode, CancellationToken cancellationToken = default)
    {
        if (_viewMode == mode) return;
        _viewMode = mode;
        await ConfigService.UpdateAndSaveAsync((config, edit) =>
        {
            var settings = config.GlobalSettings;
            edit.Set(() => settings.LastHistoryViewMode, v => settings.LastHistoryViewMode = v, mode);
        }, cancellationToken: cancellationToken);
        NotifyViewModeChanged();
        SelectedBranch = null;
        await RefreshCurrentHistoryAsync(cancellationToken);
    }

    public int GetMissingCount() => _missingCount;
    public async Task<int> ClearMissingEntriesAsync()
    {
        if (_currentConfig is null)
            return 0;
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig).ConfigureAwait(false);
        return await new HistoryLocalReplicaMaintenanceService(runtime)
            .RemoveMissingControlledReplicasAsync()
            .ConfigureAwait(false);
    }
    public async Task<int> ScanAndRecoverHistoryAsync(string scanPath)
    {
        if (_currentConfig is null
            || _currentFolder is null
            || !Guid.TryParse(_currentFolder.Id, out var sourceGuid)
            || sourceGuid == Guid.Empty
            || string.IsNullOrWhiteSpace(scanPath)
            || !Directory.Exists(scanPath))
        {
            return 0;
        }

        var sourceId = new SourceId(sourceGuid);
        var displayName = string.IsNullOrWhiteSpace(_currentFolder.DisplayName)
            ? Path.GetFileName(_currentFolder.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : _currentFolder.DisplayName.Trim();
        var descriptor = new SourceDescriptorSnapshot(displayName, _currentFolder.Path);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig).ConfigureAwait(false);
        var recovery = new HistoryArchiveRecoveryService(runtime);
        var recovered = 0;
        foreach (var path in Directory.EnumerateFiles(scanPath, "*.*", SearchOption.TopDirectoryOnly)
                     .OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
        {
            if (!LegacyArchiveNameParser.TryParse(Path.GetFileName(path), out var parsed)
                || !string.Equals(parsed!.SourceDisplayName, displayName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var result = await recovery.RecoverAsync(
                sourceId,
                descriptor,
                path,
                overlay: string.Equals(parsed.BackupType, "Smart", StringComparison.OrdinalIgnoreCase))
                .ConfigureAwait(false);
            if (result.Created)
            {
                recovered++;
            }
        }
        return recovered;
    }
    public bool TryRevealBackupFile(NativeHistoryVersionViewItem item, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(item.LocalPath) || !File.Exists(item.LocalPath)) { errorMessage = I18n.GetString("History_ViewFile_NotFound"); return false; }
        return ShellPathService.TryRevealPathInExplorer(item.LocalPath, out errorMessage);
    }

    public async Task<bool> UpdateCommentAsync(
        NativeHistoryVersionViewItem item,
        string comment,
        CancellationToken cancellationToken = default)
    {
        if (_currentConfig is null) return false;
        try
        {
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig, cancellationToken);
            await runtime.Annotations.SetCommentAsync(
                new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Version, item.VersionId.Value),
                comment,
                cancellationToken);
            await RefreshCurrentHistoryAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportOperationFailure("version comment", ex);
            return false;
        }
    }

    public async Task<bool> ToggleImportantAsync(
        NativeHistoryVersionViewItem item,
        CancellationToken cancellationToken = default)
    {
        if (_currentConfig is null) return false;
        try
        {
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig, cancellationToken);
            await runtime.Annotations.SetPinAsync(
                new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Version, item.VersionId.Value),
                !item.IsImportant,
                cancellationToken);
            await RefreshCurrentHistoryAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportOperationFailure("version pin", ex);
            return false;
        }
    }

    public async Task<bool> UpdateRunCommentAsync(
        BackupRunViewItem item,
        string comment,
        CancellationToken cancellationToken = default)
    {
        if (_currentConfig is null) return false;
        try
        {
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig, cancellationToken);
            await runtime.Annotations.SetCommentAsync(
                new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Run, item.RunId.Value),
                comment,
                cancellationToken);
            await RefreshCurrentHistoryAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportOperationFailure("run comment", ex);
            return false;
        }
    }

    public async Task<bool> ToggleRunImportantAsync(
        BackupRunViewItem item,
        CancellationToken cancellationToken = default)
    {
        if (_currentConfig is null) return false;
        try
        {
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig, cancellationToken);
            await runtime.Annotations.SetRunImportantAsync(
                new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Run, item.RunId.Value),
                !item.IsImportant,
                cancellationToken);
            foreach (var checkpointId in item.Sources.Where(s => s.CheckpointId is not null).Select(s => s.CheckpointId!.Value))
                await runtime.Annotations.SetPinAsync(
                    new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Checkpoint, checkpointId.Value),
                    !item.IsImportant,
                    cancellationToken);
            await RefreshCurrentHistoryAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportOperationFailure("run pin", ex);
            return false;
        }
    }

    public async Task<bool> DeleteRunAsync(BackupRunViewItem item)
    {
        if (_currentConfig is null) return false;
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig).ConfigureAwait(false);
        await runtime.Annotations.SetSuppressionAsync(
            new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Run, item.RunId.Value),
            suppressed: true).ConfigureAwait(false);
        return true;
    }
    public Task<bool> UploadToCloudAsync(NativeHistoryVersionViewItem item) => _currentConfig is null
        ? Task.FromResult(false) : PublishSelectedAsync(_currentConfig, item.VersionId, default);
    public async Task<HistoryRestoreResult?> RestoreVersionAsync(
        NativeHistoryVersionViewItem item,
        BackupService.RestoreMode mode)
    {
        if (_currentConfig is null || _currentFolder is null) return null;
        return await NativeHistoryApplicationService.RestoreVersionAsync(
            _currentConfig,
            _currentFolder,
            item.VersionId,
            mode).ConfigureAwait(false);
    }
    public async Task<BackupService.DeleteBackupResult> DeleteVersionAsync(NativeHistoryVersionViewItem item, BackupDeleteMode mode,
        Func<FolderRewind.History.Retention.PreparedHistoryDeletion, CancellationToken, Task<bool>>? confirm = null,
        IProgress<FolderRewind.History.Retention.HistoryChainRewriteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var config = _currentConfig;
        if (config is null)
            return new() { Success = false, Message = I18n.GetString("History_NoActiveConfiguration") };
        lock (_deleteSync)
        {
            if (!_deletingVersions.Add(item.VersionId))
                return new() { Success = false, Message = I18n.GetString("History_Delete_InProgress") };
        }
        try
        {
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, cancellationToken);
            await using var operationLease = await NativeHistoryConfigurationOperationGate
                .EnterAsync(config.Id, cancellationToken);
            var deletesLocalPayload = mode is BackupDeleteMode.LocalArchiveOnly
                or BackupDeleteMode.LocalArchiveAndRecord;
            FolderRewind.History.Retention.HistoryChainRewriteResult? deletion = null;
            if (deletesLocalPayload)
            {
                if (item.RepresentationId is not { } representationId
                    || string.IsNullOrWhiteSpace(item.LocalPath))
                {
                    return new()
                    {
                        Success = false,
                        Message = I18n.GetString("History_Delete_InvalidRequest")
                    };
                }

                await using var prepared = await NativeHistoryApplicationService.PrepareVersionDeletionAsync(
                    config, item.VersionId, representationId, item.LocalPath,
                    hideRecord: mode == BackupDeleteMode.LocalArchiveAndRecord,
                    releaseVersion: mode == BackupDeleteMode.LocalArchiveAndRecord, operationLease, progress, cancellationToken);
                if (confirm is not null && !await confirm(prepared, cancellationToken))
                    return new() { Success = true };
                deletion = await NativeHistoryApplicationService.CommitVersionDeletionAsync(config, prepared, cancellationToken);
                if (!deletion.Committed) return new() { Success = false, Message = deletion.Diagnostic };
            }

            var suppressesRecord = mode is BackupDeleteMode.RecordOnly
                or BackupDeleteMode.LocalArchiveAndRecord;
            if (suppressesRecord && deletion is null)
            {
                await runtime.Annotations.SetSuppressionAsync(
                    new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Version, item.VersionId.Value),
                    suppressed: true).ConfigureAwait(false);
            }
            return new()
            {
                Success = true,
                ArchiveDeleted = deletion is { Committed: true, CleanupPending: false },
                HistoryUpdated = suppressesRecord || deletion is not null,
                Message = deletion?.CleanupPending == true ? I18n.GetString("History_Rewrite_CleanupPending") : string.Empty
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            LogService.LogWarning("[History deletion] " + ex.Message, nameof(HistoryPageViewModel));
            return new() { Success = false, Message = LocalizeDeleteError(ex.Message) };
        }
        finally
        {
            lock (_deleteSync)
            {
                _deletingVersions.Remove(item.VersionId);
            }
        }
    }

    public async Task<string?> GetLocalDeletionBlockerAsync(NativeHistoryVersionViewItem item)
    {
        var config = _currentConfig;
        if (config is null
            || item.RepresentationId is null
            || string.IsNullOrWhiteSpace(item.LocalPath))
        {
            return I18n.GetString("History_Delete_InvalidRequest");
        }

        try
        {
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config).ConfigureAwait(false);
            if (Path.IsPathFullyQualified(item.LocalPath)
                && HistoryChainRewriteJournalStore.ProtectedWitnessPaths(runtime.Repository.Paths.LocalStateRoot)
                    .Contains(Path.GetFullPath(item.LocalPath)))
                return I18n.GetString("History_Rewrite_WitnessProtected");
            await runtime.MaterializationPolicies
                .EnsureCanReleaseAsync(item.VersionId, default).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return LocalizeDeleteError(ex.Message);
        }
    }

    private static string LocalizeDeleteError(string message)
        => message switch
        {
            "Version is protected by the current Workspace baseline." =>
                I18n.GetString("History_Delete_WorkspaceProtected"),
            "Version is protected by a Branch tip." =>
                I18n.GetString("History_Delete_BranchProtected"),
            "Version is protected by an active Safety Snapshot." =>
                I18n.GetString("History_Delete_SafetySnapshotProtected"),
            "Version is pinned and cannot be released." =>
                I18n.GetString("History_Delete_PinProtected"),
            "Version is protected by a pinned Checkpoint and cannot be released." =>
                I18n.GetString("History_Delete_PinProtected"),
            "The selected local backup is required by another Version Representation." =>
                I18n.GetString("History_Delete_DependencyProtected"),
            "This archive format or historical boundary does not support safe chain rewriting." =>
                I18n.GetString("History_Rewrite_Unsupported"),
            "A dependent version cannot be restored exactly. Download missing archives or repair the chain first." =>
                I18n.GetString("History_Rewrite_PreparationRequired"),
            "History changed; prepare the deletion again." or "History changed after preparation; prepare the deletion again." =>
                I18n.GetString("History_Rewrite_Changed"),
            "The selected archive path is shared by another retained local replica." =>
                I18n.GetString("History_Rewrite_Shared"),
            var detail when detail.Contains(HistoryChainRewriteJournalStore.WitnessProtected, StringComparison.Ordinal) =>
                I18n.GetString("History_Rewrite_WitnessProtected"),
            var detail when detail.Contains("Insufficient temporary space", StringComparison.Ordinal) =>
                I18n.GetString("History_Rewrite_InsufficientSpace"),
            var detail when detail.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("does not support", StringComparison.Ordinal) =>
                I18n.GetString("History_Rewrite_Unsupported"),
            var detail when detail.Contains("Download missing archives", StringComparison.Ordinal) =>
                I18n.GetString("History_Rewrite_PreparationRequired"),
            _ => I18n.GetString("History_Rewrite_Failed")
        };

    public async Task<bool> CreateBranchAsync(CheckpointId checkpointId, string name)
    {
        if (_currentConfig is null) return false;
        await using var operationLease = await NativeHistoryConfigurationOperationGate
            .EnterAsync(_currentConfig.Id).ConfigureAwait(false);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig).ConfigureAwait(false);
        await runtime.Branches
            .CreateFromCheckpointAsync(checkpointId, name).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RenameBranchAsync(BranchViewItem branch, string name)
    {
        if (_currentConfig is null || !branch.CanRename) return false;
        await using var operationLease = await NativeHistoryConfigurationOperationGate
            .EnterAsync(_currentConfig.Id).ConfigureAwait(false);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig).ConfigureAwait(false);
        await runtime.Branches
            .RenameAsync(branch.BranchId, name, sourceId: branch.SourceId).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DeleteBranchAsync(BranchViewItem branch)
    {
        if (_currentConfig is null || !branch.CanDelete) return false;
        await using var operationLease = await NativeHistoryConfigurationOperationGate
            .EnterAsync(_currentConfig.Id).ConfigureAwait(false);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig).ConfigureAwait(false);
        await runtime.Branches
            .DeleteAsync(branch.BranchId, sourceId: branch.SourceId).ConfigureAwait(false);
        return true;
    }

    public Task<HistoryCheckoutPlan?> PlanCheckoutBranchTipAsync(BranchViewItem branch)
    {
        if (_currentConfig is null || branch.Tips.Count != 1)
            return Task.FromResult<HistoryCheckoutPlan?>(null);
        return PlanAsync(_currentConfig, branch.Tips[0].UpdateId);

        static async Task<HistoryCheckoutPlan?> PlanAsync(BackupConfig config, BranchUpdateId tipId)
            => await NativeHistoryApplicationService.PlanCheckoutAsync(config, tipId).ConfigureAwait(false);
    }

    public async Task<HistoryCheckoutPlan?> PrepareCheckoutBranchTipAsync(BranchViewItem branch)
    {
        if (_currentConfig is null || branch.Tips.Count != 1) return null;
        return await NativeHistoryApplicationService.PrepareCheckoutAsync(
            _currentConfig,
            branch.Tips[0].UpdateId).ConfigureAwait(false);
    }

    public async Task<HistoryRestoreResult?> CheckoutBranchTipAsync(BranchViewItem branch)
    {
        if (_currentConfig is null || branch.Tips.Count != 1) return null;
        return await NativeHistoryApplicationService.CheckoutAsync(
            _currentConfig,
            branch.Tips[0].UpdateId).ConfigureAwait(false);
    }

    internal Task<HistoryConfigurationRepairResult> RepairMissingSourceAsync(
        MissingHistoricalSource missing,
        string confirmedPath,
        string expectedConfigRevision,
        CancellationToken cancellationToken = default)
        => _currentConfig is null
            ? Task.FromResult(new HistoryConfigurationRepairResult(HistoryConfigurationRepairStatus.StaleConfig, "No active configuration is selected."))
            : HistorySourceBindingRepairService.RestoreMissingBindingAsync(
                _currentConfig,
                missing,
                confirmedPath,
                expectedConfigRevision, cancellationToken);

    internal Task<HistoryConfigurationRepairResult> RepairHistoricalBoundaryAsync(
        HistorySourceBoundaryMismatch mismatch,
        string expectedConfigRevision,
        CancellationToken cancellationToken = default)
        => _currentConfig is null
            ? Task.FromResult(new HistoryConfigurationRepairResult(HistoryConfigurationRepairStatus.StaleConfig, "No active configuration is selected."))
            : HistorySourceBindingRepairService.RestoreHistoricalBoundaryAsync(
                _currentConfig,
                mismatch,
                expectedConfigRevision,
                acceptConfigWideFilterImpact: true, cancellationToken);

    public string? CurrentConfigRevision => _currentConfig?.ConfigRevision;

    public async Task<bool> ReconcileBranchAsync(BranchViewItem branch, BranchUpdateId winnerTipId)
    {
        if (_currentConfig is null || !branch.IsMultiTip) return false;
        await using var operationLease = await NativeHistoryConfigurationOperationGate
            .EnterAsync(_currentConfig.Id).ConfigureAwait(false);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_currentConfig).ConfigureAwait(false);
        await new HistoryBranchReconciliationService(runtime)
            .ReconcileAsync(
                branch.BranchId,
                branch.Tips.Select(item => item.UpdateId),
                winnerTipId).ConfigureAwait(false);
        return true;
    }

    public async Task<HistoryRestoreResult?> RestoreSafetySnapshotAsync(SafetySnapshotViewItem item)
    {
        if (_currentConfig is null) return null;
        return await NativeHistoryApplicationService.RestoreSafetySnapshotAsync(
            _currentConfig,
            item.SnapshotId,
            BackupService.RestoreMode.Clean).ConfigureAwait(false);
    }

    public async Task<bool> ReleaseSafetySnapshotAsync(SafetySnapshotViewItem item)
    {
        if (_currentConfig is null) return false;
        return await NativeHistoryApplicationService.ReleaseSafetySnapshotAsync(
            _currentConfig,
            item.SnapshotId).ConfigureAwait(false);
    }

    private static Task<HistoryPresentationResult> BuildPresentationAsync(
        BackupConfig config,
        HistoryRuntime runtime,
        HistoryPresentationSnapshot snapshot,
        CancellationToken cancellationToken,
        MigrationHistoryStatus migrationStatus = MigrationHistoryStatus.None)
        => Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var branchNames = snapshot.Branches.ToDictionary(branch => branch.BranchId, branch => branch.Name);
            var sourceNames = config.SourceFolders.Where(folder => Guid.TryParse(folder.Id, out _))
                .ToDictionary(folder => new SourceId(Guid.Parse(folder.Id)), folder => folder.DisplayName);
            foreach (var entry in snapshot.Timeline) sourceNames.TryAdd(entry.SourceId, entry.DisplayName);
            var canPreview = Services.Plugins.V3.PluginV3SpatialPreview.CanPreview(config);
            var canCompare = Services.Plugins.V3.PluginV3SpatialPreview.CanUseWorkspace(config, SpatialWorkspaceMode.Compare);
            var offline = runtime.Offline.Read();
            var pins = offline.Pins.ToDictionary(pin => pin.VersionId);
            var storedMerges = new HashSet<VersionId>();
            if (config.Kind.OwnerId == "com.folderrewind.minerewind" && snapshot.Timeline.Any())
            {
                var updates = await runtime.Query.GetAllBranchUpdatesAsync(cancellationToken).ConfigureAwait(false);
                var merged = updates.Where(update => update.Reason == BranchUpdateReason.Merged && update.MergeProvenance is not null && !update.IsDeleted)
                    .Select(update => update.TargetCheckpointId).OfType<CheckpointId>().ToHashSet();
                if (merged.Count > 0)
                    storedMerges.UnionWith((await runtime.Query.GetAllCheckpointsAsync(cancellationToken).ConfigureAwait(false))
                        .Where(checkpoint => merged.Contains(checkpoint.CheckpointId)).Select(checkpoint => checkpoint.VersionId));
            }
            var versions = snapshot.Timeline.Select(item => new NativeHistoryVersionViewItem(item, branchNames,
                MigrationHistoryStatusPolicy.ShowPendingVersion(migrationStatus, item.Readiness))
                { OfflineStatus = pins.GetValueOrDefault(item.VersionId)?.Status ?? (offline.Sources.Contains(item.SourceId) ? HistoryOfflineStatus.Pending : null),
                    CanSendMergedHandoff = storedMerges.Contains(item.VersionId) && item.Fidelity == MaterializationFidelity.Exact,
                    CanCompareWorld = canCompare && !MigrationHistoryStatusPolicy.ShowPendingVersion(migrationStatus, item.Readiness), CanPreviewWorld = canPreview && !MigrationHistoryStatusPolicy.ShowPendingVersion(migrationStatus, item.Readiness)
                    && config.SourceFolders.Any(f => Guid.TryParse(f.Id, out var id) && id == item.SourceId.Value) }).ToArray();
            var runs = snapshot.Runs.Select(item => new BackupRunViewItem(item, sourceNames)).ToArray();
            var branches = snapshot.Branches.Select(branch => new BranchViewItem(branch, null)).ToArray();
            var safetySnapshots = snapshot.ActiveSafetySnapshots
                .Select(item => new SafetySnapshotViewItem(item))
                .ToArray();
            return new HistoryPresentationResult(versions, runs, branches, safetySnapshots);
        }, cancellationToken);

    private void ApplyPresentation(HistoryPresentationResult presentation, BranchId? selectedBranchId, bool append = false)
    {
        if (!append) { _allVersions.Clear(); _allRuns.Clear(); }
        _allVersions.AddRange(presentation.Versions);
        _allRuns.AddRange(presentation.Runs);
        _refreshingBranches = true;
        try
        {
            Branches.ReplaceAll(presentation.Branches);
            ActiveSafetySnapshots.ReplaceAll(presentation.SafetySnapshots);
            var branchId = HistoryPresentationPolicy.ResolveBranch(_presentationMode, presentation.Branches.Select(branch => branch.Summary), selectedBranchId);
            SelectedBranch = Branches.FirstOrDefault(branch => branch.BranchId == branchId);
        }
        finally
        {
            _refreshingBranches = false;
        }

        OnPropertyChanged(nameof(CurrentBranchDisplay));
        OnPropertyChanged(nameof(HasBranchDivergence));
        foreach (var item in presentation.Versions) item.IsAdvanced = IsAdvancedHistory;
        foreach (var item in presentation.Runs) item.IsAdvanced = IsAdvancedHistory;
        NotifyBranchSelectionChanged();
        if (append)
        {
            foreach (var item in presentation.Versions) FilteredHistory.Add(item);
            foreach (var item in presentation.Runs) FilteredRuns.Add(item);
        }
        else
        {
            FilteredHistory.ReplaceAll(_allVersions);
            FilteredRuns.ReplaceAll(_allRuns);
        }
        IsEmpty = IsGroupedRunView ? FilteredRuns.Count == 0 : FilteredHistory.Count == 0;
        NotifyEmptyHistory();
        UpdateSemanticStatusPreferences(presentation.Versions);
        NotifyContextChanged();
        _ = AssessSelectedBranchAsync();
    }

    private async Task AssessSelectedBranchAsync()
    {
        using var request = _branchAssessmentRequests.Begin();
        var branch = SelectedBranch;
        var config = _currentConfig;
        if (!_isActive || !IsAdvancedHistory || IsGroupedRunView || config is null || branch is null || branch.IsAssessed
            || branch.IsMultiTip || !branch.HasCheckoutTarget || branch.Tips.Count != 1)
        {
            IsAssessingBranch = false;
            OnPropertyChanged(nameof(IsAssessingBranch));
            return;
        }
        try
        {
            IsAssessingBranch = true;
            OnPropertyChanged(nameof(IsAssessingBranch));
            var plan = await NativeHistoryApplicationService.PlanCheckoutAsync(config, branch.Tips[0].UpdateId, AssessmentDepth.Fast, request.Token);
            if (!request.IsCurrent || !IsAdvancedHistory || !ReferenceEquals(SelectedBranch, branch)) return;
            branch.SetAssessment(plan);
            NotifyBranchSelectionChanged();
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCurrent) { branch.SetAssessment(null); WorkingComparisonMessage = I18n.GetString("History_Compare_Unknown"); WorkingComparisonDetails = CloudCommandSecurity.Redact(ex.Message); }
        }
        finally
        {
            if (request.IsCurrent) { IsAssessingBranch = false; OnPropertyChanged(nameof(IsAssessingBranch)); }
        }
    }

    private void ClearPresentation()
    {
        _nextCursor = null;
        OnPropertyChanged(nameof(HasMoreHistory));
        OnPropertyChanged(nameof(CanLoadMore));
        ApplyRecoveryState(null);
        _presentationRuntime = null;
        _presentationSequence = -1;
        _allVersions.Clear();
        _allRuns.Clear();
        FilteredHistory.ReplaceAll([]);
        FilteredRuns.ReplaceAll([]);
        _refreshingBranches = true;
        try
        {
            Branches.ReplaceAll([]);
            ActiveSafetySnapshots.ReplaceAll([]);
            SelectedBranch = null;
        }
        finally
        {
            _refreshingBranches = false;
        }
        _missingCount = 0;
        _hasHistoryInScope = false;
        IsEmpty = true;
        NotifyEmptyHistory();
        OnPropertyChanged(nameof(HasMissing));
        OnPropertyChanged(nameof(CurrentBranchDisplay));
        OnPropertyChanged(nameof(HasBranchDivergence));
        NotifyBranchSelectionChanged();
    }

    public Task LoadMoreAsync() => CanLoadMore
        ? RefreshCurrentHistoryCoreAsync(CancellationToken.None, append: true) : Task.CompletedTask;

    private async Task FilterAfterDelayAsync(int generation)
    {
        _refreshRequests.CancelCurrent();
        await Task.Delay(250);
        if (_isActive && generation == _filterGeneration) await RefreshCurrentHistoryAsync();
    }

    private void ApplyFilter()
    {
        if (_isActive && _currentConfig is not null)
            TaskObserver.Observe(RefreshCurrentHistoryAsync(), nameof(HistoryPageViewModel));
    }

    private void ScheduleChangeRefresh()
    {
        if (!_isActive) return;
        var source = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_changeRefreshSync)
        {
            if (!_isActive)
            {
                source.Dispose();
                return;
            }
            previous = _changeRefreshSource;
            _changeRefreshSource = source;
        }

        CancelAndDispose(previous);
        _ = RefreshAfterChangeDelayAsync(source, source.Token);
    }

    private async Task RefreshAfterChangeDelayAsync(
        CancellationTokenSource source,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(ChangeRefreshDebounce, cancellationToken).ConfigureAwait(false);
            await UiDispatcherService.RunOnUiAsync(
                () => RefreshCurrentHistoryCoreAsync(cancellationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogService.LogError(
                $"[HistoryPageViewModel] Debounced history refresh failed: {ex.Message}",
                nameof(HistoryPageViewModel),
                ex);
        }
        finally
        {
            lock (_changeRefreshSync)
            {
                if (ReferenceEquals(_changeRefreshSource, source))
                    _changeRefreshSource = null;
            }
            source.Dispose();
        }
    }

    private void CancelScheduledChangeRefresh()
    {
        CancellationTokenSource? source;
        lock (_changeRefreshSync)
        {
            source = _changeRefreshSource;
            _changeRefreshSource = null;
        }
        CancelAndDispose(source);
    }

    private static void CancelAndDispose(CancellationTokenSource? source)
    {
        if (source is null) return;
        try
        {
            source.Cancel(throwOnFirstException: false);
        }
        catch (AggregateException ex)
        {
            LogService.LogWarning(
                $"[HistoryPageViewModel] A history refresh cancellation callback failed: {ex.Message}",
                nameof(HistoryPageViewModel));
        }
        finally
        {
            source.Dispose();
        }
    }

    private void DisposeChangeSubscription()
    {
        _changeSubscription?.Dispose();
        _changeSubscription = null;
    }

    private void NotifyViewModeChanged()
    { OnPropertyChanged(nameof(IsGroupedRunView)); OnPropertyChanged(nameof(ShowBranchTools)); OnPropertyChanged(nameof(ShowGroupedRunHistory)); OnPropertyChanged(nameof(ShowPerSourceHistory)); OnPropertyChanged(nameof(CanUsePerSourceActions)); NotifyCommandStateChanged(); }
    private void NotifyContextChanged()
    { OnPropertyChanged(nameof(CanUseCloudHistoryActions)); OnPropertyChanged(nameof(CanOpenConfigCloudSync)); OnPropertyChanged(nameof(CanUsePerSourceActions)); NotifyCommandStateChanged(); }
    private void NotifyBranchSelectionChanged()
    {
        OnPropertyChanged(nameof(CanStartCheckoutSelectedBranch));
        OnPropertyChanged(nameof(CanReconcileSelectedBranch));
        OnPropertyChanged(nameof(SelectedBranchCheckoutStatusText));
        OnPropertyChanged(nameof(SelectedBranchCheckoutDiagnostic));
        OnPropertyChanged(nameof(CanRenameSelectedBranch));
        OnPropertyChanged(nameof(CanDeleteSelectedBranch));
        NotifyCommandStateChanged();
    }
    private async Task PersistSelectionAsync(
        BackupConfig? config,
        ManagedFolder? folder,
        CancellationToken cancellationToken)
    {
        var configId = config?.Id;
        var path = folder?.Path;
        if ((configId is null || Settings?.LastHistoryConfigId == configId)
            && (path is null || Settings?.LastHistoryFolderPath == path)) return;
        await ConfigService.UpdateAndSaveAsync((current, edit) =>
        {
            var settings = current.GlobalSettings;
            if (configId is not null)
                edit.Set(() => settings.LastHistoryConfigId, v => settings.LastHistoryConfigId = v, configId);
            if (path is not null)
                edit.Set(() => settings.LastHistoryFolderPath, v => settings.LastHistoryFolderPath = v, path);
        }, cancellationToken: cancellationToken);
    }

    private sealed record HistoryPresentationResult(
        IReadOnlyList<NativeHistoryVersionViewItem> Versions,
        IReadOnlyList<BackupRunViewItem> Runs,
        IReadOnlyList<BranchViewItem> Branches,
        IReadOnlyList<SafetySnapshotViewItem> SafetySnapshots);

    private void ObserveSettings()
    {
        if (_observedSettings is not null) _observedSettings.PropertyChanged -= OnSettingsChanged;
        _observedSettings = Settings;
        if (_observedSettings is not null) _observedSettings.PropertyChanged += OnSettingsChanged;
        UpdateSemanticStatusPreferences(_allVersions);
        OnPropertyChanged(nameof(UseHistoryStatusColors));
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(GlobalSettings.UseHistoryStatusColors)) return;
        UiDispatcherService.Enqueue(() => {
            UpdateSemanticStatusPreferences(_allVersions);
            OnPropertyChanged(nameof(UseHistoryStatusColors));
        });
    }

    private void UpdateSemanticStatusPreferences(IEnumerable<NativeHistoryVersionViewItem> items)
    {
        foreach (var item in items)
        {
            item.ApplySemanticColorPreference(UseHistoryStatusColors);
        }
    }
}

public sealed class NativeHistoryVersionViewItem(
    TimelineEntrySummary summary,
    IReadOnlyDictionary<BranchId, string>? branchNames = null,
    bool migrationPending = false) : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private readonly bool _hasLocalFile = summary.LocalPath is not null && File.Exists(summary.LocalPath);
    private readonly bool _isLocalPayloadMissing = summary.IsLocalPayloadMissing;
    public BackupSizeViewModel Sizes { get; } = new(summary.SizeStatistics, summary.BackupType);
    private SemanticStatus _readinessStatus = migrationPending ? SemanticStatus.Info : MapReadiness(summary.Readiness);

    private bool _isAdvanced;
    public bool IsAdvanced { get => _isAdvanced; set { if (SetProperty(ref _isAdvanced, value)) OnPropertyChanged(nameof(ShowBranchDisplay)); } }
    public bool ShowBranchDisplay => IsAdvanced && HasBranchDisplay;
    public SourceId SourceId => summary.SourceId;
    public CheckpointId? CheckpointId => summary.CheckpointId;
    public string AutomationIdentity => (CheckpointId?.ToString() ?? VersionId.ToString());
    public VersionId VersionId => summary.VersionId;
    public RepresentationId? RepresentationId => summary.RepresentationId;
    public string TimeDisplay => UserDisplayFormatter.LongTime(summary.CreatedAtUtc.ToLocalTime());
    public string DateDisplay => UserDisplayFormatter.Date(summary.CreatedAtUtc.ToLocalTime());
    public string CreationKindText => I18n.GetString("History_Creation_" + summary.CreationKind);
    public bool ShowCreationKind => summary.CreationKind != SourceVersionCreationKind.Capture;
    public string Comment => summary.Comment;
    public string Message => string.IsNullOrWhiteSpace(Comment) ? summary.DisplayName : Comment;
    public string FileName => summary.FileName ?? summary.DisplayName;
    public string? LocalPath => summary.LocalPath;
    public bool IsImportant => summary.IsPinned;
    public bool CanPreviewWorld { get; init; }
    public bool CanCompareWorld { get; init; }
    public bool CanCompareVersion => !migrationPending && summary.Readiness == HistoryPresentationReadiness.Ready;
    public bool CanCompareParent => CanCompareVersion && !summary.ParentVersionIds.IsEmpty;
    public IReadOnlyList<VersionId> ParentVersionIds => summary.ParentVersionIds;
    public bool IsPartialBackup => IsPartial(summary);
    private static bool IsPartial(TimelineEntrySummary entry)
        => entry.CaptureScope == CaptureScope.PartialSource || entry.Fidelity == MaterializationFidelity.Partial;
    public bool IsMissing => summary.Readiness is HistoryPresentationReadiness.Unavailable or HistoryPresentationReadiness.PayloadReleased or HistoryPresentationReadiness.MetadataOnly;
    public bool HasLocalFile => _hasLocalFile;
    public bool IsLocalPayloadMissing => _isLocalPayloadMissing;
    public bool HasCloudCopy => summary.Readiness == HistoryPresentationReadiness.PreparationRequired;
    public bool CanSendMergedHandoff { get; init; }
    internal HistoryOfflineStatus? OfflineStatus { get; init; }
    public bool HasOfflineStatus => OfflineStatus.HasValue;
    public string DeviceOfflineStatusText => OfflineStatus is { } status
        ? HistoryPageViewModel.OfflineStatusText(status == HistoryOfflineStatus.Ready && Readiness != HistoryPresentationReadiness.Ready
            ? HistoryOfflineStatus.Pending : status) : string.Empty;
    public bool IsCloudOnly => HasCloudCopy && !HasLocalFile;
    public IReadOnlyList<BranchId> BranchIds => summary.BranchIds;
    public CheckpointId? BranchableCheckpointId => summary.BranchableCheckpointId;
    public bool CanCreateBranch => summary.BranchableCheckpointCount == 1;
    public string CreateBranchHintText => summary.BranchableCheckpointCount switch
    {
        0 => I18n.GetString("History_Branch_CreateUnavailableNoCheckpoint"),
        1 => I18n.GetString("History_Branch_CreateFromHereHint"),
        _ => I18n.GetString("History_Branch_CreateUnavailableAmbiguousCheckpoint")
    };
    public string BranchDisplay => string.Join(" · ", summary.BranchIds
        .Select(branchId => branchNames?.GetValueOrDefault(branchId))
        .Where(name => !string.IsNullOrWhiteSpace(name)));
    public bool HasBranchDisplay => BranchDisplay.Length > 0;
    public string CloudStatusText => HasCloudCopy ? I18n.GetString("History_CloudStatus_CloudAvailable") : string.Empty;
    public bool CanUploadToCloud => RepresentationId is not null && HasLocalFile;
    public bool CanDownloadFromCloud => RepresentationId is not null && HasCloudCopy && !HasLocalFile;
    public string CloudActionHintText => ReadinessText;
    public string DownloadFromCloudHintText => ReadinessText;
    public HistoryPresentationReadiness Readiness => summary.Readiness;
    public string ReadinessText => I18n.GetString(migrationPending ? "MigrationWizard_HistoryPending" : ReadinessResource(summary));
    internal static string ReadinessResource(TimelineEntrySummary entry) => entry.Readiness switch
    {
        HistoryPresentationReadiness.Ready => IsPartial(entry)
            ? entry.BoundaryConfidence == HistoricalBoundaryConfidence.Unknown ? "History_NativeReadiness_RestrictedPartial" : "History_NativeReadiness_PartialReady"
            : entry.BoundaryConfidence == HistoricalBoundaryConfidence.Unknown ? "History_NativeReadiness_RestrictedReady" : "History_NativeReadiness_Ready",
        HistoryPresentationReadiness.PreparationRequired => IsPartial(entry) ? "History_NativeReadiness_PartialPreparation" : "History_NativeReadiness_PreparationRequired",
        HistoryPresentationReadiness.PluginOrCredentialRequired => "History_NativeReadiness_PluginRequired",
        HistoryPresentationReadiness.PayloadReleased => "History_NativeReadiness_Released",
        HistoryPresentationReadiness.MetadataOnly => "History_NativeReadiness_MetadataOnly",
        _ => "History_NativeReadiness_Unavailable"
    };
    public SemanticStatus ReadinessStatus
    {
        get => _readinessStatus;
        private set
        {
            SetProperty(ref _readinessStatus, value);
        }
    }
    public string ReadinessGlyph => SemanticStatusGlyphs.GetGlyph(migrationPending ? SemanticStatus.Info : MapReadiness(Readiness));

    public void ApplySemanticColorPreference(bool useStatusColors)
        => ReadinessStatus = useStatusColors ? migrationPending ? SemanticStatus.Info : MapReadiness(Readiness) : SemanticStatus.Neutral;

    private static SemanticStatus MapReadiness(HistoryPresentationReadiness readiness) => readiness switch
    {
        HistoryPresentationReadiness.Ready => SemanticStatus.Success,
        HistoryPresentationReadiness.PreparationRequired => SemanticStatus.Info,
        HistoryPresentationReadiness.PluginOrCredentialRequired => SemanticStatus.Warning,
        _ => SemanticStatus.Error
    };

}

public sealed class BackupRunViewItem(RunSummary summary, IReadOnlyDictionary<SourceId, string>? sourceNames = null) : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private bool _isAdvanced;
    public bool IsAdvanced { get => _isAdvanced; set { if (SetProperty(ref _isAdvanced, value)) foreach (var source in Sources) source.IsAdvanced = value; } }
    public RunId RunId => summary.RunId;
    public string Comment => summary.Comment;
    public string TimeDisplay => UserDisplayFormatter.ShortTime(summary.CompletedAtUtc.ToLocalTime());
    public string DateDisplay => UserDisplayFormatter.Date(summary.CompletedAtUtc.ToLocalTime());
    public string Message => string.IsNullOrWhiteSpace(Comment) ? GetRunOutcomeText(summary.Outcome) : Comment;
    public string SourceSummary => I18n.Format("History_Run_SourceCount", summary.Sources.Length);
    public bool IsImportant => summary.IsImportant;
    public bool CanRestore => summary.Sources.Any(s => s.VersionId is not null && s.Outcome is BackupRunSourceOutcome.Captured or BackupRunSourceOutcome.Reused);
    public bool HasPartialBackup => summary.HasPartialCapture;
    public IReadOnlyList<BranchId> BranchIds => summary.BranchIds;
    public IReadOnlyList<BackupRunSourceViewItem> Sources { get; } = summary.Sources.Select(item => new BackupRunSourceViewItem(summary.RunId, item, sourceNames?.GetValueOrDefault(item.SourceId), summary.HistoricalBranchNames?.GetValueOrDefault(item.BranchUpdateId ?? default), summary.BranchableCheckpointIds?.Contains(item.CheckpointId ?? default) == true, summary.SourceSizeStatistics?.GetValueOrDefault(item.SourceId))).ToArray();

    internal static string GetRunOutcomeText(BackupRunOutcome outcome) => outcome switch
    {
        BackupRunOutcome.Completed => I18n.GetString("History_Run_OutcomeCompleted"),
        BackupRunOutcome.Partial => I18n.GetString("History_Run_OutcomePartial"),
        BackupRunOutcome.Failed => I18n.GetString("History_Run_OutcomeFailed"),
        BackupRunOutcome.NoChange => I18n.GetString("History_Run_OutcomeNoChange"),
        _ => outcome.ToString()
    };
}

public sealed class BackupRunSourceViewItem(RunId runId, BackupRunSourceResult result, string? sourceName = null, string? branchName = null, bool canCreateBranch = false,
    HistorySourceSizeSummary? sizeSummary = null)
    : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private bool _isAdvanced;
    public bool IsAdvanced { get => _isAdvanced; set => SetProperty(ref _isAdvanced, value); }
    public RunId RunId => runId;
    public string AutomationIdentity => $"{runId}_{result.SourceId}";
    public RepresentationId? RepresentationId => sizeSummary?.RepresentationId;
    public BackupSizeViewModel Sizes { get; } = new(sizeSummary?.Statistics, sizeSummary?.BackupType ?? HistoryBackupType.Unknown);
    public SourceId SourceId => result.SourceId;
    public VersionId? VersionId => result.VersionId;
    public CheckpointId? CheckpointId => result.CheckpointId;
    public bool CanRestore => VersionId is not null && result.Outcome is BackupRunSourceOutcome.Captured or BackupRunSourceOutcome.Reused;
    public bool CanCreateBranch => canCreateBranch;
    public string BranchName => branchName ?? I18n.GetString("History_Branch_None");
    public string VersionDisplay => VersionId is { } version ? I18n.Format("History_Run_Version", version.ToString()[..8]) : string.Empty;
    public string BranchDisplay => I18n.Format("History_Run_HistoricalBranch", BranchName);
    public string Name => sourceName ?? I18n.GetString("History_SourceUnavailable");
    public string StatusText => result.Outcome switch
    {
        BackupRunSourceOutcome.Captured => I18n.GetString("History_Run_SourceNewArchive"),
        BackupRunSourceOutcome.Reused => I18n.GetString("History_Run_SourceReused"),
        BackupRunSourceOutcome.Failed => I18n.GetString("History_Run_SourceFailed"),
        BackupRunSourceOutcome.Unavailable => I18n.GetString("History_Run_SourceUnavailable"),
        BackupRunSourceOutcome.CarriedForward => I18n.GetString("History_Run_SourceCarriedForward"),
        _ => result.Outcome.ToString()
    };
    public string Detail => result.Outcome is BackupRunSourceOutcome.Failed or BackupRunSourceOutcome.Unavailable
        ? I18n.GetString("History_SourceNeedsAttention") : string.Empty;
}

public sealed class BranchViewItem(BranchSummary summary, HistoryCheckoutPlan? checkoutPlan)
{
    public BranchSummary Summary => summary;
    private HistoryCheckoutPlan? _checkoutPlan = checkoutPlan;
    public bool IsAssessed { get; private set; } = checkoutPlan is not null;
    public bool HasCheckoutTarget => summary.HasCheckoutTarget;
    public void SetAssessment(HistoryCheckoutPlan? plan) { _checkoutPlan = plan; IsAssessed = true; }
    public SourceId SourceId => summary.SourceId;
    public BranchId BranchId => summary.BranchId;
    public string Name => summary.Name;
    public string DisplayName => summary.IsActive
        ? I18n.Format("History_Branch_ActiveNameFormat", summary.Name)
        : summary.Name;
    public bool IsActive => summary.IsActive;
    public bool IsDeleted => summary.IsDeleted;
    public bool IsMultiTip => summary.IsMultiTip;
    public bool IsUnborn => summary.IsUnborn;
    public HistoryCheckoutReadiness CheckoutReadiness => summary.IsMultiTip
        ? HistoryCheckoutReadiness.BranchReconciliationRequired
        : _checkoutPlan?.Readiness ?? HistoryCheckoutReadiness.Blocked;
    public string CheckoutStatusText => !HasCheckoutTarget ? I18n.GetString("History_BranchEmpty") : !IsAssessed && !IsMultiTip ? I18n.GetString("History_BranchAssessing") : CheckoutReadiness switch
    {
        HistoryCheckoutReadiness.Ready => I18n.GetString("History_CheckoutReadiness_Ready"),
        HistoryCheckoutReadiness.PreparationRequired => I18n.GetString("History_CheckoutReadiness_PreparationRequired"),
        HistoryCheckoutReadiness.ProtectionRequired => I18n.GetString("History_CheckoutReadiness_ProtectionRequired"),
        HistoryCheckoutReadiness.ConfigurationMappingRequired => I18n.GetString("History_CheckoutReadiness_ConfigurationMappingRequired"),
        HistoryCheckoutReadiness.ConfigurationBoundaryChangeRequired => I18n.GetString("History_CheckoutReadiness_ConfigurationBoundaryChangeRequired"),
        HistoryCheckoutReadiness.ExactRepresentationUnavailable => I18n.GetString("History_CheckoutReadiness_ExactRepresentationUnavailable"),
        HistoryCheckoutReadiness.BranchReconciliationRequired => I18n.GetString("History_CheckoutReadiness_BranchReconciliationRequired"),
        HistoryCheckoutReadiness.StalePlan => I18n.GetString("History_CheckoutReadiness_StalePlan"),
        HistoryCheckoutReadiness.CoordinatorUnavailable => I18n.GetString("History_CheckoutReadiness_CoordinatorUnavailable"),
        _ => I18n.GetString("History_CheckoutReadiness_Blocked")
    };
    public string CheckoutDiagnostic => _checkoutPlan?.Diagnostic ?? CheckoutStatusText;
    public bool CanStartCheckout => IsAssessed && !(summary.IsActive && summary.IsWorkspaceAnchoredAtTip)
        && summary.HasCheckoutTarget
        && CheckoutReadiness is HistoryCheckoutReadiness.Ready
            or HistoryCheckoutReadiness.PreparationRequired
            or HistoryCheckoutReadiness.ProtectionRequired
            or HistoryCheckoutReadiness.ConfigurationMappingRequired
            or HistoryCheckoutReadiness.ConfigurationBoundaryChangeRequired
            or HistoryCheckoutReadiness.StalePlan;
    public bool CanReconcile => summary.IsMultiTip;
    public bool CanRename => summary.CanRename;
    public bool CanDelete => summary.CanDelete;
    public IReadOnlyList<BranchUpdate> Tips => summary.Tips;
}

public sealed class SafetySnapshotViewItem(SafetySnapshotProjection projection)
{
    public SafetySnapshotId SnapshotId => projection.Snapshot.SnapshotId;

    public string DisplayName => $"{UserDisplayFormatter.LongDateTime(projection.Snapshot.CreatedAtUtc.ToLocalTime())} · {I18n.GetString("History_SafetyReason_" + projection.Snapshot.Reason)}";
}
