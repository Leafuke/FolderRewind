using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class SpatialWorkspaceViewModel
{
    private readonly List<SpatialScopeSelection> _scopeSelections = [];
    private SpatialScopeResult? _scopePreview;
    private CancellationTokenSource? _filePreviewCancellation;
    private string _drawnBoundary = "";
    private bool _filesReady;
    internal bool HasScopeFilePreview => _filesReady;
    public bool IsMinecraftScope => IsScope && _config is not null && MinecraftRegionBackupPolicy.AppliesTo(_config);
    public bool IsOtherScope => IsScope && !IsMinecraftScope;
    public bool CanEditScope => CanEdit && (!IsMinecraftScope || ScopeWorld is not null);
    public bool IsScopeInactive => IsMinecraftScope && _scopeDraft?.Draft.MinecraftRegionBackupEnabled != true;
    private string? ScopeWorld => LeftDescription is { } description ? MinecraftRegionBackupPolicy.SelectionWorld(description) : null;
    private static string DescribeBounds(SpatialPreviewBounds b) => $"({b.MinX}, {b.MinY}) – ({b.MaxX}, {b.MaxY})";
    private void InvalidateFilePreview()
    {
        _filePreviewCancellation?.Cancel();
        _filesReady = false;
        Details = "";
    }
    private async Task UpdateFilePreviewAfterEditAsync()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _filePreviewCancellation = request;
        try
        {
            await Task.Delay(250, request.Token);
            await PreviewFilesAsync(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { if (!request.IsCancellationRequested && _active) { Error = error.Message; Notify(); } }
        finally { if (ReferenceEquals(_filePreviewCancellation, request)) _filePreviewCancellation = null; }
    }
    private void LoadScopeSelection()
    {
        var folder = _scopeDraft!.Draft.SourceFolders.Single(f => Guid.Parse(f.Id) == _navigation.FolderId);
        var scope = IsMinecraftScope ? folder.MinecraftRegionSelection : folder.BackupScopeOverride ?? _scopeDraft.Draft.BackupScope;
        if (MinecraftRegionBackupPolicy.ReadSelection(scope) is { } metadata)
            _scopeSelections.AddRange(metadata.Selections);
        else if (IsMinecraftScope && scope is not null)
            Details = I18n.GetString("MinecraftRegionBackup_SelectionUnavailable");
        else if (!IsMinecraftScope && (scope?.IsPluginScopeEnabled == true || folder.SourceScope.IsPartial))
            Details = I18n.GetString("SpatialWorkspace_LegacyScope");
        if (IsMinecraftScope && ScopeWorld is null)
            Status = I18n.GetString(LeftDescription?.Worlds.Count > 1
                ? "MinecraftRegionBackup_MultipleWorlds" : "MinecraftRegionBackup_SingleWorldRequired");
        UpdateScopeSummary();
    }
    private void EditScopeArea(SpatialScopeSelection area, bool additive, bool remove)
    {
        if (!additive && !remove) _scopeSelections.Clear();
        if (remove)
        {
            var remaining = _scopeSelections.SelectMany(s => s.WorldId != area.WorldId || s.LayerId != area.LayerId ? new[] { s }
                : SpatialSelectionGeometry.Subtract(s.Bounds, area.Bounds).Select(b => s with { Bounds = b })).ToArray();
            if (remaining.Length > 128) throw new InvalidOperationException(I18n.GetString("SpatialWorkspace_SelectionLimit"));
            _scopeSelections.Clear(); _scopeSelections.AddRange(remaining);
        }
        else
        {
            if (_scopeSelections.Count >= 128) { Error = I18n.GetString("SpatialWorkspace_SelectionLimit"); Notify(); return; }
            _scopeSelections.Add(area);
        }
        _scopePreview = null; UpdateScopeSummary();
    }
    private void UpdateScopeSummary()
    {
        Counts = I18n.Format("SpatialWorkspace_ScopeCount", _scopeSelections.Count);
        if (IsScopeInactive) Counts += Environment.NewLine + I18n.GetString("MinecraftRegionBackup_PreviewInactive");
        if (_drawnBoundary.Length > 0) Counts = _drawnBoundary + Environment.NewLine + Counts;
        if (_scopeSelections.Count > 0)
            Counts += Environment.NewLine + I18n.GetString(_filesReady ? "SpatialScope_FilesReady" : "SpatialScope_FilesPending");
        Items.Clear();
        for (var i = 0; i < _scopeSelections.Count; i++)
        {
            var selection = _scopeSelections[i]; var b = selection.Bounds;
            var title = I18n.Format("SpatialWorkspace_AreaTitle", i + 1, b.MinX, b.MinY, b.MaxX, b.MaxY);
            var details = I18n.GetString("SpatialWorkspace_ScopeLegend");
            if (_scopePreview is not null) details += "\n\n" + I18n.GetString("SpatialWorkspace_ScopeIncludes") + "\n" + string.Join("\n", _scopePreview.IncludePatterns);
            Items.Add(new(new("scope-" + i, title, details, "Selected", false, [new(selection.WorldId, selection.LayerId, b)])));
        }
        Notify(); OverlayChanged?.Invoke();
    }
    private async Task<SpatialScopeResult> ResolveScopeAsync(CancellationToken token, IReadOnlyList<SpatialScopeSelection>? requested = null)
    {
        var selections = (requested ?? _scopeSelections).ToArray();
        if (selections.Length == 0) throw new InvalidOperationException(I18n.GetString("SpatialWorkspace_EmptySelection"));
        if (IsMinecraftScope && (ScopeWorld is not { } world || selections.Any(area => area.WorldId != world)))
            throw new InvalidOperationException(I18n.GetString("MinecraftRegionBackup_SingleWorldRequired"));
        var source = new SpatialPreviewSource(_origin, _origin.Folders.Single(f => f.FolderId == _navigation.FolderId), Guid.NewGuid());
        return await Task.Run(async () =>
        {
            using var lease = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialScopeSelectionCapability>(new(_origin.Kind.OwnerId.Value), c => c.Kind == _origin.Kind, token)
                ?? throw new InvalidOperationException(I18n.GetString("SpatialWorkspace_ScopeUnavailable"));
            using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
            var result = await lease.Capability.ResolveSelectionAsync(new(source, selections), lease.Context);
            token.ThrowIfCancellationRequested();
            if (result.ScopeId.OwnerId != _origin.Kind.OwnerId || result.EffectiveSelections.Count > 128 || result.Parameters.Count > 128)
                throw new InvalidOperationException("Invalid spatial scope response.");
            _ = BackupSourceScopePatternSet.NormalizeAndValidate(result.IncludePatterns);
            return result with { Parameters = result.Parameters.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
                EffectiveSelections = result.EffectiveSelections.ToArray(), IncludePatterns = result.IncludePatterns.ToArray(), Diagnostics = result.Diagnostics.ToArray() };
        }, token);
    }
    private Task EditScopeAreaAsync(SpatialScopeSelection area, bool additive, bool remove) => RunAsync(async token =>
    {
        InvalidateFilePreview();
        var previous = _scopeSelections.ToArray();
        try
        {
            var normalized = await ResolveScopeAsync(token, [area]);
            _drawnBoundary = I18n.Format("SpatialScope_Boundaries", DescribeBounds(area.Bounds),
                string.Join(" · ", normalized.EffectiveSelections.Select(s => DescribeBounds(s.Bounds))));
            if (!additive && !remove) _scopeSelections.Clear();
            foreach (var selection in normalized.EffectiveSelections) EditScopeArea(selection, true, remove);
            if (_scopeSelections.Count > 0)
            {
                _scopePreview = await ResolveScopeAsync(token);
                _scopeSelections.Clear(); _scopeSelections.AddRange(_scopePreview.EffectiveSelections);
            }
            UpdateScopeSummary();
            if (_scopeSelections.Count > 0) TaskObserver.Observe(UpdateFilePreviewAfterEditAsync(), nameof(SpatialWorkspaceViewModel));
        }
        catch { _scopeSelections.Clear(); _scopeSelections.AddRange(previous); UpdateScopeSummary(); throw; }
    });
    public Task PreviewScopeAsync() => RunAsync(async token =>
    {
        InvalidateFilePreview();
        await PreviewFilesAsync(token);
    });
    private async Task PreviewFilesAsync(CancellationToken token)
    {
        var preview = _scopePreview ?? await ResolveScopeAsync(token);
        var boundary = await ResolveProposedScopeAsync(ToScopeSettings(preview), token);
        token.ThrowIfCancellationRequested();
        if (!_active) return;
        _filesReady = true;
        Status = I18n.GetString("SpatialScope_FilesReady");
        Details = I18n.GetString(IsScopeInactive ? "MinecraftRegionBackup_IncludesWhenEnabled" : "SpatialWorkspace_ScopeIncludes")
            + "\n" + string.Join("\n", boundary.EffectiveFolder.SourceScope.IncludePatterns)
            + "\n\n" + I18n.GetString("SpatialWorkspace_ScopeFilters") + "\n" + string.Join("\n", boundary.Boundary.Rules.Select(rule => I18n.Format("Filter_RuleSummary", I18n.GetString("Filter_Target" + rule.Target + ".Content"), rule.Pattern)));
        UpdateScopeSummary();
    }
    public Task SaveScopeAsync() => RunAsync(async token =>
    {
        var preview = await ResolveScopeAsync(token);
        var scope = ToScopeSettings(preview);
        await ResolveProposedScopeAsync(scope, token);
        await CommitScopeAsync(scope, token);
    });
    public Task ResetScopeAsync(bool inherit) => RunAsync(async token =>
    {
        InvalidateFilePreview();
        _scopePreview = null;
        _drawnBoundary = "";
        await CommitScopeAsync(inherit ? null : new BackupScopeSettings(), token);
        _scopeSelections.Clear(); LoadScopeSelection();
    });

    private static BackupScopeSettings ToScopeSettings(SpatialScopeResult preview) => new()
    {
        OwnerId = preview.ScopeId.OwnerId.Value,
        ScopeId = preview.ScopeId.ScopeId,
        Parameters = preview.Parameters.ToDictionary(p => p.Key, p => p.Value),
        SpatialSelection = new(MinecraftRegionBackupPolicy.ParametersDigest(preview.Parameters), preview.EffectiveSelections.ToImmutableArray())
    };

    private async Task<HistorySourceBoundaryResolution> ResolveProposedScopeAsync(BackupScopeSettings scope, CancellationToken token)
    {
        var candidate = ConfigSnapshotMapper.Copy(_scopeDraft!.Draft);
        var folder = candidate.SourceFolders.Single(f => Guid.Parse(f.Id) == _navigation.FolderId);
        if (IsMinecraftScope) candidate.MinecraftRegionBackupEnabled = true;
        SetScope(folder, scope);
        var boundary = await Task.Run(async () => await HistorySourceBoundaryResolver.ResolveAsync(candidate, folder, token), token);
        if (boundary.IsBlocked) throw new InvalidOperationException(OperationDiagnosticFormatter.Summary(boundary.Diagnostics));
        return boundary;
    }

    private void SetScope(ManagedFolder folder, BackupScopeSettings? scope)
    {
        if (IsMinecraftScope) folder.MinecraftRegionSelection = scope;
        else folder.BackupScopeOverride = scope;
    }

    private async Task CommitScopeAsync(BackupScopeSettings? scope, CancellationToken token)
    {
        var draft = _scopeDraft!.Draft;
        var folder = draft.SourceFolders.Single(f => Guid.Parse(f.Id) == _navigation.FolderId);
        var prior = IsMinecraftScope ? folder.MinecraftRegionSelection : folder.BackupScopeOverride;
        SetScope(folder, scope);
        try
        {
            if (draft.ArtifactTransformPolicy?.ExperimentalEnabled == true && !ExperimentalArtifactPolicyService.SupportsConfiguration(draft))
                throw new InvalidOperationException(I18n.GetString("SpatialWorkspace_P3Conflict"));
            var result = await _scopeDraft.CommitAsync(token);
            if (!result.Success) throw new InvalidOperationException(result.ErrorMessage);
        }
        catch
        {
            SetScope(folder, prior);
            throw;
        }
        await ClosePanesAsync();
        _config = ConfigSnapshotMapper.Copy(_scopeDraft.LastCommittedSnapshot!); _origin = PluginV3ModelMapper.ToSnapshot(_config);
        await OpenPanesAsync(token);
        Details = I18n.GetString(IsScopeInactive ? "MinecraftRegionBackup_SavedInactive" : "SpatialWorkspace_ScopeSaved"); Notify();
    }
}
