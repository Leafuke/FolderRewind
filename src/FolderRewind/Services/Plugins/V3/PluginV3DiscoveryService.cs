using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Operations;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins.V3;

/// <summary>
/// v3 Discovery 的 Host 适配层。插件只产生候选草稿；稳定 Config/Folder 身份、
/// 重复检测、默认目录和原子持久化全部由 Host 决定。
/// </summary>
public static class PluginV3DiscoveryService
{
    public static async Task<IReadOnlyList<ManagedFolder>> DiscoverFoldersAsync(
        BackupConfig config,
        string userRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(userRoot)) return Array.Empty<ManagedFolder>();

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
        return run.Discovery.Candidates
            .SelectMany(candidate => candidate.ConfigDrafts)
            .Where(draft => draft.Kind == kind)
            .SelectMany(draft => draft.Folders)
            .Select(ToManagedFolder)
            .ToArray();
    }

    internal static async Task<DiscoveryResult> ScanAsync(PluginId owner, string? root, CancellationToken token)
    {
        var roots = root is null ? await PluginV3DiscoveryRootService.BuildDefaultRootsAsync(owner)
            : PluginV3DiscoveryRootService.NormalizeUserRoots([root]);
        var coordinator = new PluginDiscoveryCoordinator(PluginV3RuntimeService.Runtime, NoCommitDiscoveryDraftStore.Instance);
        var run = await coordinator.DiscoverAsync(owner, new(roots) { IncludeKnownLocations = root is null }, false, token);
        return run.Discovery;
    }

    public static async Task RunStartupDiscoveryAsync(CancellationToken token = default)
    {
        foreach (var owner in PluginV3RuntimeService.GetActivePlugins())
        {
            var settings = await UiDispatcherService.RunOnUiAsync(() =>
                (Supplement: Enabled(owner, "AutoDiscoverSaves", owner.Value == "com.folderrewind.minerewind"),
                 Create: Enabled(owner, "AutoCreateConfigs", false)));
            if (!settings.Supplement && !settings.Create) continue;

            string? firstWarning = null;
            void Report(string name, string message)
            {
                var warning = name + " · " + message;
                firstWarning ??= warning;
                LogService.LogWarning(warning, "PluginV3Discovery");
            }

            var added = 0;
            var created = 0;
            if (settings.Supplement)
            {
                var projects = await UiDispatcherService.RunOnUiAsync(() => ConfigService.CurrentConfig.BackupConfigs
                    .Where(c => c.Kind.OwnerId == owner.Value).Select(c => (c.Id, c.Name)).ToArray());
                foreach (var (id, name) in projects)
                {
                    token.ThrowIfCancellationRequested();
                    try { added += await SupplementProjectAsync(owner, id, Report, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Report(name, ex.Message); }
                }
            }
            if (settings.Create)
            {
                try { created = await CreateNewProjectsAsync(owner, Report, token); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Report(owner.Value, ex.Message); }
            }
            if (created == 0 && added == 0 && firstWarning is null) continue;
            await UiDispatcherService.RunOnUiAsync(() =>
            {
                var summary = I18n.Format("WorldTools_StartupResult", created, added);
                if (firstWarning is not null) NotificationService.ShowWarning(summary + Environment.NewLine + firstWarning);
                else NotificationService.ShowSuccess(summary);
            });
        }
    }

    private static async Task<int> SupplementProjectAsync(PluginId owner, string id, Action<string, string> report, CancellationToken token)
    {
        var snapshot = await UiDispatcherService.RunOnUiAsync(() =>
        {
            var current = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(c => c.Id == id);
            return current is null ? default : (Config: PluginV3ModelMapper.ToSnapshot(current), Signature: NativeHistoryConfigLease.Signature(current));
        });
        if (snapshot.Config is not { } config) return 0;
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IConfigReconciliationCapability>(owner, p => p.Kind == config.Kind, token);
        if (lease is null) return 0;
        var proposal = await lease.Capability.ProposeAsync(new(config, "startup"), lease.Context);
        if (proposal is null) return 0;
        foreach (var diagnostic in proposal.Diagnostics) report(config.Name, DescribeDiscoveryDiagnostic(diagnostic));
        if (proposal.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) return 0;
        if (proposal.ConfigId != id || proposal.ExpectedRevision != config.Revision || proposal.Changes.Any(c => c is not AddFolderChange))
            throw new InvalidDataException(I18n.GetString("WorldTools_InvalidProposal"));
        var additions = proposal.Changes.Cast<AddFolderChange>().Select(c => ToManagedFolder(c.Folder)).ToArray();
        if (additions.Length == 0) return 0;
        await UiDispatcherService.RunOnUiAsync(() =>
        {
            var current = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == id);
            return BackupSetupCoordinator.AddSourcesAsync(current, snapshot.Signature!, additions, token);
        });
        return additions.Length;
    }

    internal static string DescribeDiscoveryDiagnostic(PluginDiagnostic diagnostic)
    {
        var text = OperationDiagnosticFormatter.Describe(diagnostic);
        return diagnostic.Arguments.TryGetValue("path", out var path) && !string.IsNullOrEmpty(path)
            ? $"{text} · {path} ({diagnostic.Code})" : $"{text} ({diagnostic.Code})";
    }

    private static async Task<int> CreateNewProjectsAsync(PluginId owner, Action<string, string> report, CancellationToken token)
    {
        var result = await ScanAsync(owner, null, token);
        foreach (var diagnostic in result.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Information))
            report(owner.Value, DescribeDiscoveryDiagnostic(diagnostic));
        var manifest = PluginV3RuntimeService.FindManifest(owner);
        var created = 0;
        foreach (var candidate in result.Candidates)
        foreach (var draft in candidate.ConfigDrafts)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (manifest?.ConfigKinds.Any(k => k.Kind == draft.Kind && k.Kind.OwnerId.Value == owner.Value) != true)
                    throw new InvalidDataException(I18n.GetString("WorldTools_InvalidProposal"));
                var made = await UiDispatcherService.RunOnUiAsync(async () =>
                {
                    if (IsRepresented(owner, candidate, draft)) return false;
                    var config = BuildProject(owner, candidate, draft, []);
                    var destinations = ConfigService.CurrentConfig.BackupConfigs.Select(c => c.DestinationPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    config.DestinationPath = await Task.Run(() => AvailableDestination(config.DestinationPath, destinations, token), token);
                    await BackupSetupCoordinator.CommitAsync([config], token: token,
                        requireCurrent: () => !IsRepresented(owner, candidate, draft));
                    return true;
                });
                if (made) created++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { report(candidate.DisplayName, ex.Message); }
        }
        return created;
    }

    private static string AvailableDestination(string suggested, IReadOnlySet<string> assigned, CancellationToken token)
    {
        var candidate = suggested;
        for (int i = 2; assigned.Contains(candidate) || Directory.Exists(candidate) || File.Exists(candidate); i++)
        {
            token.ThrowIfCancellationRequested();
            candidate = $"{suggested} ({i})";
        }
        return candidate;
    }

    private static bool Enabled(PluginId owner, string key, bool fallback)
        => ConfigService.CurrentConfig.GlobalSettings.Plugins.TypedSettings.TryGetValue(owner.Value, out var settings)
            && settings.TryGetValue(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : fallback;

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
            ProviderStates = draft.ProviderStates.ToDictionary(p => p.Key.Value,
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
