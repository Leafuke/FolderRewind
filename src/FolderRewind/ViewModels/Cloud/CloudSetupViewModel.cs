using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Cloud;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;

namespace FolderRewind.ViewModels;

public sealed record CloudJobDisplay(string JobId, string Summary, string Detail, string TechnicalDetails);

public sealed partial class CloudSetupViewModel : ViewModelBase, IDisposable
{
    private readonly CloudSetupSaveSession _saveSession = new();
    private readonly CloudSetupCoordinator _saveCoordinator;
    public CloudSetupViewModel() : this(null) { }
    internal CloudSetupViewModel(CloudSettings? draft)
    {
        IsDraftLocationPicker = draft is not null;
        _saveCoordinator = new(new CloudSetupPersistence(ValidateReauthenticationBindings, draft));
    }
    internal bool IsDraftLocationPicker { get; }
    internal bool IsPersistentConnection => _manageConnection || IsDraftLocationPicker;
    internal CloudSetupSaveResult? LastSaveResult { get; private set; }
    private BackupConfig? _config;
    private bool _manageConnection;
    private CloudConnectionProfile? _editingProfile;
    private string? _selectedProfileId;
    private string _importedFrom = "", _connectionName = "";
    private bool _shareConnection, _dependsOnOpenList;
    private readonly List<CloudConnectionProfile> _profiles = [];
    public ObservableCollection<string> ConnectionProfiles { get; } = [];
    private int _selectedProfileIndex = -1;
    public int SelectedProfileIndex
    {
        get => _selectedProfileIndex;
        set
        {
            if (_saveSession.PersistenceUncertain) { Message = I18n.GetString("CloudWizard_SaveUncertain"); return; }
            if (!SetProperty(ref _selectedProfileIndex, value) || value < 0 || value >= _profiles.Count) return;
            var profile = _profiles[value];
            if (_owned is not null && _owned.ConfigPath != profile.CredentialReference) ReleaseOwnedCredentials();
            _saveSession.Select(profile, _manageConnection);
            if (_manageConnection) _editingProfile = profile;
            _selectedProfileId = profile.Id; ConfigPath = profile.CredentialReference;
            Executable = PathExecutable(profile.ExecutablePath); WorkingDirectory = profile.WorkingDirectory;
            RemoteRoot = profile.RemoteName + ":" + (_config?.Cloud.RemotePathSuffix ?? "");
            ConnectionName = profile.DisplayName; ShareConnection = profile.Scope == CloudConnectionScope.Shared;
            _importedFrom = profile.ImportedFromReference;
            DependsOnOpenList = profile.DependsOnLocalOpenList;
        }
    }
    private static string PathExecutable(string value) => System.IO.Path.IsPathFullyQualified(value)
        ? value : ConfigService.CurrentConfig.GlobalSettings.RcloneExecutablePath;
    public string ConnectionName { get => _connectionName; set { if (SetProperty(ref _connectionName, value)) OnPropertyChanged(nameof(LocationSummary)); } }
    public bool ShareConnection { get => _shareConnection; set => SetProperty(ref _shareConnection, value); }
    public bool DependsOnOpenList { get => _dependsOnOpenList; set { if (SetProperty(ref _dependsOnOpenList, value)) Invalidate(); } }
    public bool CanSaveConnection => _config is not null || _manageConnection;
    public bool HasHistoryActions => !_manageConnection;
    public string SaveImpactMessage
    {
        get
        {
            var parts = new List<string>();
            if (_config?.Cloud.LegacyConversionRequired == true) parts.Add(I18n.GetString("CloudConnection_LegacyConversionRequired"));
            if (_config is not null && !_manageConnection && _config.Cloud.ConnectionProfileId is { } priorId)
            {
                var previous = CloudConnectionCatalog.RemoteRoot(ConfigService.CurrentConfig, _config);
                if (previous != RemoteRoot || priorId != _saveSession.ProfileId)
                {
                    var priorProfile = ConfigService.CurrentConfig.CloudConnections.FirstOrDefault(p => p.Id == priorId);
                    var oldLocation = priorProfile is null ? I18n.GetString("CloudWizard_NoConnection")
                        : priorProfile.DisplayName + " · " + (string.IsNullOrEmpty(_config.Cloud.RemotePathSuffix)
                            ? I18n.GetString("CloudLocation_Root") : _config.Cloud.RemotePathSuffix);
                    parts.Add(I18n.Format("CloudPublication_MoveNotice", oldLocation, LocationSummary));
                }
            }
            var profile = _editingProfile ?? _profiles.FirstOrDefault(p => p.Id == _selectedProfileId);
            if (profile is not null && (ConfigPath != profile.CredentialReference || RemoteRoot.Split(':', 2)[0] != profile.RemoteName
                || (_writableEvidence ?? _readableEvidence) is { Length: > 64 } proof && profile.VerificationEvidence.Length > 64
                    && proof[..64] != profile.VerificationEvidence[..64]))
            {
                var affected = ConfigService.CurrentConfig.CloudConnections.Where(p => p.Id == profile.Id
                    || CloudConnectionCatalog.SameCredentialStorage(p.CredentialReference, profile.CredentialReference)).Select(p => p.Id).ToHashSet();
                var projects = ConfigService.CurrentConfig.BackupConfigs.Where(p => p.Cloud.ConnectionProfileId is { } id && affected.Contains(id)).Select(p => p.Name).ToArray();
                if (projects.Length > 0) parts.Add(I18n.Format("CloudConnections_AuthenticationImpact", projects.Length) + "\n" + string.Join(", ", projects));
            }
            return string.Join("\n\n", parts);
        }
    }
    private OwnedRcloneConnection? _owned;
    private CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _request;
    private CancellationTokenSource? _durableOperation;
    private TaskCompletionSource<bool>? _requestFinished;
    private long _revision;
    private string _executable = "", _configPath = "", _remote = "", _message = "", _working = "";
    private bool _busy, _saved;
    private HistoryRuntime? _analysis;
    private string? _analysisRevision;
    private string? _analysisFolder;
    private TaskCompletionSource<bool>? _restoreFinished;
    private IDisposable? _jobSubscription;
    private bool _jobsRefreshing, _jobsRefreshAgain;
    public ObservableCollection<CloudJobDisplay> Jobs { get; } = [];
    private int _selectedJobIndex = -1;
    public int SelectedJobIndex { get => _selectedJobIndex; set => SetProperty(ref _selectedJobIndex, value); }
    private string? _inspectionEvidence;
    private string? _readableEvidence, _writableEvidence;
    private int _nextDirectoryOffset = -1;
    public bool CanBrowseMore => !IsBusy && _nextDirectoryOffset >= 0;
    private bool _restoring, _disposed;
    private long _diagnosticRevision;
    public ObservableCollection<OnboardingDiagnosticItem> Diagnostics { get; } = [];
    private void RecordCheck(string code, OnboardingCheckState state, string message)
    {
        if (_disposed) return;
        MessageState = state;
        OnPropertyChanged(nameof(MessageState));
        OnPropertyChanged(nameof(MessageSeverity)); OnPropertyChanged(nameof(HasRepair)); OnPropertyChanged(nameof(ShowConnectionRepair));
        _diagnosticRevision = _revision;
        var context = new OnboardingRepairContext(_config?.Id ?? "", "", _config is null ? "" : NativeHistoryConfigLease.Signature(_config), DateTimeOffset.UtcNow);
        while (Diagnostics.Count >= OnboardingOperationBudgets.RecentDiagnostics) Diagnostics.RemoveAt(0);
        Diagnostics.Add(new(new(code, state, message, context.CheckedAtUtc, []), context));
    }
    public bool IsProject => _config is not null && !_manageConnection;
    public bool IsRecovery => _config is null && !_manageConnection;
    private readonly List<RcloneRemoteOption> _remotes = [];
    private readonly List<VersionId> _versions = [];
    public ObservableCollection<string> Remotes { get; } = [];
    public ObservableCollection<string> Directories { get; } = [];
    public ObservableCollection<string> Versions { get; } = [];
    private bool _targetUnavailable;
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanEditConnection)); OnPropertyChanged(nameof(CanBrowseMore)); OnPropertyChanged(nameof(CanUpload)); OnPropertyChanged(nameof(CanUploadSelected)); OnPropertyChanged(nameof(CanManageCurrentConnection)); NotifyRecoveryActions(); } }
    public bool CanEdit => !IsBusy && !_disposed && !_targetUnavailable;
    public bool CanManageCurrentConnection => CanEdit && BoundProfile() is not null;
    internal CloudConnectionProfile? BoundProfile()
    {
        var project = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(p => p.Id == ProjectId);
        return CloudConnectionNavigationPolicy.FindProfile(ConfigService.CurrentConfig.CloudConnections, project?.Cloud.ConnectionProfileId);
    }
    public bool CanEditConnection => CanEdit && !_saveSession.PersistenceUncertain;
    public bool CanUploadSelected => CanUpload && SelectedVersionIndex >= 0 && SelectedVersionIndex < _versions.Count;
    public bool CanUpload => IsProject && CanEdit && _saved && _config?.Cloud.WritableEvidence.Length > 0;
    public OnboardingCheckState MessageState { get; private set; } = OnboardingCheckState.Unknown;
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public bool HasDirectories => Directories.Count > 0;
    public string Message { get => _message; set { if (SetProperty(ref _message, value)) OnPropertyChanged(nameof(HasMessage)); } }
    public string Executable { get => _executable; set { if (SetProperty(ref _executable, value)) Invalidate(); } }
    public string ConfigPath { get => _configPath; set { if (SetProperty(ref _configPath, value)) { _inspectionEvidence = null; Invalidate(); } } }
    public string WorkingDirectory { get => _working; set { if (SetProperty(ref _working, value)) Invalidate(); } }
    public string RemoteRoot { get => _remote; set { if (SetProperty(ref _remote, value)) { Invalidate(); OnPropertyChanged(nameof(RelativeDirectory)); OnPropertyChanged(nameof(LocationSummary)); } } }
    private int _selectedVersionIndex = -1;
    public int SelectedVersionIndex { get => _selectedVersionIndex; set { if (SetProperty(ref _selectedVersionIndex, value)) OnPropertyChanged(nameof(CanUploadSelected)); } }
    private int _selectedRemoteIndex = -1;
    public int SelectedRemoteIndex
    {
        get => _selectedRemoteIndex;
        set { SetProperty(ref _selectedRemoteIndex, value); if (value >= 0 && value < _remotes.Count) RemoteRoot = RemoteWithPreservedSuffix(_remotes[value].Name); }
    }
    public async Task InitializeAsync(string id, CancellationToken token = default, bool manageConnection = false, string? profileId = null)
    { await InitializeWithResultAsync(id, token, manageConnection, profileId); }
    internal async Task<CloudSetupInitializationState> InitializeWithResultAsync(string id, CancellationToken token = default, bool manageConnection = false, string? profileId = null)
    {
        if (_disposed) return CloudSetupInitializationState.Canceled;
        _manageConnection = manageConnection;
        _targetUnavailable = false;
        IsBusy = true;
        _requestFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            _editingProfile = profileId is null ? null : CloudConnectionNavigationPolicy.FindProfile(ConfigService.CurrentConfig.CloudConnections, profileId);
            if (profileId is not null && _editingProfile is null)
                throw RcloneConnectionDiagnostics.CredentialFailure(CredentialFailureReason.MissingProfile, CredentialFailureStage.Initialize);
#if CLOUD_CREDENTIAL_UI_ACCEPTANCE
            await Services.Development.CloudCredentialUiAcceptance.PauseInitializationAsync(linked.Token);
#endif
            await InitializeCoreAsync(id, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (profileId is not null && CloudConnectionNavigationPolicy.FindProfile(ConfigService.CurrentConfig.CloudConnections, profileId) is null)
                throw RcloneConnectionDiagnostics.CredentialFailure(CredentialFailureReason.MissingProfile, CredentialFailureStage.Initialize);
            return CloudSetupInitializationState.Ready;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { return CloudSetupInitializationState.Canceled; }
        catch (Exception ex)
        {
            _targetUnavailable = profileId is not null && CloudConnectionNavigationPolicy.FindProfile(ConfigService.CurrentConfig.CloudConnections, profileId) is null
                || id.Length != 0 && (_config is null || !ConfigService.CurrentConfig.BackupConfigs.Any(p => p.Id == _config.Id));
            if (!_disposed) { _saved = false; ReportConnectionFailure(ex); }
            return _targetUnavailable ? CloudSetupInitializationState.TargetUnavailable : CloudSetupInitializationState.NeedsCredentialRepair;
        }
        finally { if (!_disposed) IsBusy = false; _requestFinished.TrySetResult(true); }
    }

    private async Task InitializeCoreAsync(string id, CancellationToken token)
    {
        ActivateEnvironment();
        _config = string.IsNullOrEmpty(id) ? null : ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(c => new HistoryConfigId(id).Matches(c.Id));
        _profiles.Clear(); ConnectionProfiles.Clear();
        foreach (var profile in ConfigService.CurrentConfig.CloudConnections.Where(p => _manageConnection || p.Scope == CloudConnectionScope.Shared
            || id.Length != 0 && new HistoryConfigId(id).Matches(p.OwnerProjectId)))
        { _profiles.Add(profile); ConnectionProfiles.Add(profile.DisplayName + " · " + I18n.GetString(profile.Scope == CloudConnectionScope.Shared ? "CloudConnections_Shared" : "CloudConnections_Project")); }
        OnPropertyChanged(nameof(CanSaveConnection)); OnPropertyChanged(nameof(HasHistoryActions));
        ShareConnection = _manageConnection;
        if (!string.IsNullOrEmpty(id) && _config is null)
        {
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        }
        if (_manageConnection)
        {
            Executable = ConfigService.CurrentConfig.GlobalSettings.RcloneExecutablePath;
            ConnectionName = _config?.Name ?? ""; ShareConnection = _config is null;
            if (_editingProfile is not null) SelectedProfileIndex = _profiles.FindIndex(p => p.Id == _editingProfile.Id);
            OnPropertyChanged(nameof(IsProject)); OnPropertyChanged(nameof(IsRecovery));
            return;
        }
        if (_config is null)
        {
            Executable = ConfigService.CurrentConfig.GlobalSettings.RcloneExecutablePath;
            RemoteRoot = "";
            Message = I18n.GetString("CloudRecovery_TemporaryContext");
            OnPropertyChanged(nameof(IsProject)); OnPropertyChanged(nameof(IsRecovery));
            if (_editingProfile is not null) SelectedProfileIndex = _profiles.FindIndex(p => p.Id == _editingProfile.Id);
            return;
        }
        Message = I18n.GetString("CloudSetup_CredentialMigrating");
        var originalPath = ConfigService.CurrentConfig.CloudConnections.SingleOrDefault(p => p.Id == _config.Cloud.ConnectionProfileId)?.CredentialReference ?? "";
        await ConfigService.WaitForRcloneCredentialMigrationAsync(originalPath, token, allowUncertain: true);
        token.ThrowIfCancellationRequested();
        _config = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(c => new HistoryConfigId(id).Matches(c.Id))
            ?? throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        _executable = CloudSyncService.GetEffectiveExecutablePath(_config);
        _configPath = ""; _working = ""; _remote = "";
        ConnectionName = _config.Name;
        if (_profiles.FirstOrDefault(p => p.Id == _config.Cloud.ConnectionProfileId) is { } initialProfile)
        {
            _saveSession.Select(initialProfile, false);
            _selectedProfileId = initialProfile.Id; _selectedProfileIndex = _profiles.IndexOf(initialProfile);
            ConnectionName = initialProfile.DisplayName; ShareConnection = initialProfile.Scope == CloudConnectionScope.Shared;
            DependsOnOpenList = initialProfile.DependsOnLocalOpenList; _importedFrom = initialProfile.ImportedFromReference;
            _configPath = initialProfile.CredentialReference; _executable = PathExecutable(initialProfile.ExecutablePath);
            _working = initialProfile.WorkingDirectory; _remote = initialProfile.RemoteName + ":" + _config.Cloud.RemotePathSuffix;
            OnPropertyChanged(nameof(SelectedProfileIndex));
        }
        _saved = !string.IsNullOrWhiteSpace(_configPath);
        Message = I18n.GetString("CloudSetup_InitialState");
        OnPropertyChanged(nameof(Executable)); OnPropertyChanged(nameof(ConfigPath)); OnPropertyChanged(nameof(RemoteRoot)); OnPropertyChanged(nameof(WorkingDirectory));
        OnPropertyChanged(nameof(IsProject)); OnPropertyChanged(nameof(IsRecovery));
        if (_saved)
        {
            using var context = CreateContext(); _inspectionEvidence = context.RevisionEvidence;
            await RestoreConnectionObservationAsync(context, token);
            Message = "";
        }
        if (ConfigService.GetRcloneCredentialMigrationError(originalPath) is { } error)
        {
            _saved = false;
            ReportConnectionFailure(error);
        }
        if (!IsDraftLocationPicker && _config.StorageMode == BackupStorageMode.VersionHistory) await RefreshJobsAsync(token);
    }
    private void Invalidate(bool cancelCurrent = true)
    {
        _flow.TargetChanged();
        CancelLocalBindingRepair();
        ConnectionCheckSummary = I18n.GetString("CloudStatus_CheckUnknown"); OnPropertyChanged(nameof(ConnectionCheckSummary));
        MessageState = OnboardingCheckState.Unknown; OnPropertyChanged(nameof(MessageState)); OnPropertyChanged(nameof(MessageSeverity)); OnPropertyChanged(nameof(HasRepair)); OnPropertyChanged(nameof(ShowConnectionRepair));
        _revision++; if (cancelCurrent) _request?.Cancel(); _saved = false;
        OnPropertyChanged(nameof(CanUpload)); OnPropertyChanged(nameof(CanUploadSelected));
        _readableEvidence = null; _writableEvidence = null;
        ResetDiscovery();
        InvalidateAnalysis();
        _nextDirectoryOffset = -1; OnPropertyChanged(nameof(CanBrowseMore));
        Directories.Clear(); OnPropertyChanged(nameof(HasDirectories)); Diagnostics.Clear();
        Message = I18n.GetString("CloudSetup_ConnectionChanged");
    }
    private void InvalidateAnalysis()
    {
        var previous = _analysis;
        _analysis = null; _analysisRevision = null; _analysisFolder = null;
        Versions.Clear(); _versions.Clear(); SelectedVersionIndex = -1;
        if (previous is not null)
            TaskObserver.Observe(DisposeAnalysisAsync(previous, _requestFinished?.Task, _restoreFinished?.Task), nameof(CloudSetupViewModel));
    }
    private static async Task DisposeAnalysisAsync(HistoryRuntime runtime, Task? request, Task? restore)
    {
        if (request is not null) await request;
        if (restore is not null) await restore;
        await runtime.DisposeAsync();
    }
    private RcloneExecutionContext CreateContext()
    {
        var context = new RcloneExecutionContext(Executable, ConfigPath, WorkingDirectory, RemoteRoot,
            ConfigService.RcloneTasksDirectory, CloudConnectionCatalog.IsManaged(ConfigPath));
        if (_inspectionEvidence is not null && !MatchesConnectionRevision(_inspectionEvidence, context))
        {
            context.Dispose();
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        }
        _inspectionEvidence ??= context.RevisionEvidence;
        return context;
    }
    private static bool MatchesConnectionRevision(string expected, RcloneExecutionContext context)
        => expected == context.RevisionEvidence || RcloneCredentialRefresh.AcceptsFrozenRevision(context.ConfigPath, expected, context.SourceBytes);
    public Task RunCheckAsync(Func<CancellationToken, Task> action) => RunCheckAsync(action, CloudCheckIntent.UseCurrentCredential);
    internal async Task RunCheckAsync(Func<CancellationToken, Task> action, CloudCheckIntent intent)
    {
        if (!CanEdit) return;
        IsBusy = true;
        _requestFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _request?.Dispose(); _request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            if (intent == CloudCheckIntent.UseCurrentCredential)
            {
                var originalPath = ConfigPath;
                var migratedPath = await ConfigService.WaitForRcloneCredentialMigrationAsync(originalPath, _request.Token, allowUncertain: true);
                _request.Token.ThrowIfCancellationRequested();
                if (originalPath == ConfigPath && migratedPath != originalPath)
                {
                    ConfigPath = migratedPath;
                    _request.Dispose();
                    _request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                }
                if (Path.IsPathFullyQualified(ConfigPath) && File.Exists(ConfigPath))
                    await RcloneCredentialRefresh.PrepareStoreAsync(ConfigPath, ConfigService.RcloneTasksDirectory, CloudConnectionCatalog.IsManaged(ConfigPath), _request.Token);
            }
            await action(_request.Token);
        }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                if (_request?.IsCancellationRequested == true) { Message = I18n.GetString("Common_Canceled"); RecordCheck("cloud.canceled", OnboardingCheckState.Unknown, Message); }
                else ReportConnectionFailure(new TimeoutException());
            }
        }
        catch (Exception ex) { if (!_lifetime.IsCancellationRequested) ReportConnectionFailure(ex); }
        finally { IsBusy = false; _requestFinished?.TrySetResult(true); }
    }
    internal void ReportConnectionFailure(Exception error)
    {
        if (error is CloudDiscoveryIndexException local)
        {
            FailureKind = "LocalIndex";
            OnPropertyChanged(nameof(FailureKind)); OnPropertyChanged(nameof(ShowConnectionRepair));
            Message = I18n.Format("CloudRecovery_IndexFailure", local.Message);
            RecordCheck("cloud.discovery.local-index", OnboardingCheckState.NeedsInput, Message);
            return;
        }
        _owned?.Preserve();
        RcloneCredentialDiagnosticReporter.Report(error, nameof(CloudSetupViewModel));
        if (error is InvalidDataException && (error.Message.StartsWith("[cloud.publication-", StringComparison.Ordinal)
            || error.Message.StartsWith("[cloud.history-conflict]", StringComparison.Ordinal)))
        {
            FailureKind = "Repository";
            OnPropertyChanged(nameof(FailureKind)); OnPropertyChanged(nameof(ShowConnectionRepair));
            Message = I18n.GetString("CloudPublication_HistoryMismatch");
            RecordCheck("cloud.history-conflict", OnboardingCheckState.NeedsInput, Message);
            return;
        }
        var code = RcloneConnectionDiagnostics.Code(error);
        var message = CloudCommandSecurity.Redact(error.Message);
        var wizardKey = error is CloudSetupInputException input ? input.ResourceKey : error.Message switch
        {
            "[openlist.initialization-input]" => "CloudWizard_InitializationInput",
            "[openlist.initialization-overlap]" => "CloudWizard_InitializationOverlap",
            "[openlist.initialization-version]" => "CloudWizard_InitializationVersion",
            "[openlist.initialization-port]" => "CloudWizard_InitializationPort",
            "[openlist.initialization-failed]" => "CloudWizard_InitializationFailed",
            _ => null
        };
        if (wizardKey is not null) message = I18n.GetString(wizardKey);
        RecordCheck(code, OnboardingCheckState.NeedsInput, message);
        FailureKind = error is CloudSetupInputException ? "Input" : CloudFailurePresentation.Kind(error);
        OnPropertyChanged(nameof(FailureKind)); OnPropertyChanged(nameof(ShowConnectionRepair));
        Message = wizardKey is not null || RcloneConnectionDiagnostics.Details(error)?.Reason is not (null or CredentialFailureReason.Other)
            ? message : CloudFailurePresentation.Message(FailureKind);
    }
    public void LoadRemotes()
    {
        var catalog = RcloneConnectionService.InspectRemotes(ConfigPath);
        Invalidate();
        _inspectionEvidence = catalog.RevisionEvidence;
        _selectedRemoteIndex = -1; OnPropertyChanged(nameof(SelectedRemoteIndex));
        _remotes.Clear(); _remotes.AddRange(catalog.Remotes);
        Remotes.Clear(); foreach (var remote in _remotes) Remotes.Add(remote.Name + " (" + remote.Backend + ")");
    }
    public async Task CreateWebDavAsync(string url, string user, string password, CancellationToken token, bool allowInsecure = false)
    {
        if (_saveSession.PersistenceUncertain) throw new InvalidOperationException(I18n.GetString("CloudWizard_SaveUncertain"));
        var connection = await RcloneConnectionService.CreateWebDavAsync(Executable, ConfigService.RcloneConnectionsDirectory, url, user, password, allowInsecure, token);
        if (_lifetime.IsCancellationRequested) { await connection.DisposeAsync(); return; }
        try { await ValidateCandidateAsync(connection, RemoteWithPreservedSuffix(CloudRemotePath.Split(connection.RemoteRoot).Remote), token); }
        catch { await connection.DisposeAsync(); throw; }
        if (!IsReauthenticating) BeginNewConnection();
        ReleaseOwnedCredentials(); _owned = connection;
        ConfigPath = connection.ConfigPath; RemoteRoot = RemoteWithPreservedSuffix(CloudRemotePath.Split(connection.RemoteRoot).Remote);
        LoadRemotes(); Message = I18n.GetString("CloudSetup_CredentialsCreated");
    }
    private async Task ValidateCandidateAsync(OwnedRcloneConnection candidate, string remote, CancellationToken token)
    {
        await RcloneCredentialRefresh.PrepareStoreAsync(candidate.ConfigPath, ConfigService.RcloneTasksDirectory, true, token);
        await Task.Run(() =>
        {
            using var context = new RcloneExecutionContext(Executable, candidate.ConfigPath, WorkingDirectory, remote, ConfigService.RcloneTasksDirectory, true);
        }, token);
    }
    public Task BrowseAsync(CancellationToken token) => BrowseCoreAsync(0, token);
    public Task BrowseMoreAsync(CancellationToken token) => _nextDirectoryOffset >= 0 ? BrowseCoreAsync(_nextDirectoryOffset, token) : Task.CompletedTask;
    private async Task BrowseCoreAsync(int offset, CancellationToken token)
    {
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(DependsOnOpenList, token);
        var revision = _revision;
        using var context = CreateContext();
        RemoteDirectoryResult result;
        try { result = await RcloneConnectionService.BrowseAsync(context, token, offset); }
        catch (Exception error) when (!token.IsCancellationRequested)
        { await ObserveConnectionAsync(context, false, false, CloudFailurePresentation.Kind(error)); throw; }
        if (revision != _revision || token.IsCancellationRequested || _lifetime.IsCancellationRequested) return;
        _inspectionEvidence = context.RevisionEvidence;
        _readableEvidence = context.TargetRevisionEvidence + "|" + RemoteRoot;
        await ObserveConnectionAsync(context, false, true);
        if (revision != _revision || token.IsCancellationRequested || _disposed) return;
        Directories.Clear(); foreach (var name in result.Names) Directories.Add(name);
        OnPropertyChanged(nameof(HasDirectories));
        _nextDirectoryOffset = result.NextOffset; OnPropertyChanged(nameof(CanBrowseMore));
        Message = I18n.GetString(result.NextOffset >= 0 ? "CloudSetup_DirectoryPage" : result.Truncated ? "CloudSetup_DirectoryBudgetReached" : "CloudSetup_ReadVerified");
        RecordCheck("cloud.access-verified", OnboardingCheckState.Ready, Message);
    }
    public async Task VerifyWriteAsync(CancellationToken token)
    {
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(DependsOnOpenList, token);
        var revision = _revision;
        using var context = CreateContext();
        var result = await RcloneConnectionService.VerifyWriteAsync(context, token);
        if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();
        if (result.RetainedObject is not null) NotificationService.ShowWarning(I18n.Format("CloudSetup_ProbeRetained", result.RetainedObject));
        if (revision != _revision || _lifetime.IsCancellationRequested) return;
        _inspectionEvidence = context.RevisionEvidence;
        _writableEvidence = result.ReadWriteVerified ? context.TargetRevisionEvidence + "|" + RemoteRoot : null;
        Message = I18n.GetString(result.ReadWriteVerified ? "CloudSetup_WriteVerifiedShort" : "CloudSetup_WriteFailedShort")
            + (result.RetainedObject is null ? "" : "\n" + I18n.GetString("CloudSetup_ProbeCleanup"));
        var details = CloudCommandSecurity.Redact(result.Diagnostic)
            + (result.RetainedObject is null ? "" : "\n" + I18n.Format("CloudSetup_ProbeRetained", result.RetainedObject));
        var code = result.Failure?.Code ?? (result.Diagnostic.StartsWith("[cloud.snapshot-unavailable]", StringComparison.Ordinal) ? "cloud.snapshot-unavailable" : "cloud.access-unconfirmed");
        if (result.Failure is { } failure) { _owned?.Preserve(); RcloneCredentialDiagnosticReporter.Report(failure, nameof(CloudSetupViewModel)); }
        FailureKind = result.Canceled ? "Timeout" : CloudFailurePresentation.Kind(code, result.Diagnostic);
        if (!result.ReadWriteVerified) Message = result.Failure?.Reason is not (null or CredentialFailureReason.Other) ? result.Diagnostic : CloudFailurePresentation.Message(FailureKind);
        await ObserveConnectionAsync(context, true, result.ReadWriteVerified, FailureKind);
        if (revision != _revision || _disposed) return;
        RecordCheck(result.ReadWriteVerified ? "cloud.access-verified" : code, result.ReadWriteVerified ? OnboardingCheckState.Ready : OnboardingCheckState.NeedsInput, details);
    }
    public async Task SaveAsync(CancellationToken token)
    {
        if (!CanSaveConnection) return;
        await ValidateReauthenticationTargetAsync(token);
        using var context = CreateContext();
        context.RequireUnchanged();
        var selected = ConfigService.CurrentConfig.CloudConnections.FirstOrDefault(p => p.Id == _selectedProfileId);
        var evidence = context.TargetRevisionEvidence + "|" + RemoteRoot;
        var sameExecution = selected is not null && selected.CredentialReference == ConfigPath
            && selected.RemoteName == CloudRemotePath.Split(RemoteRoot).Remote && PathExecutable(selected.ExecutablePath) == Executable
            && selected.WorkingDirectory == WorkingDirectory && selected.DependsOnLocalOpenList == DependsOnOpenList;
        if (sameExecution && selected is not null && !IsReauthenticating)
        {
            if (CloudConnectionResolver.VerifiedAccessEvidence(selected, RemoteRoot, false) == evidence) _readableEvidence ??= evidence;
            if (CloudConnectionResolver.VerifiedAccessEvidence(selected, RemoteRoot, true) == evidence) _writableEvidence ??= evidence;
            if (_config?.Cloud.ReadableEvidence == evidence) _readableEvidence ??= evidence;
            if (_config?.Cloud.WritableEvidence == evidence) _writableEvidence ??= evidence;
        }
        var profile = new CloudConnectionProfile
        {
            Id = _saveSession.ProfileId, DisplayName = string.IsNullOrWhiteSpace(ConnectionName) ? CloudRemotePath.Split(RemoteRoot).Remote : ConnectionName.Trim(),
            Scope = ShareConnection ? CloudConnectionScope.Shared : CloudConnectionScope.Project,
            OwnerProjectId = ShareConnection ? null : _config?.Id ?? _editingProfile?.OwnerProjectId,
            CredentialReference = ConfigPath, ImportedFromReference = _importedFrom,
            CredentialOwnership = CloudConnectionCatalog.IsManaged(ConfigPath) ? CloudCredentialOwnership.ManagedCopy : CloudCredentialOwnership.ExternalReference,
            RemoteName = CloudRemotePath.Split(RemoteRoot).Remote, ExecutablePath = Executable, WorkingDirectory = WorkingDirectory,
            DependsOnLocalOpenList = DependsOnOpenList, Access = _writableEvidence is not null ? CloudConnectionAccess.VerifiedWritable
                : _readableEvidence is not null ? CloudConnectionAccess.VerifiedReadable : CloudConnectionAccess.ConnectedUnverified,
            VerificationEvidence = _writableEvidence ?? _readableEvidence ?? ""
        };
        if (_reauthenticationProfile is { } originalProfile)
        {
            profile.DisplayName = originalProfile.DisplayName; profile.Scope = originalProfile.Scope; profile.OwnerProjectId = originalProfile.OwnerProjectId;
            if (_reauthenticationEmpty) { profile.Access = CloudConnectionAccess.ConnectedUnverified; profile.VerificationEvidence = ""; }
        }
        if (selected is not null && PathExecutable(selected.ExecutablePath) == Executable) profile.ExecutablePath = selected.ExecutablePath;
        if (selected is not null && _saveSession.Intent == CloudConnectionEditIntent.Reuse)
        {
            // Reusing a profile never edits shared metadata or its execution settings.
            if (profile.RemoteName != selected.RemoteName || profile.CredentialReference != selected.CredentialReference
                || PathExecutable(selected.ExecutablePath) != Executable || profile.WorkingDirectory != selected.WorkingDirectory
                || profile.DependsOnLocalOpenList != selected.DependsOnLocalOpenList)
                throw new InvalidOperationException(I18n.GetString("CloudWizard_NewConnectionRequired"));
            profile = CloudConnectionEditPolicy.Copy(selected);
        }
        else if (!IsReauthenticating && sameExecution && selected is not null && profile.VerificationEvidence.Length == 0
            && (selected.VerificationEvidence.Length == 0 || selected.VerificationEvidence.Length > 64 && selected.VerificationEvidence[..64] == context.TargetRevisionEvidence))
        {
            profile.VerificationEvidence = selected.VerificationEvidence; profile.Access = selected.Access;
        }
        var result = await _saveCoordinator.SaveAsync(_saveSession,
            new(profile, _manageConnection ? null : _config?.Id, RemoteRoot, _readableEvidence ?? "", _writableEvidence ?? "", _config?.ConfigRevision,
                IsReauthenticating || selected is not null && selected.VerificationEvidence.Length > 64 && selected.VerificationEvidence[..64] != context.TargetRevisionEvidence), token);
        LastSaveResult = result;
        OnPropertyChanged(nameof(CanEditConnection));
        if (result.ConnectionSaved || !result.PersistenceCertain) { _owned?.Commit(); _owned = null; }
        if (result.ConnectionSaved)
        {
            _selectedProfileId = _saveSession.ProfileId;
            _editingProfile = _saveSession.Expected;
            RefreshProfiles();
        }
        _saved = result.Success;
        if (result.ProjectBound) _config = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == _config!.Id);
        if (!result.Success)
        {
            Message = BindingSaveMessage(result);
            var diagnostic = result.LocalFailure?.Kind.ToString() ?? CloudCommandSecurity.Redact(result.Error?.Message ?? "");
            RecordCheck("cloud.save-incomplete", OnboardingCheckState.NeedsInput, diagnostic);
        }
        else
        {
            _inspectionEvidence = context.RevisionEvidence;
            Message = I18n.GetString(_manageConnection ? "CloudWizard_ConnectionSaved" : "CloudSetup_SavedNoCopy");
        }
        OnPropertyChanged(nameof(CanUpload)); OnPropertyChanged(nameof(CanUploadSelected));
    }
    private void RefreshProfiles()
    {
        _profiles.Clear(); ConnectionProfiles.Clear();
        foreach (var p in ConfigService.CurrentConfig.CloudConnections.Where(p => _manageConnection || p.Scope == CloudConnectionScope.Shared
            || _config is not null && new HistoryConfigId(_config.Id).Matches(p.OwnerProjectId)))
        { _profiles.Add(p); ConnectionProfiles.Add(p.DisplayName + " · " + I18n.GetString(p.Scope == CloudConnectionScope.Shared ? "CloudConnections_Shared" : "CloudConnections_Project")); }
        _selectedProfileIndex = _profiles.FindIndex(p => p.Id == _selectedProfileId);
        OnPropertyChanged(nameof(SelectedProfileIndex)); OnPropertyChanged(nameof(HasProfiles));
    }
    public bool HasProfiles => ConnectionProfiles.Count != 0;
    public void BeginNewConnection()
    {
        _saveSession.CreateNew(); ReleaseOwnedCredentials();
        _editingProfile = null; _selectedProfileId = null; _selectedProfileIndex = -1;
        _importedFrom = ""; LastSaveResult = null;
        OnPropertyChanged(nameof(SelectedProfileIndex)); Invalidate();
    }
    public void ReuseManagedCredentials()
    {
        var source = Path.GetFullPath(ConfigPath);
        var existing = ConfigService.CurrentConfig.CloudConnections.FirstOrDefault(p => CloudConnectionCatalog.SameCredentialStorage(p.ImportedFromReference, source)
            && File.Exists(p.CredentialReference) && (_manageConnection || p.Scope == CloudConnectionScope.Shared
                || _config is not null && new HistoryConfigId(_config.Id).Matches(p.OwnerProjectId)))
            ?? throw new InvalidOperationException(I18n.GetString("CloudWizard_NoSavedCredentials"));
        if (IsReauthenticating)
        {
            // Reuse the credential storage without selecting its owning profile. The edit
            // session must keep the original connection identity and every project binding.
            ReleaseOwnedCredentials();
            ConfigPath = existing.CredentialReference; _importedFrom = source;
            LoadRemotes();
            SelectedRemoteIndex = _remotes.FindIndex(r => r.Name == existing.RemoteName);
            return;
        }
        RefreshProfiles(); SelectedProfileIndex = _profiles.FindIndex(p => p.Id == existing.Id);
        LoadRemotes();
    }
    public async Task ImportManagedAsync(CancellationToken token)
    {
        if (_saveSession.PersistenceUncertain) throw new InvalidOperationException(I18n.GetString("CloudWizard_SaveUncertain"));
        var source = System.IO.Path.GetFullPath(ConfigPath);
        RcloneCredentialRefresh.RejectReparsePoints(source);
        var catalog = RcloneConnectionService.InspectRemotes(source);
        var bytes = await Task.Run(() => RcloneExecutionContext.ReadConfigurationBytes(source), token);
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) != catalog.RevisionEvidence)
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        RcloneCredentialRefresh.RejectReparsePoints(ConfigService.RcloneConnectionsDirectory);
        var directory = System.IO.Path.Combine(ConfigService.RcloneConnectionsDirectory, "connection-" + Guid.NewGuid().ToString("N"));
        RcloneExecutionContext.CreatePrivateDirectory(directory);
        var target = System.IO.Path.Combine(directory, "rclone.conf");
        await using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            await stream.WriteAsync(bytes, token);
        RcloneCredentialStore.RegisterFresh(target, bytes);
        var candidate = new OwnedRcloneConnection(target, RemoteRoot);
        try { await ValidateCandidateAsync(candidate, RemoteRoot, token); }
        catch { await candidate.DisposeAsync(); throw; }
        if (_owned is not null && CloudConnectionCatalog.SameCredentialStorage(_owned.ConfigPath, source)) _owned.Commit();
        if (!IsReauthenticating) BeginNewConnection();
        ReleaseOwnedCredentials(); _owned = candidate;
        _importedFrom = source; ConfigPath = target; LoadRemotes();
        Message = I18n.GetString("CloudConnections_ManagedImported");
    }
    public async Task RefreshJobsAsync(CancellationToken token)
    {
        if (_config is null || _manageConnection) return;
        if (_jobsRefreshing) { _jobsRefreshAgain = true; return; }
        _jobsRefreshing = true;
        try
        {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_config, token);
        _jobSubscription ??= runtime.ChangeFeed.Subscribe(change =>
        {
            if (change.Kind is HistoryChangeKind.CloudJobChanged or HistoryChangeKind.ProjectSettingsChanged && !_disposed)
                EnqueueOnUiThread(() => TaskObserver.Observe(RefreshJobsAsync(_lifetime.Token), nameof(CloudSetupViewModel)));
        });
        CanInitializeMissingJournal = !File.Exists(runtime.CloudJobs.JournalPath) && File.Exists(runtime.CloudJobs.JournalPath + ".required");
        OnPropertyChanged(nameof(CanInitializeMissingJournal));
        var document = await Task.Run(() => runtime.CloudJobs.Read(), token);
        if (_disposed) return;
        HasMaintenanceIssue = document.Jobs.Any(j => j.Protection == CloudProtectionDisposition.Held);
        var current = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(c => c.Id == _config.Id);
        var target = current?.Cloud.ConnectionProfileId is null ? null : CloudSyncService.FreezeTarget(current);
        var targetJobs = document.Jobs.Where(j => target is not null && CurrentTarget(j, target)).OrderByDescending(j => j.CreatedUtc).ThenByDescending(j => j.JobId, StringComparer.Ordinal).ToArray();
        ProjectSettingsPublicationStatus = await Task.Run(() => ReadProjectSettingsStatus(current, target, targetJobs), token);
        if (_disposed) return;
        var successful = targetJobs.Where(j => j.Phase == CloudJobPhase.Succeeded).OrderByDescending(j => j.CompletedUtc ?? DateTimeOffset.MinValue).ToArray();
        var complete = successful.FirstOrDefault(j => !j.MetadataOnly);
        PublicationCatalogSummary = successful.FirstOrDefault() is { } catalog
            ? I18n.Format("CloudPublication_LastCatalog", JobTime(catalog)) : I18n.GetString("CloudPublication_NoCatalog");
        var workspace = (await runtime.WorkspaceStore.LoadAsync(token)).Value;
        LocalWorkspaceSummary = workspace is null ? I18n.GetString("CloudPublication_WorkspaceUnknown")
            : I18n.Format("CloudPublication_WorkspaceSources", workspace.SourceBaselines.Count(state => state.Relation == WorkspaceBaselineRelation.Exact && state.BaseVersionId is not null));
        OnPropertyChanged(nameof(PublicationCatalogSummary)); OnPropertyChanged(nameof(LocalWorkspaceSummary));
        CopySummary = complete is null ? I18n.GetString("CloudStatus_NoCopy") : complete.CompletedUtc is null
            ? I18n.GetString("CloudStatus_LegacyCopy") : JobTime(complete) + "\n" + CloudPayloadEvidence(complete);
        LatestJobSummary = targetJobs.FirstOrDefault() is { } latest ? JobPhase(latest) + " · "
            + UserDisplayFormatter.LongDateTime((latest.UpdatedUtc ?? latest.CreatedUtc).LocalDateTime) + "\n" + JobExplanation(latest) : I18n.GetString("CloudStatus_NoJobs");
        PendingJobSummary = I18n.Format("CloudStatus_Pending", document.Jobs.Count(j => j.Protection == CloudProtectionDisposition.Held));
        OnPropertyChanged(nameof(LatestJobSummary)); OnPropertyChanged(nameof(PendingJobSummary));
        if (complete is not null)
            foreach (var id in complete.Representations.Take(10))
                if (await runtime.Query.GetRepresentationAsync(id, token) is { } representation
                    && await runtime.Query.GetVersionAsync(representation.VersionId, token) is { } version)
                    CopySummary += "\n" + version.SourceDescriptorSnapshot.DisplayName + " · " + version.VersionId;
        OnPropertyChanged(nameof(CopySummary)); OnPropertyChanged(nameof(HasMaintenanceIssue)); OnPropertyChanged(nameof(CanInitializeMissingJournal));
        var selected = RequestedJobId ?? (SelectedJobIndex >= 0 && SelectedJobIndex < Jobs.Count ? Jobs[SelectedJobIndex].JobId : null);
        Jobs.Clear(); SelectedJobIndex = -1;
        foreach (var job in document.Jobs.OrderByDescending(j => j.CreatedUtc).Take(100)
            .Concat(document.Jobs.Where(j => j.JobId == selected)).DistinctBy(j => j.JobId))
            Jobs.Add(new(job.JobId, JobPhase(job) + " · " + (job.Phase == CloudJobPhase.Succeeded ? JobTime(job) : UserDisplayFormatter.LongDateTime((job.UpdatedUtc ?? job.CreatedUtc).LocalDateTime)),
                JobExplanation(job), I18n.Format("CloudJob_Detail", job.JobId, I18n.GetString(job.Protection == CloudProtectionDisposition.Held ? "CloudJob_ProtectionHeld" : "CloudJob_ProtectionReleased"), CloudCommandSecurity.Redact(job.Diagnostic), job.Attempt) + "\n" + CloudCommandSecurity.Redact(job.Target.RemoteRoot)));
        SelectedJobIndex = Jobs.ToList().FindIndex(j => j.JobId == selected);
        if (SelectedJobIndex >= 0) RequestedJobId = null;
        OnPropertyChanged(nameof(ManualJobStatus));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HasMaintenanceIssue = true; OnPropertyChanged(nameof(HasMaintenanceIssue));
            ReportConnectionFailure(ex);
        }
        finally
        {
            _jobsRefreshing = false;
            if (_jobsRefreshAgain && !_disposed) { _jobsRefreshAgain = false; TaskObserver.Observe(RefreshJobsAsync(_lifetime.Token), nameof(CloudSetupViewModel)); }
        }
    }
    public async Task RetryJobsAsync(CancellationToken token)
    {
        if (_config is null) return;
        await CloudSyncService.RetryCloudJobsAsync(_config, token); await RefreshJobsAsync(token);
    }
    public async Task InitializeMissingAdmissionAsync(CancellationToken token)
    {
        if (_config is null) return;
        await CloudSyncService.InitializeMissingCloudAdmissionAsync(_config, token); await RefreshJobsAsync(token);
    }
    public async Task CancelSelectedJobAsync(bool abandon, CancellationToken token)
    {
        if (_config is null || SelectedJobIndex < 0 || SelectedJobIndex >= Jobs.Count) return;
        await CloudSyncService.CancelCloudJobAsync(_config.Id, Jobs[SelectedJobIndex].JobId, abandon, token); await RefreshJobsAsync(token);
    }
    public async Task ReconnectProjectHistoryAsync(CancellationToken token)
    {
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(DependsOnOpenList, token);
        if (_config is null || _manageConnection) return;
        using var context = CreateContext();
        var transport = new RcloneNativeHistoryTransport(context);
        var descriptorBytes = await transport.ReadDescriptorAsync(new(_config.Id), token)
            ?? throw new InvalidDataException(I18n.GetString("CloudRecovery_OriginalRepositoryMissing"));
        var expected = HistoryRepositoryDescriptor.Create(new(_config.Id));
        var descriptor = HistoryRepositoryDescriptor.Parse(descriptorBytes);
        if (descriptor.ConfigId != expected.ConfigId || !descriptorBytes.AsSpan().SequenceEqual(expected.ToCanonicalBytes()))
            throw new InvalidDataException(I18n.GetString("Export_IdentityChanged"));
        _readableEvidence = context.TargetRevisionEvidence + "|" + RemoteRoot;
        await ObserveConnectionAsync(context, false, true);
        _inspectionEvidence = context.RevisionEvidence;
        await SaveAsync(token);
        if (LastSaveResult?.Success != true) return;
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_config, token);
        var result = await new HistoryMetadataSyncService(runtime, transport).PullAsync(token);
        if (!result.Succeeded) throw new InvalidDataException(CloudCommandSecurity.Redact(result.Diagnostic));
        if (MigrationSetupStateStore.HasRequirement(ConfigService.ConfigDirectory, _config.Id))
        {
            runtime.MigrationState.MarkImported();
            await new HistoryMigrationInitializationService(runtime).InitializeAsync(_config.SourceFolders.Select(f => new SourceId(Guid.Parse(f.Id))), token);
        }
        await LoadVersionsAsync(token);
        Message = I18n.Format("CloudRecovery_ProjectHistoryRecovered", result.DownloadedPacks, Versions.Count);
    }
    public async Task LoadVersionsAsync(CancellationToken token)
    {
        if (_config is null) return;
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(_config, token);
        var prior = SelectedVersionIndex >= 0 && SelectedVersionIndex < _versions.Count ? _versions[SelectedVersionIndex] : (VersionId?)null;
        var versions = RecoveryMode ? await runtime.Query.GetAllVersionsAsync(token)
            : await Task.Run(() => NativeHistoryApplicationService.GetUploadableVersionsAsync(_config, runtime, token), token);
        var labels = await HistoryVersionLabels.ReadAsync(runtime, versions, token);
        token.ThrowIfCancellationRequested();
        if (_lifetime.IsCancellationRequested) return;
        Versions.Clear(); _versions.Clear();
        foreach (var version in versions.OrderByDescending(v => v.CreatedAtUtc).ThenBy(v => v.VersionId.Value))
        {
            _versions.Add(version.VersionId);
            Versions.Add(labels[version.VersionId]);
        }
        var selected = prior is { } id ? _versions.IndexOf(id) : -1;
        SelectedVersionIndex = selected >= 0 ? selected : _versions.Count == 0 ? -1 : 0;
        if (!RecoveryMode && _versions.Count == 0) Message = I18n.GetString("CloudWizard_NoVersions.Text");
    }
    public void EnterDirectory(string name)
    {
        if (IsBusy || name.IndexOfAny(['/', '\\', ':', '\r', '\n']) >= 0 || name is "." or "..") return;
        RemoteRoot = CloudRemotePath.Append(RemoteRoot, name);
    }
    public void CancelCheck() { _request?.Cancel(); _durableOperation?.Cancel(); }
    public sealed record RecoveryConfirmation(HistoryRecoveryPreview Preview, long Revision, string ConnectionRevision,
        HistoryConfigId ConfigId, string RepositoryFolder, string? ProjectSignature = null);
    public async Task<RecoveryConfirmation> PreviewRecoveryAsync(CancellationToken token)
    {
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(DependsOnOpenList, token);
        if (IsProject)
        {
            if (!_saved || SelectedVersionIndex < 0 || SelectedVersionIndex >= _versions.Count) throw new InvalidOperationException(I18n.GetString("CloudSetup_SaveFirst"));
            var selectedProjectVersion = _versions[SelectedVersionIndex]; var generation = _revision;
            using var projectContext = CreateContext();
            var projectRuntime = await NativeHistoryCoreGateway.EnsureReadyAsync(_config!, token);
            var projectPreview = await CloudReadOnlyRecoveryService.PreviewAsync(projectRuntime, selectedProjectVersion, token);
            if (generation != _revision || _disposed || SelectedVersionIndex < 0 || SelectedVersionIndex >= _versions.Count || _versions[SelectedVersionIndex] != selectedProjectVersion)
                throw new InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
            return new(projectPreview, generation, projectContext.RevisionEvidence, projectRuntime.ConfigId,
                HistoryRepositoryPaths.EncodeConfigPathSegment(projectRuntime.ConfigId), NativeHistoryConfigLease.Signature(_config!));
        }
        if (_analysis is null || SelectedVersionIndex < 0 || SelectedVersionIndex >= _versions.Count)
            throw new InvalidOperationException(I18n.GetString("CloudSetup_SelectVersion"));
        var revision = _revision;
        var runtime = _analysis;
        var folder = _analysisFolder;
        var selected = _versions[SelectedVersionIndex];
        using var context = CreateDiscoveryContext();
        if (_analysisRevision is null || !MatchesConnectionRevision(_analysisRevision, context)
            || _discoveryTarget != CurrentDiscoveryTarget(context))
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        var preview = await CloudReadOnlyRecoveryService.PreviewAsync(runtime, selected, token);
        if (_disposed || revision != _revision || SelectedVersionIndex < 0 || SelectedVersionIndex >= _versions.Count
            || _versions[SelectedVersionIndex] != selected) throw new InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
        if (!ReferenceEquals(_analysis, runtime) || folder is null || SelectedRecoveryRepository?.Folder != folder)
            throw new InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
        return new(preview, revision, context.RevisionEvidence, runtime.ConfigId, folder);
    }

    public static string DescribeRecovery(HistoryRecoveryPreview preview)
    {
        var text = I18n.Format("CloudRecovery_ReadablePreview", preview.Version.SourceDescriptorSnapshot.DisplayName,
            UserDisplayFormatter.LongDateTime(preview.Version.CreatedAtUtc.LocalDateTime), preview.MissingPayloads.Length);
        if (preview.DownloadBytes is { } bytes)
            text += "\n" + I18n.Format("CloudRecovery_DownloadSize", UserDisplayFormatter.Number(bytes / 1024d / 1024d, 1));
        if (preview.RequiredFidelity == MaterializationFidelity.Partial) text += "\n\n" + I18n.GetString("Export_PartialNotice");
        if (!preview.CanPrepare) text += "\n\n" + I18n.GetString("CloudRecovery_PreviewBlocked");
        if (!preview.CanPrepare) text += "\n" + string.Join("\n", preview.Assessment.Candidates.SelectMany(c => c.Diagnostics).Select(CloudCommandSecurity.Redact));
        return text + "\n\n" + I18n.Format("CloudRecovery_Identity", preview.Version.ConfigId.Value, preview.Version.VersionId);
    }

    private string _restoreStatus = "";
    public string RestoreStatus { get => _restoreStatus; internal set => SetProperty(ref _restoreStatus, value); }
    private string _restoredDirectory = "";
    public string RestoredDirectory
    {
        get => _restoredDirectory;
        private set { if (SetProperty(ref _restoredDirectory, value)) OnPropertyChanged(nameof(HasRestoredDirectory)); }
    }
    public bool HasRestoredDirectory => RestoredDirectory.Length != 0;
    public async Task RestoreAnalyzedAsync(string destination, string? password, RecoveryConfirmation confirmation)
    {
        if (_disposed || IsBusy || !IsProject && _analysis is null || SelectedVersionIndex < 0 || SelectedVersionIndex >= _versions.Count) return;
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(DependsOnOpenList, _lifetime.Token);
        using var context = IsProject ? CreateContext() : CreateDiscoveryContext();
        if (!MatchesConnectionRevision(confirmation.ConnectionRevision, context)
            || confirmation.Revision != _revision || confirmation.Preview.Version.VersionId != _versions[SelectedVersionIndex]
            || !confirmation.Preview.CanPrepare) throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        HistoryRuntime runtime;
        if (IsProject)
        {
            var current = ConfigService.CurrentConfig.BackupConfigs.Single(p => p.Id == _config!.Id);
            var binding = CloudConnectionCatalog.Resolve(current);
            if (!_saved || !confirmation.ConfigId.Matches(current.Id) || confirmation.ProjectSignature != NativeHistoryConfigLease.Signature(current)
                || binding.RemoteBasePath != context.RemoteRoot || Path.GetFullPath(binding.RcloneConfigPath) != context.ConfigPath)
                throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
            runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, _lifetime.Token);
        }
        else
        {
            if (_analysis is null || _analysisRevision is null || !MatchesConnectionRevision(_analysisRevision, context)
                || _discoveryTarget != CurrentDiscoveryTarget(context)
                || confirmation.ConfigId != _analysis.ConfigId || confirmation.RepositoryFolder != _analysisFolder
                || SelectedRecoveryRepository?.Folder != confirmation.RepositoryFolder)
                throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
            runtime = _analysis;
        }
        if (_disposed || confirmation.Revision != _revision) throw new OperationCanceledException();
        RestoredDirectory = "";
        RestoreStatus = Message = I18n.GetString("CloudRecovery_Downloading");
        IsBusy = true; _restoring = true;
        _restoreFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _durableOperation = new();
        var task = new BackupTask { FolderName = I18n.GetString("CloudRecovery_Task"), IsIndeterminate = true, Status = I18n.GetString("CloudRecovery_Downloading") };
        BackupService.ActiveTasks.Add(task);
        try
        {
            await CloudReadOnlyRecoveryService.RestoreToNewLocationAsync(runtime, context, confirmation.Preview.Version.VersionId,
                destination, password, _durableOperation.Token, confirmation.Preview.Assessment.Selected!.RepresentationId,
                (id, complete) => EnqueueOnUiThread(() =>
                {
                    if (!task.IsCompleted) RestoreStatus = task.Status = I18n.GetString(complete ? "CloudRecovery_Verifying" : "CloudRecovery_Downloading");
                }));
            task.IsSuccess = true; task.Status = I18n.GetString("CloudRecovery_Completed");
            RestoredDirectory = destination;
            RestoreStatus = Message = I18n.Format("Export_Completed", destination);
        }
        catch (OperationCanceledException) { task.IsSuccess = false; task.Status = I18n.GetString("Common_Canceled"); Message = task.Status; RestoreStatus = Message; }
        catch (Exception ex) { task.IsSuccess = false; task.ErrorMessage = CloudCommandSecurity.Redact(ex.Message); RestoreStatus = Message = task.ErrorMessage; }
        finally
        {
            task.IsCompleted = true; task.IsIndeterminate = false; _restoring = false; IsBusy = false;
            _durableOperation.Dispose(); _durableOperation = null;
            _restoreFinished.TrySetResult(true);
            if (_disposed) await CleanupAsync();
        }
    }
    private void ReleaseOwnedCredentials() => _ = ReleaseOwnedCredentialsAsync();
    private Task ReleaseOwnedCredentialsAsync()
    {
        var owned = _owned; _owned = null;
        return owned is null ? Task.CompletedTask : TaskObserver.ObserveAsync(owned.DisposeAsync().AsTask(),
            error => RcloneCredentialDiagnosticReporter.Report(error, nameof(CloudSetupViewModel)));
    }
    private async Task CleanupAsync()
    {
        if (_requestFinished is { } pending) await pending.Task;
        await ReleaseOwnedCredentialsAsync();
        if (_analysis is not null) { await _analysis.DisposeAsync(); _analysis = null; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _lifetime.Cancel(); _request?.Cancel();
        _jobSubscription?.Dispose(); _jobSubscription = null;
        LocalEnvironment.PropertyChanged -= OnLocalEnvironmentChanged; LocalEnvironment.Deactivate();
        if (!_restoring) TaskObserver.Observe(CleanupAsync(), nameof(CloudSetupViewModel));
    }
}
