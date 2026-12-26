using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Operations;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins.V3;

/// <summary>
/// v3 Discovery 的 Host 适配层。插件只产生候选草稿；稳定 Config/Folder 身份、
/// 重复检测、默认目录和原子持久化全部由 Host 决定。
/// </summary>
public static class PluginV3DiscoveryService
{
    internal sealed record DiscoveredFolder(ManagedFolder Folder, string CandidateId, bool IsAuxiliary);

    internal static async Task<IReadOnlyList<DiscoveredFolder>> DiscoverFoldersAsync(
        BackupConfig config,
        string userRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(userRoot)) return [];

        var pluginId = new PluginId(config.Kind.OwnerId);
        var coordinator = new PluginDiscoveryCoordinator(
            PluginV3RuntimeService.Runtime,
            NoCommitDiscoveryDraftStore.Instance);
        var run = await coordinator.DiscoverAsync(
            pluginId,
            new FolderRewind.Plugin.Abstractions.DiscoveryRequest([userRoot]),
            autoCreateConfigs: false,
            cancellationToken).ConfigureAwait(false);
        if (!run.Discovery.Diagnostics.Any(value => value.Severity == DiagnosticSeverity.Error
            || value.Code == "minerewind.discovery_budget"))
            await PluginV3DiscoveryRootService.RememberUserRootsAsync(pluginId, [userRoot]).ConfigureAwait(false);
        var kind = PluginV3ModelMapper.ToKind(config);
        return (from candidate in run.Discovery.Candidates
                from draft in candidate.ConfigDrafts where draft.Kind == kind
                from folder in draft.Folders
                select new DiscoveredFolder(ToManagedFolder(folder), candidate.CandidateId, folder.IsAuxiliary)).ToArray();
    }

    internal static async Task<DiscoveryResult> ScanAsync(PluginId owner, string? root, CancellationToken token)
    {
        var roots = root is null ? await PluginV3DiscoveryRootService.BuildDefaultRootsAsync(owner)
            : PluginV3DiscoveryRootService.NormalizeUserRoots([root]);
        var coordinator = new PluginDiscoveryCoordinator(PluginV3RuntimeService.Runtime, NoCommitDiscoveryDraftStore.Instance);
        var run = await coordinator.DiscoverAsync(owner, new(roots) { IncludeKnownLocations = root is null }, false, token);
        return run.Discovery;
    }

    public static Task RunStartupDiscoveryAsync(CancellationToken token = default) =>
        DiscoveryTrackingService.RunStartupAsync(token);

    internal static string DescribeDiscoveryDiagnostic(PluginDiagnostic diagnostic)
    {
        var text = OperationDiagnosticFormatter.Describe(diagnostic);
        return diagnostic.Arguments.TryGetValue("path", out var path) && !string.IsNullOrEmpty(path)
            ? $"{text} · {path} ({diagnostic.Code})" : $"{text} ({diagnostic.Code})";
    }

    internal static bool Covers(string root, string path)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path)) return false;
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static bool IsRepresented(PluginId owner, DiscoveryCandidate candidate, ConfigDraft draft)
        => ConfigService.CurrentConfig.BackupConfigs.Where(c => PluginV3ModelMapper.ToKind(c) == draft.Kind)
            .Any(c => c.HostOrigin.DiscoveryProviderId == owner.Value && c.HostOrigin.DiscoveryCandidateId == candidate.CandidateId
                || c.DiscoveryOrigin?.Identity is { } identity && identity.ProviderId == owner.Value && identity.SetId == candidate.CandidateId
                || c.SourceFolders.Any(f => draft.Folders.Any(d => Covers(f.Path, d.Path))
                    || candidate.CollectionRoot is { } collection && string.Equals(Path.GetDirectoryName(f.Path), collection, StringComparison.OrdinalIgnoreCase)));

    internal static BackupConfig BuildProject(PluginId owner, DiscoveryCandidate candidate, ConfigDraft draft, IEnumerable<BackupConfig> pending)
    {
        var names = ConfigService.CurrentConfig.BackupConfigs.Concat(pending).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = draft.SuggestedName;
        for (int i = 2; names.Contains(name); i++) name = $"{draft.SuggestedName} ({i})";
        var config = new BackupConfig
        {
            Name = name, DestinationPath = ConfigService.BuildDefaultDestinationPath(name),
            Kind = new() { OwnerId = draft.Kind.OwnerId.Value, KindId = draft.Kind.KindId },
            RequiredPluginId = owner.Value,
            HostOrigin = new() { DiscoveryProviderId = owner.Value, DiscoveryCandidateId = candidate.CandidateId },
            ProviderStates = !draft.Folders.Any(folder => !folder.IsAuxiliary) ? new Dictionary<string, ProviderStatePayload>()
                : draft.ProviderStates.ToDictionary(p => p.Key.Value,
                p => new ProviderStatePayload { SchemaVersion = p.Value.SchemaVersion, Data = p.Value.Data.Clone() }, StringComparer.OrdinalIgnoreCase)
        };
        foreach (var folder in draft.Folders) config.SourceFolders.Add(ToManagedFolder(folder));
        return config;
    }

    private static ManagedFolder ToManagedFolder(FolderDraft draft)
        => new()
        {
            Id = Guid.NewGuid().ToString(),
            Path = draft.Path,
            DisplayName = draft.DisplayName,
            CoverImagePath = ResolveDefaultCoverImagePath(draft.Path),
            ProviderStates = draft.ProviderStates.ToDictionary(
                pair => pair.Key.Value,
                pair => new ProviderStatePayload
                {
                    SchemaVersion = pair.Value.SchemaVersion,
                    Data = pair.Value.Data.Clone()
                },
                StringComparer.OrdinalIgnoreCase)
        };

    private static string ResolveDefaultCoverImagePath(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return string.Empty;
        try
        {
            var iconPath = Path.Combine(folderPath, "icon.png");
            return File.Exists(iconPath) ? iconPath : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private sealed class NoCommitDiscoveryDraftStore : IDiscoveryDraftStore
    {
        public static NoCommitDiscoveryDraftStore Instance { get; } = new();

        public ValueTask CommitAsync(DiscoveryDraftCommit commit, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The preview discovery store cannot commit drafts.");
    }
}
