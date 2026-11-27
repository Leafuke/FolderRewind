using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class CloudSetupViewModel
{
    private CloudRepositoryDiscoveryTarget? _discoveryTarget;
    private CloudDiscoveryCatalog? _discoveryCatalog;
    private int _repositoryPage;
    private int _selectedRepositoryIndex = -1;
    private bool _updatingRepositoryRows;

    public ObservableCollection<string> RecoveryRepositories { get; } = [];
    public bool RefreshRecoveryAutomatically { get; set; }
    public int SelectedRepositoryIndex
    {
        get => _selectedRepositoryIndex;
        set
        {
            if (_updatingRepositoryRows || !SetProperty(ref _selectedRepositoryIndex, value)) return;
            // 仓库选择改变后，旧版本预览不能继续确认。
            _revision++;
            _request?.Cancel();
            InvalidateAnalysis();
            NotifyRecoveryActions();
        }
    }

    internal DiscoveredCloudRepository? SelectedRecoveryRepository
    {
        get
        {
            var index = _repositoryPage * OnboardingOperationBudgets.RemoteBatch + _selectedRepositoryIndex;
            return _selectedRepositoryIndex >= 0 && _discoveryCatalog is { } catalog && index < catalog.Repositories.Length
                ? catalog.Repositories[index] : null;
        }
    }

    private int RecoveryPageCount => ((_discoveryCatalog?.Repositories.Length ?? 0) + OnboardingOperationBudgets.RemoteBatch - 1)
        / OnboardingOperationBudgets.RemoteBatch;
    public bool CanAnalyzeRecovery => CanEdit && SelectedRecoveryRepository is not null;
    public bool CanPageRecovery => RecoveryPageCount > 1;
    public bool CanAdvanceRecoveryPage => CanEdit && _repositoryPage + 1 < RecoveryPageCount;
    public bool CanReturnRecoveryPage => CanEdit && _repositoryPage > 0;
    public string RecoveryPageSummary => I18n.Format("CloudRecovery_PageSummary", _repositoryPage + 1, RecoveryPageCount);

    public string DiscoveryCatalogStatus
    {
        get
        {
            if (_discoveryCatalog is not { } catalog) return "";
            var succeededAt = LastDiscoverySuccess("CloudRecovery_LastDirectoryRefresh", catalog.LastSucceededAtUtc);
            if (catalog.Failure == CloudDiscoveryFailure.None) return succeededAt;
            var cached = catalog.Repositories.Length == 0 ? "" : "\n" + I18n.GetString("CloudRecovery_PreviousProjects");
            return DiscoveryFailureMessage(catalog.Failure) + cached + succeededAt;
        }
    }
    public bool HasDiscoveryCatalogStatus => DiscoveryCatalogStatus.Length > 0;

    private void NotifyRecoveryActions()
    {
        OnPropertyChanged(nameof(CanAnalyzeRecovery));
        OnPropertyChanged(nameof(CanPageRecovery));
        OnPropertyChanged(nameof(CanAdvanceRecoveryPage));
        OnPropertyChanged(nameof(CanReturnRecoveryPage));
        OnPropertyChanged(nameof(RecoveryPageSummary));
    }

    private void ResetDiscovery()
    {
        _discoveryTarget = null;
        _discoveryCatalog = null;
        UpdateRecoveryRows(0, -1);
        OnPropertyChanged(nameof(DiscoveryCatalogStatus));
        OnPropertyChanged(nameof(HasDiscoveryCatalogStatus));
    }

    public void TurnRecoveryPage(int direction)
    {
        var page = _repositoryPage + direction;
        if (!CanEdit || page < 0 || page >= RecoveryPageCount || page == _repositoryPage) return;
        if (SelectedRecoveryRepository is not null)
        {
            _revision++;
            InvalidateAnalysis();
        }
        UpdateRecoveryRows(page, -1);
    }

    private void ApplyCatalog(CloudDiscoveryCatalog catalog)
    {
        var selected = SelectedRecoveryRepository;
        _discoveryCatalog = catalog;
        var index = selected is null ? -1 : Array.FindIndex(catalog.Repositories, item => item.ConfigId == selected.ConfigId);
        var page = Math.Clamp(_repositoryPage, 0, Math.Max(0, RecoveryPageCount - 1));
        if (index >= 0) page = index / OnboardingOperationBudgets.RemoteBatch;
        else if (selected is not null)
        {
            _revision++;
            InvalidateAnalysis();
        }
        UpdateRecoveryRows(page, index >= 0 ? index % OnboardingOperationBudgets.RemoteBatch : -1);
        OnPropertyChanged(nameof(DiscoveryCatalogStatus));
        OnPropertyChanged(nameof(HasDiscoveryCatalogStatus));
    }

    private void UpdateRecoveryRows(int page, int selectedIndex)
    {
        _repositoryPage = page;
        var labels = (_discoveryCatalog?.Repositories ?? [])
            .Skip(page * OnboardingOperationBudgets.RemoteBatch).Take(OnboardingOperationBudgets.RemoteBatch)
            .Select(RepositoryLabel).ToArray();
        _updatingRepositoryRows = true;
        try
        {
            if (!RecoveryRepositories.SequenceEqual(labels))
            {
                RecoveryRepositories.Clear();
                foreach (var label in labels) RecoveryRepositories.Add(label);
            }
            _selectedRepositoryIndex = selectedIndex;
            OnPropertyChanged(nameof(SelectedRepositoryIndex));
        }
        finally { _updatingRepositoryRows = false; }
        NotifyRecoveryActions();
    }

    private static string RepositoryLabel(DiscoveredCloudRepository repository)
    {
        var id = repository.ConfigId.Value;
        var shortId = id[..Math.Min(12, id.Length)];
        return repository.DisplayName is { } name && repository.LatestVersionUtc is { } latest
            ? I18n.Format("CloudRecovery_NamedOption", name, UserDisplayFormatter.LongDateTime(latest.LocalDateTime), shortId)
            : I18n.Format("CloudRecovery_UnnamedOption", shortId);
    }

    private CloudRepositoryDiscoveryTarget CurrentDiscoveryTarget(RcloneExecutionContext context)
    {
        var selected = _profiles.Find(p => p.Id == _selectedProfileId);
        if (selected is not null && (!ConfigService.CurrentConfig.CloudConnections.Any(p => p.Id == selected.Id && p.ProfileRevision == selected.ProfileRevision)))
        {
            ClearOutdatedDiscovery();
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        }
        return CloudRepositoryDiscoveryTarget.FromConnection(context, selected?.Id, selected?.ProfileRevision);
    }

    private void ClearOutdatedDiscovery()
    {
        if (_discoveryTarget is null) return;
        _revision++;
        ResetDiscovery();
        InvalidateAnalysis();
    }

    private RcloneExecutionContext CreateDiscoveryContext()
    {
        try { return CreateContext(); }
        catch { ClearOutdatedDiscovery(); throw; }
    }

    internal async Task<bool> TryUseCachedRecoveryLocationAsync(CancellationToken token)
    {
        if (!RecoveryMode || !IsRecovery) return false;
        using var context = CreateDiscoveryContext();
        var target = CurrentDiscoveryTarget(context);
        var revision = _revision;
        var discovery = new CloudRepositoryDiscoveryService(ConfigService.ConfigDirectory);
        var catalog = await discovery.LoadAsync(target, token);
        if (_disposed || revision != _revision || catalog.Repositories.Length == 0) return false;
        WizardStep = 4;
        Message = I18n.GetString("CloudRecovery_CachedLocation");
        return true;
    }

    private RcloneCloudRepositoryDiscoveryReader GetDiscoveryReader(RcloneExecutionContext context)
    {
        var dependsOnOpenList = DependsOnOpenList;
        return new(context, token => OpenListRuntimeService.AcquireForConnectionAsync(dependsOnOpenList, token));
    }

    public async Task DiscoverRepositoriesAsync(CancellationToken token)
    {
        var revision = _revision;
        using var context = CreateDiscoveryContext();
        var target = CurrentDiscoveryTarget(context);
        if (_discoveryTarget != target)
        {
            ResetDiscovery();
            InvalidateAnalysis();
            _discoveryTarget = target;
        }
        var discovery = new CloudRepositoryDiscoveryService(ConfigService.ConfigDirectory);
        var catalog = await discovery.LoadAsync(target, token);
        if (!StillCurrent()) return;
        ApplyCatalog(catalog);
        var refreshing = true;
        try
        {
            var progress = new Progress<CloudDiscoveryCatalog>(batch =>
            {
                if (refreshing && StillCurrent()) ApplyCatalog(batch);
            });
            var reader = GetDiscoveryReader(context);
            catalog = await Task.Run(() => discovery.RefreshAsync(target, reader, progress, token), token);
            if (!StillCurrent()) return;
            ApplyCatalog(catalog);
            Message = catalog.Repositories.Length > 0 ? I18n.GetString("CloudRecovery_SelectRepository")
                : catalog.Failure == CloudDiscoveryFailure.None ? I18n.GetString("CloudRecovery_NoProjects") : "";
            var needsConnection = catalog.Failure is CloudDiscoveryFailure.Authentication or CloudDiscoveryFailure.Permission or CloudDiscoveryFailure.ConnectionChanged;
            RecordCheck("cloud.discovery", needsConnection ? OnboardingCheckState.NeedsInput : OnboardingCheckState.Unknown,
                DiscoveryCatalogStatus);
        }
        finally { refreshing = false; }

        bool StillCurrent() => !_disposed && !token.IsCancellationRequested && revision == _revision && _discoveryTarget == target;
    }

    public async Task AnalyzeRepositoryAsync(CancellationToken token)
    {
        if (SelectedRecoveryRepository is not { } repository)
            throw new InvalidOperationException(I18n.GetString("CloudRecovery_SelectRepository"));
        var revision = _revision;
        using var context = CreateDiscoveryContext();
        var target = CurrentDiscoveryTarget(context);
        if (_discoveryTarget != target) throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        var discovery = new CloudRepositoryDiscoveryService(ConfigService.ConfigDirectory);
        var reader = GetDiscoveryReader(context);
        var result = await Task.Run(() => discovery.OpenAsync(target, repository, reader, token,
            () => EnqueueOnUiThread(() =>
            {
                if (!_disposed && revision == _revision && !token.IsCancellationRequested)
                    Message = I18n.GetString("CloudRecovery_RebuildingIndex");
            })), token);
        try
        {
            if (_disposed || token.IsCancellationRequested || revision != _revision || _discoveryTarget != target
                || SelectedRecoveryRepository?.ConfigId != repository.ConfigId) return;
            VersionId? previousVersion = SelectedVersionIndex >= 0 && SelectedVersionIndex < _versions.Count
                ? _versions[SelectedVersionIndex] : null;
            InvalidateAnalysis();
            _revision++;
            _analysis = result.Runtime;
            _analysisRevision = context.RevisionEvidence;
            _analysisFolder = repository.Folder;
            foreach (var version in result.Versions)
            {
                _versions.Add(version.VersionId);
                Versions.Add(version.SourceDescriptorSnapshot.DisplayName + " · "
                    + UserDisplayFormatter.LongDateTime(version.CreatedAtUtc.LocalDateTime));
            }
            if (previousVersion is { } versionId) SelectedVersionIndex = _versions.IndexOf(versionId);
            Message = I18n.Format("CloudRecovery_HistorySummary", Versions.Count) + "\n" + repository.ConfigId
                + LastDiscoverySuccess("CloudRecovery_LastHistoryRefresh", result.Observation.LastSucceededAtUtc);
            if (result.Observation.Failure != CloudDiscoveryFailure.None)
                Message = DiscoveryFailureMessage(result.Observation.Failure)
                    + (Versions.Count == 0 ? "" : "\n" + I18n.GetString("CloudRecovery_PreviousVersions")) + "\n" + Message;
            var needsConnection = result.Observation.Failure is CloudDiscoveryFailure.Authentication
                or CloudDiscoveryFailure.Permission or CloudDiscoveryFailure.ConnectionChanged;
            RecordCheck("cloud.discovery.history", needsConnection ? OnboardingCheckState.NeedsInput : OnboardingCheckState.Unknown, Message);
        }
        finally { if (!ReferenceEquals(_analysis, result.Runtime)) await result.DisposeAsync(); }
    }

    private static string LastDiscoverySuccess(string resource, DateTimeOffset? at)
        => at is { } value ? "\n" + I18n.Format(resource, UserDisplayFormatter.LongDateTime(value.LocalDateTime)) : "";

    private static string DiscoveryFailureMessage(CloudDiscoveryFailure failure) => failure switch
    {
        CloudDiscoveryFailure.Authentication => CloudFailurePresentation.Message("Authentication"),
        CloudDiscoveryFailure.Permission => CloudFailurePresentation.Message("Permission"),
        CloudDiscoveryFailure.Offline => CloudFailurePresentation.Message("Offline"),
        CloudDiscoveryFailure.Timeout => CloudFailurePresentation.Message("Timeout"),
        CloudDiscoveryFailure.ConnectionChanged => I18n.GetString("CloudSetup_ConnectionChanged"),
        _ => I18n.GetString("CloudRecovery_Discovery" + failure)
    };
}
