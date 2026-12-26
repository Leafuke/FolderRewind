using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Merge;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

internal sealed record HistoryComparisonNavigation(string ConfigId, SourceId SourceId, VersionId Selected,
    IReadOnlyList<VersionId> Parents, bool WithParent, IReadOnlyDictionary<BranchId, string> BranchNames);

public sealed record ComparisonVersionChoice(VersionId Id, string Label, string Availability, bool IsReadable)
{
    public string AutomationId => "HistoryReference_" + Id;
    public string AccessibleName => Label + " · " + Availability;
}

public sealed record ComparisonPathItem(string Path, string Status)
{
    public string AutomationId => "HistoryFile_" + Path;
    public string AccessibleName => Path + " · " + Status;
}

public sealed record ComparisonProviderChoice(string Key, string Name);

public sealed class HistoryComparisonPageViewModel : ViewModelBase, IAsyncDisposable
{
    private const int PageSize = 100;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _fileRequest;
    private Task _pendingFile = Task.CompletedTask;
    private BackupConfig? _config;
    private HistoryComparisonNavigation? _navigation;
    private HistoryFileComparison? _comparison;
    private IReadOnlyList<ComparisonVersionChoice> _catalog = [];
    private ComparisonVersionChoice? _reference;
    private string? _openedReferenceLabel;
    private int _versionCount, _fileCount;
    private string _search = "";

    public BatchObservableCollection<ComparisonVersionChoice> Versions { get; } = [];
    public BatchObservableCollection<ComparisonPathItem> Files { get; } = [];
    public IReadOnlyList<ComparisonProviderChoice> Providers { get; private set; } = [];
    public ComparisonProviderChoice? Provider { get; private set; }
    public bool MultipleProviders => Providers.Count > 1;
    public ComparisonVersionChoice? Reference
    {
        get => _reference;
        set { if (SetProperty(ref _reference, value)) Notify(); }
    }
    public string Search
    {
        get => _search;
        set { if (SetProperty(ref _search, value)) { _versionCount = PageSize; RefreshVersions(); } }
    }
    public bool IsBusy { get; private set; }
    public bool CanPick => !IsBusy;
    public bool ShowPicker => _comparison is null;
    public bool ShowFiles => _comparison is not null;
    public bool CanStart => !IsBusy && ShowPicker && Reference?.IsReadable == true;
    public bool MoreVersions { get; private set; }
    public bool MoreFiles => _comparison is { } c && _fileCount < c.Changes.Count;
    public string PickerTitle => I18n.GetString(_navigation?.WithParent == true ? "FileCompare_PickParent" : "FileCompare_PickAny");
    public string SelectedVersion { get; private set; } = "";
    public string Direction => _openedReferenceLabel is { } label && ShowFiles ? label + "  →  " + SelectedVersion : SelectedVersion;
    public string Status { get; private set; } = "";
    public string FileCount => _comparison is { } c ? I18n.Format("FileCompare_Count", Files.Count, c.Changes.Count) : "";
    public string Path { get; private set; } = "";
    public string DetailStatus { get; private set; } = "";
    public string LeftFormat { get; private set; } = "";
    public string RightFormat { get; private set; } = "";
    public string FieldChanges { get; private set; } = "";
    private HistoryFileChange? _currentPath;
    public bool CanExportLeft => _currentPath?.Left == MergePathPresence.Present;
    public bool CanExportRight => _currentPath?.Right == MergePathPresence.Present;
    public bool HasFields => FieldChanges.Length > 0;
    public BatchObservableCollection<MergeDiffLine> LeftLines { get; } = [];
    public BatchObservableCollection<MergeDiffLine> RightLines { get; } = [];
    private FileComparisonLayout? _layout;
    private bool _expanded, _changingContext;
    private int _change;
    private ComparisonRows? VisibleRows => _expanded ? _layout?.Expanded : _layout?.Compact;
    public bool CanToggleContext => _layout?.CanExpand == true;
    public bool ContextReady => !_changingContext;
    public string ContextLabel => I18n.GetString(_expanded ? "FileCompare_Collapse" : "FileCompare_Expand");
    public bool HasChanges => VisibleRows?.Changes.Count > 0;
    public bool CanGoBack => HasChanges && _change > 0;
    public bool CanGoForward => HasChanges && _change + 1 < VisibleRows!.Changes.Count;
    public int ChangeRow => HasChanges ? VisibleRows!.Changes[_change] : -1;
    public string ChangePosition => HasChanges ? I18n.Format("FileCompare_Position", _change + 1, VisibleRows!.Changes.Count) : "";

    internal void MoveChange(int direction)
    {
        if (!HasChanges) return;
        MarkChange(false);
        _change = Math.Clamp(_change + direction, 0, VisibleRows!.Changes.Count - 1);
        MarkChange(true);
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(ChangePosition));
        OnPropertyChanged(nameof(ChangeRow));
    }

    private void MarkChange(bool active)
    {
        int index = ChangeRow;
        if (index < 0) return;
        LeftLines[index] = LeftLines[index] with { IsCurrentHunk = active };
        RightLines[index] = RightLines[index] with { IsCurrentHunk = active };
    }

    internal async Task ToggleContextAsync()
    {
        if (_changingContext || _layout is not { CanExpand: true } layout || _fileRequest is null) return;
        var token = _fileRequest.Token;
        _changingContext = true;
        OnPropertyChanged(nameof(ContextReady));
        try
        {
            await ShowRowsAsync(layout, !_expanded, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) DetailStatus = ex.Message; }
        finally
        {
            if (!token.IsCancellationRequested) { _changingContext = false; Notify(); }
        }
    }

    private async Task ShowRowsAsync(FileComparisonLayout layout, bool expanded, CancellationToken token)
    {
        var rows = expanded ? layout.Expanded : layout.Compact;
        var (left, right) = await Task.Run(() => (FileDifferencePresentation.Lines(rows, true, token),
            FileDifferencePresentation.Lines(rows, false, token)), token);
        token.ThrowIfCancellationRequested();
        _layout = layout;
        _expanded = expanded;
        LeftLines.ReplaceAll(left);
        RightLines.ReplaceAll(right);
        MarkChange(true);
    }

    private void Notify() => OnPropertyChanged(string.Empty);

    internal async Task InitializeAsync(HistoryComparisonNavigation navigation)
    {
        _navigation = navigation;
        IsBusy = true;
        Status = I18n.GetString("FileCompare_LoadVersions");
        Notify();
        var token = _lifetime.Token;
        try
        {
            _config = ConfigService.CurrentConfig.BackupConfigs.First(c => c.Id == navigation.ConfigId);
            var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(_config, token);
            var catalog = await Task.Run(() => ReadChoicesAsync(runtime, navigation, token), token);
            token.ThrowIfCancellationRequested();
            SelectedVersion = catalog.SelectedLabel;
            _catalog = catalog.Choices;
            _versionCount = PageSize;
            RefreshVersions();
            Status = _catalog.Count == 0 ? I18n.GetString("FileCompare_NoReference") : "";
            if (navigation.WithParent && _catalog.Count == 1) Reference = _catalog[0];
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsBusy = false; Notify(); }
        if (navigation.WithParent && navigation.Parents.Count == 1 && CanStart) await StartAsync();
    }

    private static async Task<(string SelectedLabel, IReadOnlyList<ComparisonVersionChoice> Choices)> ReadChoicesAsync(
        HistoryRuntime runtime, HistoryComparisonNavigation navigation, CancellationToken token)
    {
        var entries = await new HistoryPresentationQueryService(runtime).QuerySourceCatalogAsync(navigation.SourceId, token).ConfigureAwait(false);
        var versions = new List<ComparisonVersionChoice>();
        var availability = new Dictionary<string, string>(StringComparer.Ordinal);
        string selected = navigation.Selected.ToString();
        var visible = entries.Where(v => !navigation.WithParent || v.VersionId == navigation.Selected || navigation.Parents.Contains(v.VersionId));
        foreach (var group in visible.GroupBy(v => v.VersionId))
        {
            token.ThrowIfCancellationRequested();
            var item = group.First();
            var branches = group.SelectMany(v => v.BranchIds).Distinct()
                .Select(id => navigation.BranchNames.GetValueOrDefault(id)).Where(n => !string.IsNullOrEmpty(n));
            var label = string.Join(" · ", new[] { UserDisplayFormatter.LongDateTime(item.CreatedAtUtc.LocalDateTime),
                string.Join(" / ", branches), item.Comment, item.VersionId.ToString()[..8] }.Where(s => s.Length > 0));
            if (item.VersionId == navigation.Selected) { selected = label; continue; }
            var key = NativeHistoryVersionViewItem.ReadinessResource(item);
            if (!availability.TryGetValue(key, out var status)) availability[key] = status = I18n.GetString(key);
            versions.Add(new(item.VersionId, label, status, item.Readiness == HistoryPresentationReadiness.Ready));
        }
        if (!navigation.WithParent) return (selected, versions);
        return (selected, navigation.Parents.Select(id => versions.FirstOrDefault(v => v.Id == id)
            ?? new ComparisonVersionChoice(id, id.ToString(), I18n.GetString("History_NativeReadiness_Unavailable"), false)).ToArray());
    }

    private void RefreshVersions()
    {
        var matches = _catalog.Where(v => v.AccessibleName.Contains(_search, StringComparison.CurrentCultureIgnoreCase)
            || v.Id.ToString().Contains(_search, StringComparison.OrdinalIgnoreCase)).Take(_versionCount + 1).ToArray();
        MoreVersions = matches.Length > _versionCount;
        Versions.ReplaceAll(matches.Take(_versionCount));
        Notify();
    }

    public void LoadVersions() { _versionCount += PageSize; RefreshVersions(); }

    public async Task StartAsync()
    {
        if (!CanStart || Reference is not { } reference || _config is null || _navigation is null) return;
        var token = _lifetime.Token;
        IsBusy = true;
        Status = I18n.GetString("FileCompare_LoadFiles");
        Notify();
        try
        {
            var opened = await Task.Run(() => HistoryFileComparison.OpenAsync(_config, _navigation.SourceId.Value, reference.Id, _navigation.Selected, token), token);
            if (token.IsCancellationRequested) { await opened.DisposeAsync(); return; }
            _comparison = opened;
            _openedReferenceLabel = reference.Label;
            Providers = opened.Providers.Select(p => new ComparisonProviderChoice(p.Key, p.Name)).ToArray();
            Provider = Providers.FirstOrDefault();
            _fileCount = 0;
            LoadFiles();
            DetailStatus = I18n.GetString("FileCompare_SelectFile");
            Status = opened.Changes.Count == 0 ? I18n.GetString("FileCompare_NoChanges") : "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsBusy = false; Notify(); }
    }

    public void LoadFiles()
    {
        if (_comparison is null) return;
        foreach (var file in _comparison.Changes.Skip(_fileCount).Take(PageSize))
        {
            var status = file.Kind switch
            {
                HistoryFileChangeKind.Filtered => I18n.GetString(file.Left == MergePathPresence.Filtered ? "FileCompare_LeftFiltered" : "FileCompare_RightFiltered"),
                HistoryFileChangeKind.Unknown => I18n.GetString(file.Left == MergePathPresence.Unknown ? "FileCompare_LeftUnknown" : "FileCompare_RightUnknown"),
                _ => I18n.GetString("FileCompare_" + file.Kind)
            };
            Files.Add(new(file.Path, status));
        }
        _fileCount = Files.Count;
        Notify();
    }

    public Task SelectProviderAsync(ComparisonProviderChoice provider)
    {
        if (provider == Provider) return Task.CompletedTask;
        Provider = provider;
        return OpenFileAsync(Files.FirstOrDefault(f => f.Path == Path));
    }

    public Task OpenFileAsync(ComparisonPathItem? file)
    {
        _fileRequest?.Cancel();
        _fileRequest?.Dispose();
        _fileRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Path = file?.Path ?? "";
        _currentPath = file is null ? null : _comparison?.FindChange(file.Path);
        LeftLines.Clear(); RightLines.Clear(); LeftFormat = ""; RightFormat = ""; FieldChanges = "";
        _layout = null; _expanded = false; _changingContext = false; _change = 0;
        DetailStatus = I18n.GetString(file is null ? "FileCompare_SelectFile" : "FileCompare_FileOnly");
        if (file is null || _comparison is null || Provider is null || _currentPath?.Kind == HistoryFileChangeKind.Structure)
        { Notify(); return Task.CompletedTask; }
        DetailStatus = I18n.GetString("MergeWorkspace_PreviewLoading");
        Notify();
        // Serialize reads so the owned fixed input survives until even a canceled provider call returns.
        _pendingFile = ReadAfterAsync(_pendingFile, _comparison, file, Provider.Key, _fileRequest.Token);
        return _pendingFile;
    }

    internal async Task ExportAsync(bool left)
    {
        if (_comparison is not { } comparison || _currentPath is not { } file || _fileRequest is null
            || (left ? !CanExportLeft : !CanExportRight)) return;
        var token = _fileRequest.Token;
        var version = comparison.VersionForSide(left);
        try
        {
            await FileComparisonExport.SaveCopyAsync(file.Path, version.ToString()[..8],
                (output, ct) => comparison.ExportFileAsync(file.Path, left, output, ct), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) { DetailStatus = ex.Message; Notify(); } }
    }

    private async Task ReadAfterAsync(Task previous, HistoryFileComparison comparison, ComparisonPathItem file, string key, CancellationToken token)
    {
        try
        {
            await previous;
            token.ThrowIfCancellationRequested();
            var result = await comparison.CompareAsync(file.Path, key, token);
            token.ThrowIfCancellationRequested();
            DetailStatus = result is null ? I18n.GetString("FileCompare_FileOnly") : file.Status;
            if (result is not null)
            {
                var layout = await Task.Run(() => comparison.LayoutAsync(file.Path, result, token), token);
                token.ThrowIfCancellationRequested();
                await ShowRowsAsync(layout, false, token);
                if (result.IsTruncated)
                    DetailStatus = I18n.GetString(comparison.IsReadLimited(file.Path) ? "FileCompare_ReadLimit" : "FileCompare_Truncated");
                LeftFormat = FileDifferencePresentation.Format(result.LeftFormat);
                RightFormat = FileDifferencePresentation.Format(result.RightFormat);
                FieldChanges = FileDifferencePresentation.Fields(result);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) { if (!token.IsCancellationRequested) DetailStatus = ex.Message; }
        if (!token.IsCancellationRequested) Notify();
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _pendingFile;
        _fileRequest?.Dispose();
        _lifetime.Dispose();
        if (_comparison is not null) await _comparison.DisposeAsync();
    }
}
