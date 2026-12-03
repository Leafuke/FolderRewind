using FolderRewind.Models;
using FolderRewind.History.Storage;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;

namespace FolderRewind.ViewModels;

public sealed partial class BackupSetupViewModel : ViewModelBase
{
    public BackupConfig Draft { get; private set; } = new();
    private readonly List<BackupConfig> _projects = [];
    private readonly Dictionary<string, SetupBackupResult> _results = [];
    private readonly Dictionary<string, string> _errors = [];
    private readonly Dictionary<string, HashSet<string>> _pendingSources = [];
    private readonly Dictionary<string, string> _confirmedSignatures = [];
    private bool _created;
    private bool _backupAttempted;
    private BackupSetupScenario _scenario;
    private int _selectedProject;
    public ObservableCollection<string> ProjectNames { get; } = [];
    public bool IsBatch => _projects.Count > 1;
    public int SelectedProjectIndex
    {
        get => _selectedProject;
        set
        {
            if (IsBusy || value < 0 || value >= _projects.Count || !SetProperty(ref _selectedProject, value)) return;
            Draft = _projects[value];
            RefreshSelectedDraft();
        }
    }
    public ObservableCollection<string> SourcePaths { get; } = [];
    public ObservableCollection<SetupSourceRow> SourceRows { get; } = [];
    public ObservableCollection<SetupResultRow> ResultRows { get; } = [];
    public bool IsChoosingScenario => _scenario == BackupSetupScenario.None && IsContent;
    public bool IsFolderContent => IsContent && !IsChoosingScenario;
    public bool IsManualContent => IsContent && _scenario == BackupSetupScenario.Folder;
    public bool IsMinecraftContent => IsContent && _scenario == BackupSetupScenario.Minecraft;
    public bool IsOtherGameContent => IsContent && _scenario == BackupSetupScenario.OtherGame;
    public bool ShowDraftActions => IsContent && HasSavedDraft;
    public bool ShowBack => IsLocation || IsReview;
    public bool CanSaveDraft => !IsChoosingScenario && !IsResult;
    public bool ShowResultSourcePicker => IsResult && HasMultipleSources && HasVersions;
    public bool ShowMinecraftGameBackup =>
        IsResult && CreatedConfigId is not null && MinecraftOnboardingService.IsMinecraftProject(Draft);
    public bool HasSources => SourceRows.Count > 0;
    public bool HasSavedDraft => BackupSetupSessionStore.HasDraft;
    public bool CanStartBackup => IsResult && !_backupAttempted;
    public bool CanRetry => IsResult && (_errors.Count > 0 || _results.Values.Any(r => r.Sources.Any(s => s.Outcome is SetupSourceOutcome.Failed or SetupSourceOutcome.Canceled or SetupSourceOutcome.NotExecuted)));
    public bool HasVersions => BackupResult?.Sources.Any(s => s.VersionId is not null) == true;
    public bool HasCopyRun => IsFolderCopy && BackupResult?.RunId is not null;
    public string KindDisplay => _selectedKind >= 0 && _selectedKind < KindNames.Count ? KindNames[_selectedKind] : string.Empty;
    public string EncryptionDisplay => I18n.GetString(Draft.IsEncrypted ? "Setup_Encrypted" : "Setup_NotEncrypted");
    public string StepDisplay => IsChoosingScenario ? I18n.GetString("Setup_SelectScenario") : IsResult ? string.Empty : I18n.Format("Setup_StepNumber", (int)Stage + 1);
    private SetupBackupSummaryState ResultState => SetupBackupPresentationPolicy.Summarize(_backupAttempted, _results.Values, _errors.Count);
    private int WarningCount => _results.Values.Sum(r => r.Sources.Sum(s => s.WarningDiagnostics.Count));
    public string ResultTitle => IsBusy && _backupAttempted ? I18n.GetString("Setup_BackupRunning")
        : ResultState == SetupBackupSummaryState.CompleteWithWarnings ? I18n.Format(WarningCount <= 1 ? "Setup_ResultSingleWarning" : "Setup_ResultWarnings", Math.Max(1, WarningCount))
        : I18n.GetString(ResultState switch
        {
            SetupBackupSummaryState.Created => "Setup_ResultCreated",
            SetupBackupSummaryState.Incomplete => "Setup_ResultMixed",
            SetupBackupSummaryState.Failed => "Setup_ResultFailed",
            SetupBackupSummaryState.Canceled => "Setup_ResultCanceled",
            SetupBackupSummaryState.NeedsRecovery => "Setup_ResultNeedsRecovery",
            SetupBackupSummaryState.Unchanged => "Setup_ResultUnchanged",
            _ => "Setup_ResultComplete"
        });
    private BackupSetupStage _stage;
    private bool _busy;
    private string _message = string.Empty;
    public BackupSetupStage Stage { get => _stage; private set { SetProperty(ref _stage, value); Refresh(); } }
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); OnPropertyChanged(nameof(CanEdit)); } }
    public bool CanEdit => !IsBusy;
    private SetupMessageSeverity _messageSeverity;
    public SetupMessageSeverity MessageSeverity { get => _messageSeverity; private set => SetProperty(ref _messageSeverity, value); }
    public string Message { get => _message; set { SetProperty(ref _message, value); OnPropertyChanged(nameof(HasMessage)); } }
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
    public void ShowError(string message) { MessageSeverity = SetupMessageSeverity.Error; Message = message; }
    public string Name { get => Draft.Name; set { if (Draft.Name == value) return; Draft.Name = value; if (_selectedProject < ProjectNames.Count) ProjectNames[_selectedProject] = value; OnPropertyChanged(); Refresh(); } }
    public string Destination
    {
        get => Draft.DestinationPath;
        set
        {
            if (Draft.DestinationPath == value) return;
            Draft.DestinationPath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlannedDestination));
            foreach (var slot in CopySlots) slot.RefreshTargetPath();
        }
    }
    public string PlannedDestination => _created || IsFolderCopy ? Destination : Path.IsPathFullyQualified(Destination)
        ? ProjectBackupRootReservation.NormalizeRoot(Destination) : "";
    public IReadOnlyList<string> IconOptions => IconCatalog.ConfigIconGlyphs;
    // SelectedItem must use the collection's string instance. Restored JSON creates a
    // different instance; echoing the same glyph back into x:Bind can recurse in WinUI.
    public string IconGlyph
    {
        get => IconOptions.FirstOrDefault(glyph => string.Equals(glyph, Draft.IconGlyph, StringComparison.Ordinal)) ?? Draft.IconGlyph;
        set { if (value is null || string.Equals(Draft.IconGlyph, value, StringComparison.Ordinal)) return; Draft.IconGlyph = value; OnPropertyChanged(); }
    }
    public bool IsContent => Stage == BackupSetupStage.Content;
    public bool IsLocation => Stage == BackupSetupStage.Location;
    public bool IsReview => Stage == BackupSetupStage.Review;
    public bool IsResult => Stage == BackupSetupStage.Result;
    public bool HasMultipleSources => Draft.SourceFolders.Count > 1;
    public string StageTitle => I18n.GetString(IsChoosingScenario ? "Setup_ChooseTitle" : "Setup_Stage" + Stage);
    public string? CreatedConfigId => _created ? Draft.Id : null;
    public SetupBackupResult? BackupResult => _results.GetValueOrDefault(Draft.Id);
    private string _presetId = string.Empty;
    private bool _preserveInputRules;
    private string? _draftGeneration;
    private GameDiscoveryNavigationParameter? _discoveryReentry;
    private PluginConfigKindOption[] _availableKinds = [];
    private PluginConfigKindOption[] _kinds = [];
    private bool _updatingKinds;
    public IReadOnlyList<string> KindNames { get; private set; } = [];
    private int _selectedKind = -1;
    public int SelectedKindIndex
    {
        get => _selectedKind;
        set
        {
            if (_updatingKinds || !SetProperty(ref _selectedKind, value) || value < 0 || value >= _kinds.Length) return;
            PluginService.ApplyConfigKind(Draft, _kinds[value]);
            Refresh();
        }
    }
    public void Initialize(BackupSetupNavigationParameter? input)
    {
        _draftGeneration = input?.DraftGeneration;
        _preserveInputRules = input?.PreserveInputRules == true;
        _sourceValidationRequested = false;
        _projects.Clear(); _results.Clear(); _errors.Clear(); _pendingSources.Clear(); _confirmedSignatures.Clear(); _created = false; _selectedProject = 0;
        _projects.AddRange(input?.Drafts is { Count: > 0 } drafts ? drafts : [input?.Draft ?? new BackupConfig { Name = string.Empty }]);
        Draft = _projects[0];
        _backupAttempted = false;
        _scenario = input?.Scenario is { } scenario && scenario != BackupSetupScenario.None ? scenario
            : input?.Draft is not null || input?.Drafts is { Count: > 0 } ? BackupSetupScenario.Folder : BackupSetupScenario.None;
        Message = string.Empty;
        MessageSeverity = SetupMessageSeverity.Informational;
        ProjectNames.Clear(); foreach (var project in _projects) ProjectNames.Add(project.Name);
        _presetId = input?.PresetShareId ?? string.Empty;
        _discoveryReentry = input?.DiscoveryReentry;
        // 新建不会因模板附带开关而自动注册周期任务或上传。已有项目不经过本入口。
        foreach (var project in _projects)
        {
            project.Automation.AutoBackupEnabled = false;
            project.Cloud.Enabled = false;
            if (project.StorageMode == BackupStorageMode.FolderCopy) project.IsEncrypted = false;
        }
        _availableKinds = PluginService.GetAllSupportedConfigKinds(includeEncrypted: true).ToArray();
        RefreshSelectedDraft();
        OnPropertyChanged(nameof(IsBatch)); OnPropertyChanged(nameof(SelectedProjectIndex));
        Stage = _projects.All(p => p.SourceFolders.Count > 0) ? BackupSetupStage.Location : BackupSetupStage.Content;
        if (_presetId.Length != 0 && IsContent)
            Message = I18n.Format("Setup_TemplateSources", BackupPresetService.GetTemplates().FirstOrDefault(p => p.ShareId == _presetId)?.Name ?? Name);
    }
    private void RefreshSelectedDraft()
    {
        SourcePaths.Clear(); foreach (var source in Draft.SourceFolders) SourcePaths.Add(source.Path);
        RefreshKindChoices();
        RefreshCopySlots();
        NotifyStorageMode();
        OnPropertyChanged(nameof(Name)); OnPropertyChanged(nameof(Destination)); OnPropertyChanged(nameof(PlannedDestination));
        OnPropertyChanged(nameof(IconGlyph));
        Refresh();
    }
    private bool _sourceValidationRequested;
    private void UpdateSourceValidation()
    {
        if (!_sourceValidationRequested) return;
        var missing = I18n.GetString("Setup_NoSources");
        if (SourcePaths.Count == 0 && (Message.Length == 0 || Message == missing)) ShowError(missing);
        else if (SourcePaths.Count != 0 && Message == missing) Message = string.Empty;
    }
    public void AddSource(string path)
    {
        if (SourcePaths.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        Draft.SourceFolders.Add(new ManagedFolder { Path = path, DisplayName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) });
        SourcePaths.Add(path);
        UpdateSourceValidation();
        if (string.IsNullOrWhiteSpace(Name)) Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (string.IsNullOrWhiteSpace(Destination)) Destination = ConfigService.BuildDefaultDestinationPath(Name);
        RefreshCopySlots();
        Refresh();
    }
    public void RemoveSource(string path)
    {
        SourcePaths.Remove(path);
        var source = Draft.SourceFolders.FirstOrDefault(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));
        if (source is not null) Draft.SourceFolders.Remove(source);
        UpdateSourceValidation();
        RefreshCopySlots();
        Refresh();
    }
    public async Task NextAsync()
    {
        if (IsBusy) return;
        if (IsContent && SourcePaths.Count == 0) { _sourceValidationRequested = true; ShowError(I18n.GetString("Setup_NoSources")); return; }
        if (IsLocation)
        {
            IsBusy = true;
            try
            {
                var error = await BackupSetupCoordinator.ValidateNewProjectsAsync(_projects);
                if (error.Length != 0) { ShowError(error); return; }
            }
            catch (Exception ex) { ShowError(ex.Message); return; }
            finally { IsBusy = false; }
        }
        if (IsContent || IsLocation) Stage++;
        Message = string.Empty;
    }
    public void Back() { if (!IsBusy && Stage is BackupSetupStage.Location or BackupSetupStage.Review) { Stage--; Message = string.Empty; } }
    public void SelectScenario(BackupSetupScenario scenario) { _scenario = scenario; Refresh(); }
    public void RefreshSavedDraft() => OnPropertyChanged(nameof(ShowDraftActions));

    public async Task SubmitAsync(bool immediatelyBackup, Func<Task<string?>> requestPassword, CancellationToken token = default)
    {
        if (IsBusy || !IsReview || CreatedConfigId is not null) return;
        IsBusy = true;
        var passwords = new Dictionary<string, string>();
        try
        {
            foreach (var project in _projects.Where(p => p.StorageMode == BackupStorageMode.VersionHistory && p.IsEncrypted))
            {
                Message = I18n.Format("Setup_PasswordForProject", project.Name);
                var password = await requestPassword();
                if (password is null) return;
                passwords.Add(project.Id, password);
            }
            token.ThrowIfCancellationRequested();
            await BackupSetupCoordinator.CommitAsync(_projects, passwords, token);
            foreach (var project in _projects) _confirmedSignatures[project.Id] = NativeHistoryConfigLease.Signature(project);
            _created = true;
            try { await BackupSetupSessionStore.DiscardIfCurrentAsync(_draftGeneration); }
            catch (Exception cleanup) when (cleanup is System.IO.IOException or UnauthorizedAccessException)
            { LogService.LogWarning("Created project draft cleanup: " + cleanup.GetType().Name, nameof(BackupSetupViewModel)); }
            Stage = BackupSetupStage.Result;
            MessageSeverity = SetupMessageSeverity.Success;
            Message = string.Empty;
            if (immediatelyBackup) await RunBackupsAsync(retry: false);
        }
        catch (ConfigEditRollbackException) { ShowError(I18n.GetString("Setup_SaveUncertain")); }
        catch (Exception ex) { ShowError((CreatedConfigId is null ? "" : I18n.GetString("Setup_FirstBackupFailed") + Environment.NewLine) + ex.Message); }
        finally { passwords.Clear(); IsBusy = false; Refresh(); }
    }
    public async Task RetryAsync()
    {
        if (IsBusy || CreatedConfigId is null) return;
        IsBusy = true;
        try { await RunBackupsAsync(retry: _backupAttempted); } catch (Exception ex) { ShowError(I18n.GetString("Setup_FirstBackupFailed") + Environment.NewLine + ex.Message); }
        finally { IsBusy = false; Refresh(); }
    }
    private async Task RunBackupsAsync(bool retry)
    {
        var runs = _projects.Select(project => (
            Project: project, Previous: _results.GetValueOrDefault(project.Id),
            SourceIds: retry ? _results.GetValueOrDefault(project.Id)?.Sources
                .Where(s => s.Outcome is SetupSourceOutcome.Failed or SetupSourceOutcome.Canceled or SetupSourceOutcome.NotExecuted)
                .Select(s => s.SourceId).ToArray() : null))
            .Where(run => run.SourceIds is not { Length: 0 }).ToArray();
        foreach (var run in runs)
            _pendingSources[run.Project.Id] = (run.SourceIds ?? run.Project.SourceFolders.Select(s => s.Id))
                .ToHashSet(StringComparer.Ordinal);
        _backupAttempted = true;
        MessageSeverity = SetupMessageSeverity.Informational;
        Message = I18n.GetString("Setup_BackupRunning");
        Refresh();
        foreach (var (project, previous, sourceIds) in runs)
        {
            try
            {
                RequireCreatedContextCurrent(project);
                var result = await BackupService.BackupForSetupAsync(project, sourceIds);
                _confirmedSignatures[project.Id] = NativeHistoryConfigLease.Signature(project);
                if (retry && previous is not null) result = previous.MergeRetry(result);
                _results[project.Id] = result; _errors.Remove(project.Id);
            }
            catch (Exception ex) { _errors[project.Id] = ex.Message; }
            finally
            {
                _pendingSources.Remove(project.Id);
                Refresh();
            }
        }
        MessageSeverity = ResultState switch
        {
            SetupBackupSummaryState.Failed or SetupBackupSummaryState.NeedsRecovery => SetupMessageSeverity.Error,
            SetupBackupSummaryState.Incomplete or SetupBackupSummaryState.Canceled or SetupBackupSummaryState.CompleteWithWarnings => SetupMessageSeverity.Warning,
            _ => SetupMessageSeverity.Success
        };
        Message = ResultState == SetupBackupSummaryState.NeedsRecovery ? I18n.GetString("Setup_RecoveryHelp")
            : string.Join(Environment.NewLine, _projects.Where(p => _errors.ContainsKey(p.Id)).Select(p => p.Name + ": " + _errors[p.Id]));
        Refresh();
    }
    public void RequireCreatedContextCurrent() => RequireCreatedContextCurrent(Draft);
    private void RequireCreatedContextCurrent(BackupConfig project)
    {
        if (!_created || !ConfigService.CurrentConfig.BackupConfigs.Contains(project)
            || !_confirmedSignatures.TryGetValue(project.Id, out var expected) || NativeHistoryConfigLease.Signature(project) != expected)
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
    }
    public async Task SaveForLaterAsync()
    {
        if (IsBusy || CreatedConfigId is not null) return;
        if (IsBatch || Draft.DiscoveryOrigin is not null)
        {
            if (_discoveryReentry is null) { Message = I18n.GetString("Setup_DraftRequiresReentry"); return; }
            var selections = _projects.Select(p => new BackupSetupDraftSelection
            {
                Identity = new() { ProviderId = p.DiscoveryOrigin?.Identity.ProviderId ?? "", DefinitionId = p.DiscoveryOrigin?.Identity.DefinitionId ?? "", SetId = p.DiscoveryOrigin?.Identity.SetId ?? "" },
                ConfigId = p.Id,
                Name = p.Name, DestinationPath = p.DestinationPath, Kind = new() { OwnerId = p.Kind.OwnerId, KindId = p.Kind.KindId }, IsEncrypted = p.IsEncrypted, IconGlyph = p.IconGlyph,
                StorageMode = p.StorageMode, CopyFolderNames = CaptureCopyFolderNames(p)
            }).ToList();
            _draftGeneration = await BackupSetupSessionStore.SaveWithGenerationAsync(new() { DiscoveryReentry = _discoveryReentry, Selections = selections });
            Message = I18n.GetString("Setup_DiscoveryDraftSaved");
            return;
        }
        // 有复杂预设的草稿由预设重建；此处只保存用户选择，不存 provider state/秘密。
        _draftGeneration = await BackupSetupSessionStore.SaveWithGenerationAsync(new() { ConfigId = Draft.Id, Name = Name, DestinationPath = Destination,
            Stage = Stage, SourcePaths = SourcePaths.ToList(), PresetShareId = _presetId,
            Kind = new() { OwnerId = Draft.Kind.OwnerId, KindId = Draft.Kind.KindId }, IsEncrypted = Draft.IsEncrypted, IconGlyph = Draft.IconGlyph,
            StorageMode = Draft.StorageMode, CopyFolderNames = CaptureCopyFolderNames(Draft),
            InputRules = _preserveInputRules ? new(Draft.Filters, Draft.BackupScope, Draft.ConsistencyIntent, Draft.RequiredPluginId,
                Draft.SourceFolders.Select(f => new BackupSetupSourceRules(f.Path, f.DisplayName, f.SourceScope,
                    f.BackupScopeOverride, f.MinecraftRegionSelection, f.CoverImagePath)).ToList(), Draft.MinecraftRegionBackupEnabled) : null });
        MessageSeverity = SetupMessageSeverity.Success;
        Message = I18n.GetString("Setup_DraftSavedShort");
        OnPropertyChanged(nameof(HasSavedDraft));
    }
    public void Resume()
    {
        var session = BackupSetupSessionStore.Load(out _draftGeneration);
        if (session is null) return;
        if (session.DiscoveryReentry is { } request)
        {
            NavigationService.NavigateTo("GameDiscovery", new GameDiscoveryNavigationParameter
            {
                Mode = request.Mode, PresetShareId = request.PresetShareId, RequestedConfigName = request.RequestedConfigName,
                PluginId = request.PluginId, ConfigKind = request.ConfigKind, UserRoot = request.UserRoot,
                IncludeKnownLocations = request.IncludeKnownLocations,
                ReturnDraftToSetup = true, SetupStorageMode = request.SetupStorageMode, ResumingSelections = session.Selections, DraftGeneration = _draftGeneration
            });
            return;
        }
        if (!string.IsNullOrEmpty(session.PresetShareId))
        {
            var preset = BackupPresetService.GetTemplates().SingleOrDefault(p => p.ShareId == session.PresetShareId)
                ?? throw new InvalidOperationException(I18n.GetString("Setup_ResumePreset"));
            var kind = _availableKinds.SingleOrDefault(k => k.Kind.OwnerId == session.Kind.OwnerId && k.Kind.KindId == session.Kind.KindId && k.IsEncrypted == session.IsEncrypted);
            if (kind is null) throw new InvalidOperationException(I18n.GetString("Setup_PluginUnavailable"));
            var rebuilt = BackupPresetService.CreateConfigFromTemplate(preset, session.Name, kind);
            Draft = rebuilt.Success && rebuilt.Config is not null ? rebuilt.Config : throw new InvalidOperationException(rebuilt.Message);
            Draft.SourceFolders.Clear(); Draft.DestinationPath = session.DestinationPath; Draft.IconGlyph = session.IconGlyph;
        }
        else Draft = new BackupConfig { Name = session.Name, DestinationPath = session.DestinationPath, Kind = session.Kind,
            IsEncrypted = session.IsEncrypted, IconGlyph = session.IconGlyph };
        Draft.StorageMode = session.StorageMode;
        if (Draft.StorageMode == BackupStorageMode.FolderCopy) Draft.IsEncrypted = false;
        if (Guid.TryParse(session.ConfigId, out var draftId) && draftId != Guid.Empty) Draft.Id = draftId.ToString("D");
        _presetId = session.PresetShareId;
        Draft.Automation.AutoBackupEnabled = false; Draft.Cloud.Enabled = false;
        _projects.Clear(); _projects.Add(Draft); _selectedProject = 0;
        _scenario = BackupSetupScenario.Folder;
        ProjectNames.Clear(); ProjectNames.Add(Draft.Name);
        SourcePaths.Clear();
        foreach (var path in session.SourcePaths) AddSource(path);
        _preserveInputRules = session.InputRules is not null;
        if (session.InputRules is { } saved)
        {
            Draft.Filters = saved.Filters;
            var minecraft = MinecraftRegionBackupPolicy.AppliesTo(Draft);
            Draft.BackupScope = minecraft ? new() : saved.Scope;
            if (minecraft) Draft.MinecraftRegionBackupEnabled = saved.MinecraftRegionBackupEnabled ?? false;
            Draft.ConsistencyIntent = saved.ConsistencyIntent;
            Draft.RequiredPluginId = saved.RequiredPluginId;
            var rules = saved.Sources.ToDictionary(row => row.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var folder in Draft.SourceFolders)
            {
                if (!rules.TryGetValue(folder.Path, out var rule)) throw new InvalidDataException(I18n.GetString("Setup_DraftInvalid"));
                folder.DisplayName = rule.DisplayName;
                folder.CoverImagePath = rule.CoverImagePath ?? string.Empty;
                folder.SourceScope = rule.Scope;
                folder.BackupScopeOverride = minecraft ? null : rule.ScopeOverride;
                folder.MinecraftRegionSelection = minecraft ? rule.MinecraftRegionSelection : null;
            }
        }
        foreach (var source in Draft.SourceFolders)
            if (session.CopyFolderNames?.TryGetValue(source.Path, out var name) == true)
                source.CopyFolderName = name;
        Stage = BackupSetupStage.Content; // 不信任上次检查/就绪；不重放执行。
        OnPropertyChanged(nameof(IsBatch)); OnPropertyChanged(nameof(SelectedProjectIndex));
        RefreshSelectedDraft();
    }
    private void Refresh()
    {
        NotifyStorageModeVisibility();
        SourceRows.Clear();
        foreach (var source in Draft.SourceFolders) SourceRows.Add(new(source.DisplayName, source.Path));
        ResultRows.Clear();
        foreach (var project in _projects)
            foreach (var source in project.SourceFolders)
            {
                var result = _results.GetValueOrDefault(project.Id)?.Sources.FirstOrDefault(s => s.SourceId == source.Id);
                var pending = _pendingSources.TryGetValue(project.Id, out var sourceIds) && sourceIds.Contains(source.Id);
                var name = IsBatch ? project.Name + " · " + source.DisplayName : source.DisplayName;
                if (pending)
                {
                    ResultRows.Add(new(name, source.Path, string.Empty, string.Empty, string.Empty, string.Empty));
                    continue;
                }

                var outcome = result?.Outcome;
                var status = !_backupAttempted ? "Setup_ResultWaiting" : outcome is null ? "Setup_OutcomeFailed" : "Setup_Outcome" + outcome;
                var warnings = result is null ? string.Empty : OperationDiagnosticFormatter.Summary(result.WarningDiagnostics);
                if (result is { Outcome: SetupSourceOutcome.NeedsRecovery }
                    && result.WarningDiagnostics.Any(warning => warning is
                        { Owner: "folderrewind.core", Capability: "Backup", Code: "backup.history_recovery_required" }))
                {
                    status = "Setup_OutcomeCommittedNeedsRecovery";
                }
                else if (result is { Outcome: SetupSourceOutcome.Captured } && result.WarningDiagnostics.Count > 0)
                {
                    status = "Setup_OutcomeCapturedWithWarnings";
                }
                var details = result is null ? _errors.GetValueOrDefault(project.Id, string.Empty)
                    : string.Join(Environment.NewLine + Environment.NewLine, new[]
                    {
                        string.Join(Environment.NewLine, result.Diagnostics),
                        OperationDiagnosticFormatter.Details(result.WarningDiagnostics)
                    }.Where(s => !string.IsNullOrWhiteSpace(s)));
                var scope = result?.IsPartial == true ? I18n.GetString("Setup_PartialResult") : string.Empty;
                ResultRows.Add(new(name, source.Path, I18n.GetString(status), warnings,
                    string.Join(Environment.NewLine, new[] { result?.CopySummary, scope }.Where(line => !string.IsNullOrEmpty(line))), details));
            }
        OnPropertyChanged(nameof(ShowMinecraftGameBackup));
        foreach (var property in new[] { nameof(IsContent), nameof(IsLocation), nameof(IsReview), nameof(IsResult), nameof(HasMultipleSources), nameof(StageTitle), nameof(IsChoosingScenario), nameof(IsFolderContent), nameof(IsManualContent), nameof(IsMinecraftContent), nameof(IsOtherGameContent), nameof(ShowDraftActions), nameof(ShowBack), nameof(CanSaveDraft), nameof(ShowResultSourcePicker), nameof(HasSources), nameof(HasSavedDraft), nameof(CanStartBackup), nameof(CanRetry), nameof(HasVersions), nameof(HasCopyRun), nameof(KindDisplay), nameof(EncryptionDisplay), nameof(StepDisplay), nameof(ResultTitle) }) OnPropertyChanged(property);
    }
}

public sealed record SetupSourceRow(string Name, string Path);
public sealed record SetupResultRow(string Name, string Path, string Status, string Warning, string Scope, string Details)
{
    public bool HasDetails => Details.Length != 0;
}

public enum SetupMessageSeverity { Informational, Success, Warning, Error }
