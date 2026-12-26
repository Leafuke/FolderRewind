using FolderRewind.Models;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.Services;

// One synchronous discovery pass. Never use a path or an external alias as permission to modify a project.
internal sealed class DiscoveryTrackingIndex
{
    private readonly Dictionary<string, string?> _canonical = new(StringComparer.Ordinal);
    private readonly ILookup<string, (BackupConfig Project, ManagedFolder Folder)> _sources;
    private readonly ILookup<string, BackupConfig> _reviewed;
    private readonly ILookup<(string, string, string), BackupConfig> _stable;
    private readonly ILookup<(string, string, string), BackupConfig> _external;
    private readonly ILookup<(string, string), BackupConfig> _plugins;

    public DiscoveryTrackingIndex(IEnumerable<BackupConfig> projects)
    {
        var all = projects.ToArray();
        var bound = all.Where(p => p.DiscoveryOrigin?.Identity is not null).ToArray();
        _sources = all.SelectMany(p => p.SourceFolders.Select(f => (Project: p, Folder: f, Path: Normalize(f.Path))))
            .Where(row => row.Path is not null).ToLookup(row => row.Path!, row => (row.Project, row.Folder), StringComparer.OrdinalIgnoreCase);
        _reviewed = all.Where(p => p.DiscoveryOrigin is not null)
            .SelectMany(p => p.DiscoveryOrigin!.ReviewedBaseline.Sources.Select(s => (Project: p, Path: Normalize(s.NormalizedRootPath))))
            .Where(row => row.Path is not null).ToLookup(row => row.Path!, row => row.Project, StringComparer.OrdinalIgnoreCase);
        _stable = bound.ToLookup(p => StableKey(p.DiscoveryOrigin!.Identity));
        _external = bound.SelectMany(p => p.DiscoveryOrigin!.Identity.ExternalIdentityKeys()
            .Select(key => (Key: ExternalKey(p.DiscoveryOrigin.Identity, key), Project: p)))
            .ToLookup(row => row.Key, row => row.Project);
        _plugins = all.ToLookup(p => (p.HostOrigin.DiscoveryProviderId, p.HostOrigin.DiscoveryCandidateId));
    }

    public bool Invalidated { get; set; }
    public string? Normalize(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (!_canonical.TryGetValue(path, out var key))
            _canonical[path] = key = DiscoveryPathPolicy.TryNormalizeAbsolutePath(path, out var normalized) ? normalized : null;
        return key;
    }

    public IEnumerable<(BackupConfig Project, ManagedFolder Folder)> Sources(string path)
        => Normalize(path) is { } key ? _sources[key] : [];

    public IEnumerable<BackupConfig> Reviewed(string path)
        => Normalize(path) is { } key ? _reviewed[key] : [];

    private static (string, string, string) StableKey(DiscoverySetIdentity identity)
        => (identity.ProviderId.ToUpperInvariant(), identity.DefinitionId, identity.SetId);

    private static (string, string, string) ExternalKey(DiscoverySetIdentity identity, string key)
        => (identity.ProviderId.ToUpperInvariant(), identity.SetId, key.ToUpperInvariant());

    public IEnumerable<BackupConfig> Exact(BackupSetCandidate set) => _stable[StableKey(set.Identity)];

    public IEnumerable<BackupConfig> PluginCandidates(BackupSetCandidate set) => set.PluginDraftContext is { } plugin
        ? _plugins[(plugin.PluginId, plugin.CandidateId)].Concat(_plugins[(plugin.ProviderId, plugin.CandidateId)])
        : [];

    public HashSet<BackupConfig> Owners(BackupSetCandidate set)
    {
        var owners = Exact(set).ToHashSet();
        if (owners.Count == 0)
            foreach (var key in set.Identity.ExternalIdentityKeys())
                owners.UnionWith(_external[ExternalKey(set.Identity, key)]);
        owners.UnionWith(PluginCandidates(set).Where(p => p.DiscoveryOrigin is null));
        return owners;
    }
}
