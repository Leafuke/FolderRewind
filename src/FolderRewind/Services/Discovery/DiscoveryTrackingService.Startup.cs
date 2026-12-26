using FolderRewind.Models;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class DiscoveryTrackingService
{
    internal static async Task RunStartupAsync(CancellationToken token)
    {
        var request = await UiDispatcherService.RunOnUiAsync(async () =>
        {
            if (ConfigService.IsRecoveryMode) return null;
            var settings = ConfigService.CurrentConfig.DiscoveryTracking;
            if (settings.Version != 1) return null;
            if (settings.UpgradeNoticePending)
            {
                string Describe(DiscoveryTrackingMode mode) => I18n.GetString(
                    mode == DiscoveryTrackingMode.Fixed ? "Discovery_Tracking_Off" : "Discovery_Tracking_Notify");
                NotificationService.ShowInfo(I18n.Format("Discovery_Tracking_Migration",
                    Describe(settings.ExistingResources), Describe(settings.NewInstances)), autoCloseMs: 14000,
                    action: () => NavigationService.NavigateTo("Recipes", "tracking"),
                    actionText: I18n.GetString("Discovery_Tracking_Review"));
                settings.UpgradeNoticePending = false;
                if (!(await ConfigService.SaveAsync()).Success) settings.UpgradeNoticePending = true;
            }
            if (settings.NewInstances == DiscoveryTrackingMode.Fixed
                && ConfigService.CurrentConfig.BackupConfigs.All(project =>
                    settings.ForProject(project.Id) == DiscoveryTrackingMode.Fixed)) return null;
            return RecipeDiscoveryService.LocalRequest();
        }).ConfigureAwait(false);
        if (request == null) return;

        var cache = new LudusaviManifestCacheService(Path.Combine(ConfigService.ConfigDirectory, "cache", "ludusavi"));
        var providers = GameDiscoveryProviderFactory.Create(cache);
        var result = await new GameDiscoveryService(providers.Providers, providers.Diagnostics)
            .DiscoverAsync(request, null, token, OnboardingOperationBudgets.Discovery,
                OnboardingOperationBudgets.DiscoveryCandidates).ConfigureAwait(false);

        await UiDispatcherService.RunOnUiAsync(async () =>
        {
            if (ConfigService.IsRecoveryMode) return;
            if (result.Diagnostics.Any(item => item.Severity == DiscoveryDiagnosticSeverity.Error
                || item.Code is "discovery-time-budget" or "discovery-result-budget" or "recipe-truncated"
                    or "minerewind.discovery_budget" or "recipe-collision"))
            {
                NotificationService.ShowWarning(I18n.GetString("Discovery_Tracking_Warning"));
                return;
            }
            MarkExclusions(result);
            await RecipeTrackingService.ReconcileAsync(result, token);
            var run = new DiscoveryTrackingRun(recipes: false);
            DiscoveryTrackingIndex? index = null;
            foreach (var game in result.Candidates)
            foreach (var set in game.BackupSets)
            {
                token.ThrowIfCancellationRequested();
                if (RecipeTrackingService.Owns(set)) continue;
                try
                {
                    if (index is null || index.Invalidated)
                        index = new DiscoveryTrackingIndex(ConfigService.CurrentConfig.BackupConfigs);
                    await TrackSetAsync(game, set, index, run, token);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or ConfigEditRollbackException))
                {
                    LogService.LogWarning(ex.Message, nameof(DiscoveryTrackingService));
                    run.Review(set.StableKey, set.DiscoveryRevision, "failed");
                }
            }
            await run.ReportAsync(token);
        }).ConfigureAwait(false);
    }

    private static async Task TrackSetAsync(DiscoveredGameCandidate game, BackupSetCandidate set,
        DiscoveryTrackingIndex index, DiscoveryTrackingRun run, CancellationToken token)
    {
        var app = ConfigService.CurrentConfig;
        var resources = set.Resources.Where(r => r.FixedRootExists && DiscoveryPresentationService.CanSelect(r)).ToArray();
        var actionable = resources.Where(r => !r.WasExcluded && !r.IsAuxiliary).ToArray();
        if (actionable.Length == 0) return;

        // Only a stable, unique binding can authorize mutation. Path evidence is useful for review only.
        var exact = index.Exact(set).ToList();
        var related = exact.Concat(index.PluginCandidates(set)).Concat(resources.SelectMany(resource =>
            index.Sources(resource.FixedRoot).Select(row => row.Project))).Distinct().ToList();
        if (related.Any(RecipeTrackingService.Owns)) return;
        var project = exact.Count == 1 ? exact[0] : null;
        var fresh = related.Count == 0;
        var mode = fresh ? app.DiscoveryTracking.NewInstances
            : related.Count == 1 ? app.DiscoveryTracking.ForProject(related[0].Id)
            : related.All(config => app.DiscoveryTracking.ForProject(config.Id) == DiscoveryTrackingMode.Fixed)
                ? DiscoveryTrackingMode.Fixed : DiscoveryTrackingMode.Notify;
        if (mode == DiscoveryTrackingMode.Fixed) return;

        var draft = DiscoveryDraftService.CreateTrackingDraft(game, set, index.Owners(set));
        var existing = draft.ExistingConfig;
        if (existing != null && (RecipeTrackingService.Owns(existing)
            || app.DiscoveryTracking.ForProject(existing.Id) == DiscoveryTrackingMode.Fixed)) return;

        var pending = actionable.Where(r => !index.Sources(r.FixedRoot).Any()
            && (existing is null || !index.Reviewed(r.FixedRoot).Contains(existing))).ToList();
        if (pending.Count == 0) return;
        void Review()
        {
            foreach (var resource in pending) run.Review(set.StableKey, resource.ResourceId);
        }

        if (mode != DiscoveryTrackingMode.Automatic || !draft.IsCommittable || !ReferenceEquals(existing, project)
            || !fresh && (project == null || related.Count != 1)
            || pending.Any(resource => !resource.IsSelectedByDefault || !DiscoveryTrackingRun.Eligible(resource))
            || pending.Select(resource => resource.InstanceId).Distinct().Skip(1).Any())
        {
            Review();
            return;
        }

        var pendingRoots = pending.Select(r => index.Normalize(r.FixedRoot)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingFolders = draft.ProposedConfig.SourceFolders.Where(folder =>
            index.Normalize(folder.Path) is { } path && pendingRoots.Contains(path)).ToArray();
        bool Current() => !RecipeTrackingService.Owns(set) && pending.All(r => !IsExcluded(set, r))
            && (project == null ? app.DiscoveryTracking.NewInstances : app.DiscoveryTracking.ForProject(project.Id))
                == DiscoveryTrackingMode.Automatic;
        // Everything above is synchronous. ApplyAsync can yield, change ownership or trigger a rollback.
        // Never lend this index to another set once that happens.
        index.Invalidated = true;
        if (fresh)
        {
            // Activating a discovery definition or receiving a catalog update only grants discovery.
            // New projects from it require a reviewed recipe instance or an explicit manual selection.
            if (set.Identity.ProviderId == RecipeDiscoveryService.ProviderId) { Review(); return; }
            // No position or credential can be inferred from an unrelated existing project.
            if (pendingFolders.Length == draft.ProposedConfig.SourceFolders.Count
                && await run.ApplyAsync(draft.ProposedConfig, null, Current, token)) return;
        }
        else if (project?.DiscoveryOrigin is { } origin && pendingFolders.Length != 0
            && pendingFolders.All(folder => draft.DiscoveryChanges.Any(change =>
                change.Kind == DiscoverySourceChangeKind.Added && change.Current == null && change.IsSelected
                && DiscoveryPathPolicy.Equals(change.NormalizedRootPath, folder.Path)))
            && origin.ManifestRevision == set.DiscoveryRevision
            && pending.All(resource => resources.Any(anchor =>
                anchor.InstanceId == resource.InstanceId && anchor.AccountId == resource.AccountId && anchor.Role == resource.Role
                && index.Sources(anchor.FixedRoot).Any(row => row.Project == project
                    && DiscoveryPresentationService.MatchesReviewedScope(resource, row.Folder.SourceScope)))))
        {
            // Append exactly these reviewed additions. Do not advance the baseline for missing or modified roots.
            var next = ConfigSnapshotMapper.Copy(origin);
            foreach (var change in draft.DiscoveryChanges.Where(change => change.Kind == DiscoverySourceChangeKind.Added
                && change.Discovered != null && pendingFolders.Any(folder =>
                    DiscoveryPathPolicy.Equals(folder.Path, change.NormalizedRootPath))))
                next.ReviewedBaseline.Sources.Add(DiscoveryThreeWayReviewService.CloneSource(change.Discovered!));
            if (await run.ApplyAsync(project, pendingFolders, () => Current() && project.DiscoveryOrigin == origin,
                token, reviewed: next)) return;
        }
        Review();
    }
}
