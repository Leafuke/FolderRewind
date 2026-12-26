using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed record MergeBranchChoice(BranchId Id, string Name);
public sealed record MergeSessionChoice(Guid Id, string Label);
public sealed record MergeMethodChoice(string Name, string Description, SemanticMergeBinding? Binding);
public sealed class MergeChangeItem(MergeConflict conflict, MergeResolution? resolution, bool automatic = false) : ViewModelBase
{
    internal MergeFileReviewCount? File { get; init; }
    public bool IsFileGroup => File is not null;
    public bool IsAutomatic { get; } = automatic;
    public bool CanCheck => File is { } file ? file.Required > 0 && !file.Manual
        : (!IsAutomatic || Conflict.SemanticSubject?.CanOverrideAutomatic == true) && Conflict.SemanticSubject?.IsBlocked != true;
    public MergeConflict Conflict { get; } = conflict;
    public MergeResolution? Resolution { get; } = resolution;
    public string Id => Conflict.Id;
    public string Path
    {
        get
        {
            if (IsFileGroup) return Conflict.SemanticSubject!.Presentation!.OutputPath;
            if (Conflict.SemanticSubject is { } subject) return I18n.PickBest(subject.DisplayName.Translations, subject.DisplayName.Default) ?? subject.DisplayName.Default;
            if (Conflict.Subject.Paths.IsEmpty) return I18n.GetString("Merge_WholeSource");
            var directories = Conflict.BaseDirectories.Concat(Conflict.OursDirectories).Concat(Conflict.TheirsDirectories).ToHashSet(StringComparer.Ordinal);
            return string.Join("\n", Conflict.Subject.Paths.Select(path => directories.Contains(path) ? path + "/" : path));
        }
    }
    public string Description => File is { Manual: true } ? I18n.GetString("MergeUnits_Override")
        : File is { Required: > 0 } progress ? I18n.Format("MergeUnits_Progress", progress.Decided, progress.Required)
        : Conflict.SemanticSubject?.IsBlocked == true ? I18n.GetString("Merge_BlockedSubject")
        : IsAutomatic ? I18n.GetString("MergeWorkspace_Automatic") : I18n.GetString("Merge_Conflict_" + Conflict.Kind) + " · "
        + (Resolution is null ? I18n.GetString("MergeWorkspace_Unresolved") : I18n.GetString("Merge_" + Resolution.Choice));
}

public sealed partial class MergePageViewModel : ViewModelBase
{
    internal MergeOperationService? Operations { get; private set; }
    public MergeNavigationParameter? Navigation { get; private set; }
    private bool _active;
    private bool _switchingSession;
    private long _loadGeneration;
    private bool _groupedFiles;
    private string? _loadedRevision;
    private string? _localError;
    private bool _showCompleted;
    internal MergeViewState ViewState { get; set; } = new();
    public ObservableCollection<MergeBranchChoice> Branches { get; } = [];
    public ObservableCollection<MergeSessionChoice> Sessions { get; } = [];
    public ObservableCollection<MergeChangeItem> Changes { get; } = [];
    public ObservableCollection<MergeMethodChoice> Methods { get; } = [];
    private MergeMethodChoice? _selectedMethod;
    public MergeMethodChoice? SelectedMethod { get => _selectedMethod; set { if (SetProperty(ref _selectedMethod, value)) Notify(); } }
    public string MethodDescription => SelectedMethod?.Description ?? "";
    public bool HasSemanticSession => State.Session?.Plan.SemanticProvider is not null && !ShowSetup;
    public bool HasSpatialWorkspace => HasSemanticSession && Operations is { } operations && PluginV3SpatialPreview.CanUseWorkspace(operations.Config, SpatialWorkspaceMode.Merge);
    private MergeMethodChoice? SessionMethod => Methods.FirstOrDefault(m => m.Binding == State.Session?.Plan.SemanticProvider);
    public string SessionMethodName => HasSemanticSession && State.Session?.Plan.SemanticProvider is { } binding
        ? SessionMethod?.Name ?? binding.ProviderId + " · " + binding.PolicyId + " / " + binding.PolicyVersion : "";
    public string SessionMethodDescription => HasSemanticSession && SessionMethod is { } method
        ? method.Description + (State.Session!.Plan.Sources.Any(s => s.Action == HistoryMergeSourceAction.MergeFiles) ? "" : "\n" + I18n.GetString("Merge_SemanticCarryForward")) : "";
    public bool IsSessionMethodUnavailable => HasSemanticSession && SessionMethod is null;
    public bool HasSessionMethodDescription => HasSemanticSession && !IsSessionMethodUnavailable;
    public string SessionMethodUnavailable => IsSessionMethodUnavailable ? I18n.GetString("Merge_SemanticUnavailable") : "";
    public MergeBranchChoice? SelectedBranch { get; set; }
    public MergeSessionChoice? SelectedSession { get; private set; }
    public string FolderName { get; private set; } = "";
    public string TargetPath { get; private set; } = "";
    private string _targetName = "";
    private bool _hasTarget;
    public MergeOperationSnapshot State => Operations?.Snapshot ?? new();
    public bool IsBusy => _switchingSession || State.IsBusy;
    public bool IsIdle => !IsBusy;
    public bool CanStop => State.CanStop;
    public bool HasSession => State.Session is not null;
    public bool CanAnalyze => IsIdle && State.IsSaved && _hasTarget && SelectedBranch is not null;
    public bool CanResolve => IsListAvailable && State.IsSaved && State.Session?.State is MergeSessionState.Resolving or MergeSessionState.Ready;
    public bool CanRecompute => IsIdle && State.IsSaved && State.Session?.State is MergeSessionState.Preparing or MergeSessionState.Resolving or MergeSessionState.Ready or MergeSessionState.Stale;
    public bool CanPrepare => CanRecompute && State.Session?.State != MergeSessionState.Stale;
    public bool CanRecover => IsIdle && HasSession && (State.Session?.State is MergeSessionState.Preparing or MergeSessionState.Applying
        || State.Result?.Status is HistoryRestoreStatus.CommittedRecoveryRequired or HistoryRestoreStatus.MutationFailedRecoveryRequired);
    public bool CanAbandon => IsIdle && State.Session?.State is MergeSessionState.Preparing or MergeSessionState.Resolving or MergeSessionState.Ready or MergeSessionState.Stale;
    public bool CanGenerate => IsIdle && State.IsSaved && State.Session?.State == MergeSessionState.Ready;
    public bool CanRetrySave => Operations?.CanRetrySave == true;
    public bool CanChooseSession => IsIdle && State.IsSaved;
    public string ResumeLabel => I18n.GetString(State.Session?.State == MergeSessionState.Applying
        || State.Result?.Status is HistoryRestoreStatus.CommittedRecoveryRequired or HistoryRestoreStatus.MutationFailedRecoveryRequired
        ? "MergeWorkspace_RecoverTransaction" : "MergeWorkspace_ResumePreparation");
    public string Direction => State.Session is { } s ? $"{s.Plan.Theirs.Name} → {s.Plan.Ours.Name}" : $"{SelectedBranch?.Name ?? "—"} → {_targetName}";
    public string OursLabel => State.Session?.Plan.Ours.Name ?? _targetName;
    public string TheirsLabel => State.Session?.Plan.Theirs.Name ?? SelectedBranch?.Name ?? "—";
    public string OursComparisonName => I18n.Format("MergeDiff_CurrentBranch", OursLabel);
    public string TheirsComparisonName => I18n.Format("MergeDiff_SourceBranch", TheirsLabel);
    public string Status => IsBusy ? State.Progress is { } progress ? MergeProgressPresentation.Text(progress) : I18n.GetString("MergeWorkspace_Stage_" + State.Stage)
        : State.Result is { } result ? I18n.GetString("Merge_Result_" + result.Status)
        : State.Notice is { } notice ? I18n.GetString(notice)
        : State.Session is { } session ? I18n.GetString("Merge_State_" + session.State) : I18n.GetString("MergeWorkspace_ChooseSource");
    public string SaveStatus => HasSession ? I18n.GetString(State.IsSaved ? "MergeWorkspace_Saved" : "MergeWorkspace_Unsaved") : "";
    public string SourceAvailability => !_hasTarget ? I18n.GetString("MergeWorkspace_NoTarget")
        : Branches.Count == 0 ? I18n.GetString("MergeWorkspace_NoSource") : "";
    public string Error => _localError ?? State.Error ?? ((State.Result?.MergeDiagnostic ?? State.Session?.Diagnostic) is { } d
        ? I18n.GetString("Merge_Diagnostic_" + d.Code) + "\n" + I18n.GetString(d.NextActionKey) + "\n" + d.Detail : "");
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public string CountLabel => I18n.Format(_groupedFiles ? "MergeUnits_FileCount" : "MergeWorkspace_Count", _total, _unresolved);
    public bool ShowCompleted { get => _showCompleted; set { if (SetProperty(ref _showCompleted, value)) RefreshSessions(); } }
    public MergeChangeItem? SelectedChange => SelectionCount == 1 ? _selection.Values.First() : null;
    public string SelectedPath => SelectedChange?.Path ?? "";
    public string SelectedDescription => SelectedChange?.Description ?? "";
    public bool CanImport => (ShowUnitFile ? CanResolve : CanAdopt) && ShowImportAction;
    public event Action? ContentChanged;

    public async Task InitializeAsync(MergeNavigationParameter parameter)
    {
        Navigation = parameter; _active = true;
        var config = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == parameter.ConfigId);
        var folder = config.SourceFolders.Single(f => f.Id == parameter.FolderId);
        FolderName = folder.DisplayName; TargetPath = folder.Path;
        LoadMethods(config);
        Operations = MergeOperationService.Get(config, new SourceId(Guid.Parse(folder.Id)));
        Operations.Tracker.Changed += OnOperationChanged;
        RefreshSessions(); Notify();
        await Operations.LoadAsync(parameter.SessionId);
        if (!_active) return;
        if (Operations.Runtime is { } runtime)
        {
            var workspace = (await runtime.WorkspaceStore.LoadAsync()).Value;
            var activeId = workspace?.GetSourceState(Operations.SourceId).ActiveBranchId;
            var branches = HistoryBranchProjection.Build(await runtime.Query.GetAllBranchUpdatesAsync());
            if (!_active) return;
            _hasTarget = branches.Any(b => b.BranchId == activeId && b.Tips.Length == 1 && !b.Tips[0].IsDeleted && !b.Tips[0].IsUnborn);
            _targetName = branches.FirstOrDefault(b => b.BranchId == activeId)?.Tips.FirstOrDefault()?.Name ?? I18n.GetString("History_Branch_CurrentNotEstablished");
            Branches.Clear();
            foreach (var branch in branches.Where(b => b.BranchId != activeId && b.Tips.Length == 1
                && b.Tips[0].SourceId == Operations.SourceId && !b.Tips[0].IsDeleted && !b.Tips[0].IsUnborn))
                Branches.Add(new(branch.BranchId, branch.Tips[0].Name));
            SelectedBranch = Branches.FirstOrDefault(b => b.Id == parameter.SourceBranch) ?? Branches.FirstOrDefault();
            if (State.Session is { } session)
                ViewState = await Task.Run(() => MergeViewStateStore.Load(runtime.Repository.Paths.LocalStateRoot, session.Id));
            _search = ViewState.Search; _filter = ViewState.Filter;
            _restoreSelection = true;
        }
        if (parameter.FocusRemaining) { _search = ""; _filter = "Unresolved"; _restoreSelection = false; }
        await ReloadChangesAsync(); RefreshSessions(); Notify();
        if (parameter.FocusRemaining) await NextAsync();
    }
    public void Detach()
    {
        _active = false; ++_loadGeneration;
        CancelSelectAll();
        _filterDelay?.Cancel(); _filterDelay?.Dispose(); _filterDelay = null;
        if (Operations is not null) Operations.Tracker.Changed -= OnOperationChanged;
        CancelPreview();
        if (Operations?.Runtime is { } runtime && State.Session is { } session)
        {
            var state = ViewState with { SelectedId = SelectedChange?.Id };
            TaskObserver.Observe(Task.Run(() => MergeViewStateStore.Save(runtime.Repository.Paths.LocalStateRoot, session.Id, state)), "Merge view state");
        }
    }
    private void OnOperationChanged() => EnqueueOnUiThread(() =>
    {
        if (!_active) return;
        if (_switchingSession) { Notify(); return; }
        if (IsBusy) { ++_loadGeneration; IsLoadingChanges = false; CancelPreview(); CancelSelectAll(); }
        if (State.Session is { } pinned)
            TargetPath = pinned.Plan.Bindings.FirstOrDefault(b => b.SourceId == Operations!.SourceId)?.TargetDirectory ?? TargetPath;
        RefreshSessions(); Notify();
        if (_savingDecisions) return;
        var revision = State.Session is { } s ? $"{s.Id}:{s.Revision}" : "";
        if (!IsBusy && _loadedRevision != revision) TaskObserver.Observe(ReloadChangesAsync(), "Merge changes");
        else if (!IsBusy && ShowWorkspace) SelectionChanged();
    });
    private void RefreshSessions()
    {
        var current = State.Session?.Id;
        Sessions.Clear();
        foreach (var s in Operations?.Sessions ?? [])
            if (ShowCompleted || s.Id == current || s.State is not (MergeSessionState.Committed or MergeSessionState.Abandoned))
                Sessions.Add(new(s.Id, $"{s.Plan.Theirs.Name} → {s.Plan.Ours.Name} · {I18n.GetString("Merge_State_" + s.State)}"));
        SelectedSession = Sessions.FirstOrDefault(s => s.Id == current);
    }
    public async Task ReloadChangesAsync()
    {
        CancelSelectAll();
        var generation = ++_loadGeneration;
        var session = State.Session;
        IsLoadingChanges = true; Notify();
        try
        {
            var search = Search; var filter = Filter;
            var selectedId = SelectedChange?.Id ?? (_restoreSelection ? ViewState.SelectedId : null);
            var page = Operations is { Runtime: not null } operations && session is not null && session.State is not (MergeSessionState.Committed or MergeSessionState.Abandoned)
                ? await Task.Run(() => operations.QueryChanges(session, search, filter, 0, Math.Max(100, Changes.Count), selectedId)) : null;
            if (!_active || generation != _loadGeneration) return;
            var scrollOffset = ViewState.ScrollOffset;
            ContentChanging?.Invoke();
            Changes.Clear();
            foreach (var row in page?.Rows ?? []) AddRow(row);
            _groupedFiles = page?.Grouped == true;
            _total = page?.Total ?? 0; _unresolved = page?.Unresolved ?? 0; _matching = page?.Matching ?? 0;
            _loadedRevision = session is null ? "" : $"{session.Id}:{session.Revision}";
            if (_selectionRevision != CurrentSelectionRevision) _selection.Clear();
            foreach (var row in Changes)
                if (_selection.ContainsKey(row.Id)) _selection[row.Id] = row;
            if (_restoreSelection)
            {
                _restoreSelection = false;
                if (Changes.FirstOrDefault(c => c.Id == selectedId) is { } restored) _selection[restored.Id] = restored;
            }
            PublishSelection();
            ViewState = ViewState with { ScrollOffset = scrollOffset };
            Notify(); ContentChanged?.Invoke();
        }
        catch (Exception ex) { if (_active && generation == _loadGeneration) ReportError(ex); }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsLoadingChanges = false; _filterPending = false;
                SelectionChanged(); ContentChanged?.Invoke();
            }
        }
    }
    public event Action? ContentChanging;
    public void Notify() => OnPropertyChanged(string.Empty);
    public void ReportError(Exception ex) { _localError = ex.Message; Notify(); }
    public async Task ExecuteAsync(Func<Task> action) { _localError = null; try { await action(); } catch (Exception ex) { ReportError(ex); } Notify(); }
    public async Task AnalyzeAsync()
    {
        if (!CanAnalyze || SelectedBranch is not { } branch || Operations is null) return;
        ClearSelection();
        var previous = State.Session?.Id;
        await ExecuteAsync(() => Operations.StartAsync(branch.Id, SelectedMethod?.Binding));
        if (State.Session is { } session && session.Id != previous) _choosingSource = false;
        Notify();
    }
    public async Task SelectSessionAsync(Guid id)
    {
        if (State.Session?.Id == id) { CancelNewMerge(); return; }
        if (Operations is null || _switchingSession || State.IsBusy) return;
        ClearSelection();
        await ExecuteAsync(async () =>
        {
            _switchingSession = true; Notify();
            try
            {
                if (Operations.Runtime is { } oldRuntime && State.Session is { } previous)
                {
                    var presentation = ViewState with { SelectedId = SelectedChange?.Id };
                    await Task.Run(() => MergeViewStateStore.Save(oldRuntime.Repository.Paths.LocalStateRoot, previous.Id, presentation));
                }
                await Operations.LoadAsync(id);
                _choosingSource = false;
                if (Operations.Runtime is { } runtime && State.Session?.Id == id)
                {
                    ViewState = await Task.Run(() => MergeViewStateStore.Load(runtime.Repository.Paths.LocalStateRoot, id));
                    _search = ViewState.Search; _filter = ViewState.Filter; _restoreSelection = true;
                }
            }
            finally { _switchingSession = false; }
            await ReloadChangesAsync(); RefreshSessions();
        });
    }
    public Task AdoptAsync(MergeResolutionChoice choice)
    {
        if (!CanResolve || Operations is null || State.Session is not { } session) return Task.CompletedTask;
        var selected = SelectedDecisions();
        if (!CanChoose(choice) || selected.Length == 0) return Task.CompletedTask;
        return SaveDecisionsAsync(async () =>
        {
            var rows = await ExpandSelectedAsync(session, selected);
            await Operations.ResolveAsync(rows.Select(c => new MergeResolution(session.Plan.Revision, c.Id, c.InputSignature, choice)).ToArray());
        });
    }
    partial void SelectionChanged();
    partial void CancelPreview();
    private void LoadMethods(BackupConfig config)
    {
        Methods.Clear(); Methods.Add(new(I18n.GetString("Merge_FileMethod"), I18n.GetString("Merge_FileMethodDescription"), null));
        foreach (var option in PluginV3SemanticMerge.Options(config)) Methods.Add(new(option.Name, option.Description, option.Binding));
        SelectedMethod = Methods[0];
    }
}
