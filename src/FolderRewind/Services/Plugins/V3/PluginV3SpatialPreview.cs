using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Operations;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins.V3;

internal sealed class PluginV3SpatialPreview
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _calls = [];
    private bool _closed;
    private Task? _closeTask;
    private readonly ConfigSnapshot? _origin;
    private readonly DirectoryPathLease? _standaloneRoot;
    private readonly FolderSnapshot _originFolder;
    public SpatialPreviewSource Source { get; }
    public string CameraIdentity { get; }
    public bool IsHistorical { get; }
    public string OriginalPath => _originFolder.Path;
    private PluginV3SpatialPreview(SpatialPreviewSource source, ConfigSnapshot origin, string? versionIdentity = null)
    {
        Source = source; _origin = origin; IsHistorical = versionIdentity is not null;
        _originFolder = origin.Folders.Single(f => f.FolderId == source.Folder.FolderId);
        CameraIdentity = _originFolder.Path + (versionIdentity is null ? "" : "|history:" + versionIdentity);
    }
    private PluginV3SpatialPreview(SpatialPreviewSource source, DirectoryPathLease root)
    {
        Source = source;
        _originFolder = source.Folder;
        _standaloneRoot = root;
        CameraIdentity = root.PhysicalPath;
    }

    internal static PluginV3SpatialPreview OpenStandalone(ConfigKindRef kind, Guid id, DirectoryPathLease root, string name, SpatialFixedInput? fixedInput = null, string? world = ".")
        => new(new(null, new(id, root.PhysicalPath, name, new Dictionary<StateOwnerId, ProviderStateSnapshot>()), Guid.NewGuid())
            { StandaloneKind = kind, FixedInput = fixedInput, WorldId = world, CacheBudgetBytes = 64L * 1024 * 1024 }, root);

    public static PluginV3SpatialPreview Open(string configId, Guid folderId)
    {
        var config = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == configId);
        var snapshot = PluginV3ModelMapper.ToSnapshot(config);
        return new(new(snapshot, snapshot.Folders.Single(f => f.FolderId == folderId), Guid.NewGuid()), snapshot);
    }
    public static PluginV3SpatialPreview Open(HistoricalPreviewWorkspace workspace)
    {
        var origin = workspace.Origin;
        var folder = origin.Folders.Single(f => f.FolderId == workspace.FolderId);
        return new(new(origin, folder, Guid.NewGuid()) { IsPartial = workspace.IsPartial,
            FixedInput = new(workspace.Version.VersionId + "/" + workspace.RepresentationId, workspace.DirectoryPath, workspace.Version.VersionId + "/" + workspace.RepresentationId) }, origin, workspace.Version.VersionId.ToString());
    }
    internal static PluginV3SpatialPreview OpenFixed(ConfigSnapshot origin, Guid folderId, SpatialFixedInput input, bool partial, string? worldId = null)
        => new(new(origin, origin.Folders.Single(f => f.FolderId == folderId), Guid.NewGuid())
            { FixedInput = input, IsPartial = partial, WorldId = worldId, CacheBudgetBytes = 64L * 1024 * 1024 }, origin, input.Identity);
    internal static PluginV3SpatialPreview OpenWorld(ConfigSnapshot origin, Guid folderId, string? worldId)
        => new(new(origin, origin.Folders.Single(f => f.FolderId == folderId), Guid.NewGuid()) { WorldId = worldId, CacheBudgetBytes = 64L * 1024 * 1024 }, origin);
    public static bool IsCurrent(ConfigSnapshot origin, Guid folderId)
    {
        var config = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(c => c.Id == origin.ConfigId);
        if (config is null) return false;
        var folder = origin.Folders.Single(f => f.FolderId == folderId);
        return new ConfigRevision(config.ConfigRevision) == origin.Revision
            && PluginV3ModelMapper.ToKind(config) == origin.Kind
            && config.SourceFolders.Any(f => Guid.TryParse(f.Id, out var id)
                && id == folder.FolderId && f.Path == folder.Path);
    }
    public static bool CanPreview(BackupConfig config)
    {
        var kind = PluginV3ModelMapper.ToKind(config);
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialPreviewCapability>(new(kind.OwnerId.Value), c => c.Kind == kind);
        return lease is not null;
    }
    public bool IsCurrent() => _origin is null ? !_closed : IsCurrent(_origin, _originFolder.FolderId);
    internal static bool CanUseWorkspace(BackupConfig config, SpatialWorkspaceMode mode)
    {
        var kind = PluginV3ModelMapper.ToKind(config); var owner = new PluginId(kind.OwnerId.Value);
        using var preview = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialPreviewCapability>(owner, c => c.Kind == kind);
        if (preview is null || mode != SpatialWorkspaceMode.Scope && preview.Capability is not IFixedSpatialPreviewCapability) return false;
        if (mode == SpatialWorkspaceMode.Compare)
        { using var compare = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialComparisonCapability>(owner, c => c.Kind == kind); return compare is not null; }
        if (mode == SpatialWorkspaceMode.Scope)
        { using var scope = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialScopeSelectionCapability>(owner, c => c.Kind == kind); return scope is not null; }
        return true;
    }
    public Task<SpatialPreviewDescription> DescribeAsync(CancellationToken token)
        => RunAsync((d, ct) => d.DescribeAsync(Source, ct), token);
    public Task<SpatialPreviewTile> RenderAsync(SpatialPreviewTileRequest request, CancellationToken token)
        => RunAsync((d, ct) => d.RenderAsync(request, ct), token);
    public Task UpdateDemandAsync(SpatialPreviewDemand demand)
        => RunAsync(async (d, ct) => { await d.UpdateDemandAsync(demand, ct); return true; }, CancellationToken.None, cleanup: demand.Tiles.Count == 0);
    public Task<SpatialPreviewPoint> InspectAsync(SpatialPreviewPointRequest request, CancellationToken token)
        => RunAsync((d, ct) => d.InspectAsync(request, ct), token);
    public Task<SpatialPreviewNavigation> GetNavigationTargetsAsync(CancellationToken token)
        => RunAsync((d, ct) => d.GetNavigationTargetsAsync(Source, ct), token);
    private Task<T> RunAsync<T>(Func<SpatialPreviewDispatcher, CancellationToken, ValueTask<T>> action, CancellationToken token, bool cleanup = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!cleanup && !IsCurrent()) throw new InvalidOperationException(I18n.GetString("Preview_SourceChanged"));
            var task = Task.Run(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
                using var scope = NativeHostMutationContext.EnterCoordinatorCallback();
                return await action(new(PluginV3RuntimeService.Runtime), linked.Token).ConfigureAwait(false);
            }, token);
            _calls.Add(task);
            _ = task.ContinueWith(t => { lock (_gate) _calls.Remove(t); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }
    public Task CloseAsync()
    {
        lock (_gate)
        {
            if (_closeTask is not null) return _closeTask;
            _closed = true;
            _lifetime.Cancel();
            return _closeTask = CloseCoreAsync(_calls.ToArray());
        }
    }
    private async Task CloseCoreAsync(Task[] calls)
    {
        // Drain initialization too: a late Describe must not resurrect a generation after cleanup.
        try { await Task.WhenAll(calls).ConfigureAwait(false); } catch { /* Original callers observe errors. */ }
        using var scope = NativeHostMutationContext.EnterCoordinatorCallback();
        try { await new SpatialPreviewDispatcher(PluginV3RuntimeService.Runtime).CloseAsync(Source).ConfigureAwait(false); }
        finally { _standaloneRoot?.Dispose(); _lifetime.Dispose(); }
    }
    public static string Localize(LocalizedText value) => I18n.PickBest(value.Translations, value.Default) ?? value.Default;
}
