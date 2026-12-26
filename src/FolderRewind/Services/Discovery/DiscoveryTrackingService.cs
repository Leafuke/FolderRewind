using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.Configuration;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.Services;

internal static partial class DiscoveryTrackingService
{
    internal static bool Migrate(AppConfig config, bool createdDefault)
    {
        var settings = config.DiscoveryTracking = config.DiscoveryTracking?.Copy() ?? new();
        const string owner = ConfigSchema.MineRewindPluginId;
        var plugins = config.GlobalSettings.Plugins;
        plugins.TypedSettings.TryGetValue(owner, out var legacy);
        var hasMineRewind = plugins.EnabledIntent.ContainsKey(owner) || config.BackupConfigs.Any(project =>
            string.Equals(project.Kind.OwnerId, owner, StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.RequiredPluginId, owner, StringComparison.OrdinalIgnoreCase));
        return settings.Initialize(createdDefault, hasMineRewind, legacy);
    }

    internal static DiscoveryTrackingSettings ForRemoval(DiscoveryTrackingSettings previous, string root)
    {
        var next = previous.Copy();
        next.Exclude(root);
        return next;
    }

    internal static DiscoveryTrackingSettings ForDeletion(DiscoveryTrackingSettings previous, BackupConfig project)
    {
        var next = previous.Copy();
        next.ProjectModes.Remove(project.Id);
        if (project.DiscoveryOrigin is { } origin)
        {
            next.ForgetInstance(origin.Identity);
            foreach (var item in origin.ReviewedBaseline.Sources)
                next.Exclude(item.NormalizedRootPath);
        }
        if (!string.IsNullOrWhiteSpace(project.HostOrigin.DiscoveryCandidateId) && !RecipeTrackingService.Owns(project)
            && !ConfigService.CurrentConfig.BackupConfigs.Any(other => other.Id != project.Id
                && other.HostOrigin.DiscoveryCandidateId == project.HostOrigin.DiscoveryCandidateId
                && other.HostOrigin.DiscoveryProviderId == project.HostOrigin.DiscoveryProviderId))
            next.ForgetPluginInstance(project.HostOrigin.DiscoveryProviderId, project.HostOrigin.DiscoveryCandidateId);
        foreach (var folder in project.SourceFolders)
            next.Exclude(folder.Path);
        return next;
    }

    internal static bool IsExcluded(BackupSetCandidate set, BackupResourceCandidate resource, bool? hasExactOwner = null)
    {
        var settings = ConfigService.CurrentConfig.DiscoveryTracking;
        if (settings.WasExcluded(resource.FixedRoot)) return true;
        return (settings.WasDeleted(set.Identity)
            || set.PluginDraftContext is { } plugin && settings.WasPluginDeleted(plugin.PluginId, plugin.CandidateId))
            && !(hasExactOwner ?? ConfigService.CurrentConfig.BackupConfigs.Any(project =>
                set.Identity.HasSameStableIdentity(project.DiscoveryOrigin?.Identity)));
    }

    internal static IReadOnlyList<BackupConfig> Owners(BackupSetCandidate set, IEnumerable<BackupConfig> configs)
    {
        var matches = DiscoverySetIdentityMatcher.FindMatches(set.Identity, configs, project => project.DiscoveryOrigin);
        if (set.PluginDraftContext is not { } plugin) return matches;
        return matches.Concat(configs.Where(project => project.DiscoveryOrigin == null
            && (project.HostOrigin.DiscoveryProviderId == plugin.ProviderId
                || project.HostOrigin.DiscoveryProviderId == plugin.PluginId)
            && project.HostOrigin.DiscoveryCandidateId == plugin.CandidateId)).Distinct().ToArray();
    }

    internal static string ManualBlockReason(BackupSetCandidate set, IReadOnlyCollection<BackupConfig>? owners = null)
    {
        var projects = owners ?? Owners(set, ConfigService.CurrentConfig.BackupConfigs);
        if (projects.Any(RecipeTrackingService.Owns) || RecipeTrackingService.Manages(set))
            return I18n.GetString("Discovery_Tracking_Managed");
        return projects.Count > 1 ? I18n.GetString("Discovery_Tracking_Ambiguous") : "";
    }

    // These remain visible and selectable. A manual scan must never restore exclusions by default.
    internal static void MarkExclusions(GameDiscoveryResult result)
    {
        var index = new DiscoveryTrackingIndex(ConfigService.CurrentConfig.BackupConfigs);
        foreach (var set in result.Candidates.SelectMany(game => game.BackupSets))
        {
            var projects = index.Owners(set);
            var hasExactOwner = index.Exact(set).Any();
            foreach (var resource in set.Resources)
            {
                var sources = index.Sources(resource.FixedRoot);
                var owned = false;
                var matches = false;
                foreach (var (project, folder) in sources)
                {
                    if (!projects.Contains(project))
                    {
                        resource.ConflictWarning = I18n.GetString("Discovery_Tracking_Existing");
                        continue;
                    }
                    owned = true;
                    matches |= DiscoveryPresentationService.MatchesReviewedScope(resource, folder.SourceScope);
                }
                resource.WasExcluded = owned ? !matches : IsExcluded(set, resource, hasExactOwner)
                    || index.Reviewed(resource.FixedRoot).Any(projects.Contains);
            }
        }
    }
}
