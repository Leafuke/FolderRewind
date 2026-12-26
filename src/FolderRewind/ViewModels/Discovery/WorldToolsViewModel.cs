using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed class DiscoveredWorldRow
{
    internal DiscoveryCandidate Candidate { get; }
    internal ConfigDraft Project { get; }
    internal FolderDraft Folder { get; }
    public string Heading { get; }
    public string InstanceName => Candidate.DisplayName;
    public string Glyph => Folder.IsAuxiliary ? "\uE8B7" : "\uE909";
    public string Name => Folder.DisplayName;
    public string Path => Folder.Path;
    public string Status { get; }
    public bool CanCreate { get; }
    public bool CanBrowse { get; }
    private bool _selected;
    internal event Action? SelectionChanged;
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            SelectionChanged?.Invoke();
        }
    }

    public override string ToString() => Name + " · " + InstanceName;

    public bool Matches(string query) => Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        || Heading.Contains(query, StringComparison.CurrentCultureIgnoreCase) || Path.Contains(query, StringComparison.OrdinalIgnoreCase);

    internal DiscoveredWorldRow(DiscoveryCandidate candidate, ConfigDraft project, FolderDraft folder,
        string heading, string status, bool canCreate, bool canBrowse)
    {
        Candidate = candidate; Project = project; Folder = folder; Heading = heading; Status = status;
        CanCreate = canCreate; CanBrowse = canBrowse;
    }

    internal LocalWorld Select() => LocalWorld.Select(Project.Kind, Name, Path);
}

internal sealed class WorldToolsViewModel(WorldToolTarget target)
{
    public WorldToolMode Mode => target.Mode;
    public LocalWorld? Left { get; set; }
    public LocalWorld? Right { get; set; }
    public IReadOnlyList<DiscoveredWorldRow> Rows { get; private set; } = [];
    public bool Available => PluginV3RuntimeService.Runtime.GetActiveManifest(target.Owner)?.Version == target.Version;

    public event Action? SelectionChanged;
    public int SelectedCount => Rows.Count(row => row.Selected);
    private const string LinkSkipped = "minerewind.discovery_link_skipped";
    public string ScanDetails { get; private set; } = "";
    public bool HasScanProblems { get; private set; }

    public async Task<string> ScanAsync(string? root, CancellationToken token)
    {
        var (rows, diagnostics) = await ReadAsync(root, token);
        if (root is not null && !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error || d.Code == "minerewind.discovery_budget"))
            await PluginV3DiscoveryRootService.RememberUserRootsAsync(target.Owner, [root]);
        token.ThrowIfCancellationRequested();
        Rows = rows;
        foreach (var row in rows) row.SelectionChanged += NotifySelection;
        ScanDetails = FormatDetails(diagnostics);
        HasScanProblems = diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information && d.Code != LinkSkipped);
        return I18n.Format("WorldTools_Found", rows.Count);
    }

    private void NotifySelection() => SelectionChanged?.Invoke();

    private static string FormatDetails(IReadOnlyList<PluginDiagnostic> diagnostics)
    {
        var skipped = diagnostics.Where(d => d.Code == LinkSkipped)
            .Select(d => d.Arguments.GetValueOrDefault("path")).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var lines = diagnostics.Where(d => d.Severity != DiagnosticSeverity.Information && d.Code != LinkSkipped)
            .Select(PluginV3DiscoveryService.DescribeDiscoveryDiagnostic).Distinct().ToList();
        if (skipped > 0) lines.Add(I18n.Format("WorldTools_SkippedLinks", skipped));
        return string.Join(Environment.NewLine, lines);
    }

    // A folder picker may return a single world or a collection. Only a deliberately
    // requested machine search includes known locations or offers unrelated instances.
    internal async Task<IReadOnlyList<DiscoveredWorldRow>> GetWorldChoicesAsync(string? directory, CancellationToken token)
    {
        var (rows, diagnostics) = await ReadAsync(directory, token);
        var worlds = rows.Where(row => row.CanBrowse).ToArray();
        if (directory is not null)
        {
            var exact = worlds.FirstOrDefault(row => string.Equals(System.IO.Path.TrimEndingDirectorySeparator(row.Path),
                System.IO.Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return [exact];
        }
        if (worlds.Length == 0)
        {
            var error = diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            throw new InvalidOperationException(error is null ? I18n.GetString("WorldTools_NoWorld") : PluginV3DiscoveryService.DescribeDiscoveryDiagnostic(error));
        }
        return worlds;
    }

    private async Task<(IReadOnlyList<DiscoveredWorldRow> Rows, IReadOnlyList<PluginDiagnostic> Diagnostics)> ReadAsync(string? root, CancellationToken token)
    {
        if (!Available) throw new InvalidOperationException(I18n.GetString("Tools_Unavailable"));
        var result = await Task.Run(() => PluginV3DiscoveryService.ScanAsync(target.Owner, root, token), token);
        token.ThrowIfCancellationRequested();
        var manifest = PluginV3RuntimeService.Runtime.GetActiveManifest(target.Owner);
        if (manifest?.Version != target.Version) throw new InvalidOperationException(I18n.GetString("Tools_Unavailable"));
        var projects = ConfigService.CurrentConfig.BackupConfigs;
        var rows = new List<DiscoveredWorldRow>();
        foreach (var candidate in result.Candidates)
        foreach (var draft in candidate.ConfigDrafts)
        {
            var managed = RecipeTrackingService.Manages(target.Owner.Value, candidate.CandidateId);
            var tracking = ConfigService.CurrentConfig.DiscoveryTracking;
            var kind = manifest.ConfigKinds.FirstOrDefault(k => k.Kind == draft.Kind && k.Kind.OwnerId.Value == target.Owner.Value);
            if (kind is null || target.Kind is { } requested && requested != draft.Kind) continue;
            var heading = candidate.DisplayName + " · " + PluginV3RuntimeService.Resolve(kind.DisplayName);
            using var preview = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialPreviewCapability>(target.Owner, p => p.Kind == draft.Kind);
            var canMap = preview?.Capability is IStandaloneSpatialInspector;
            foreach (var folder in draft.Folders)
            {
                if (Mode != WorldToolMode.Find && folder.IsAuxiliary) continue;
                var owners = projects.Where(c => c.SourceFolders.Any(f => PluginV3DiscoveryService.Covers(f.Path, folder.Path))).Select(c => c.Name).ToArray();
                var status = owners.Length == 0 ? I18n.GetString("WorldTools_Unmanaged") : I18n.Format("WorldTools_Managed", string.Join(", ", owners));
                if (folder.IsAuxiliary) status = I18n.GetString("WorldTools_Auxiliary") + " · " + status;
                if (Mode == WorldToolMode.Find && managed) status = I18n.GetString("Discovery_Tracking_Managed");
                else if (Mode == WorldToolMode.Find && owners.Length == 0 && (tracking.WasExcluded(folder.Path)
                    || tracking.WasPluginDeleted(target.Owner.Value, candidate.CandidateId)))
                    status = I18n.GetString("Discovery_Tracking_Excluded");
                rows.Add(new(candidate, draft, folder, heading, status, Mode == WorldToolMode.Find && owners.Length == 0 && !managed,
                    canMap && !folder.IsAuxiliary));
            }
        }
        return (rows, result.Diagnostics);
    }

    public BackupSetupNavigationParameter CreateSelection()
    {
        var drafts = new List<BackupConfig>();
        foreach (var group in Rows.Where(r => r.CanCreate && r.Selected).GroupBy(r => (r.Candidate, r.Project)))
        {
            if (RecipeTrackingService.Manages(target.Owner.Value, group.Key.Candidate.CandidateId))
                throw new InvalidOperationException(I18n.GetString("Discovery_Tracking_Managed"));
            if (group.Any(row => ConfigService.CurrentConfig.BackupConfigs.Any(c =>
                c.SourceFolders.Any(f => PluginV3DiscoveryService.Covers(f.Path, row.Path)))))
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
            var draft = group.Key.Project with { Folders = group.Select(r => r.Folder).ToArray() };
            drafts.Add(PluginV3DiscoveryService.BuildProject(target.Owner, group.Key.Candidate, draft, drafts));
        }
        if (drafts.Count == 0) throw new InvalidOperationException(I18n.GetString("GameDiscovery_PluginBatch_NothingToCommit"));
        return new(Drafts: drafts, PreserveInputRules: true);
    }
}
