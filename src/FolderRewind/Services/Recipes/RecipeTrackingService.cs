using FolderRewind.Models;
using FolderRewind.Recipes;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class RecipeTrackingService
{
    private static AppConfig App => ConfigService.CurrentConfig;

    public static RecipeState Detach(RecipeState state, string projectId) =>
        RecipeTrackingPolicy.Detach(state, projectId);

    public static bool Owns(BackupConfig project) =>
        App.Recipes.Instances.SelectMany(instance => instance.Bindings)
            .Any(binding => binding.ProjectId == project.Id && binding.Status == RecipeBindingStatus.Created);

    public static bool Manages(BackupSetCandidate set) => Manages(
        set.Identity.ProviderId, set.Identity.SetId, set.Identity.DefinitionId);

    public static bool Manages(string provider, string setId, string? definition = null) =>
        App.Recipes.Instances.SelectMany(instance => instance.Bindings)
            .Where(binding => binding.Status is RecipeBindingStatus.Created or RecipeBindingStatus.Pending or RecipeBindingStatus.Review)
            .SelectMany(binding => binding.Resources)
            .Any(resource => string.Equals(resource.ProviderId, provider, StringComparison.OrdinalIgnoreCase)
                && (definition == null || resource.DefinitionId == definition) && resource.SetId == setId);

    // A deleted binding also owns its historical decision. The generic tracker must not recreate it.
    public static bool Owns(BackupSetCandidate set) =>
        Manages(set) || !App.BackupConfigs.Any(project => set.Identity.HasSameStableIdentity(project.DiscoveryOrigin?.Identity))
        && App.Recipes.Instances.SelectMany(instance => instance.Bindings)
            .Any(binding => binding.Resources.Any(resource =>
                string.Equals(resource.ProviderId, set.Identity.ProviderId, StringComparison.OrdinalIgnoreCase)
                && resource.DefinitionId == set.Identity.DefinitionId
                && (binding.Status == RecipeBindingStatus.Created || resource.SetId == set.Identity.SetId)));

    public static async Task ReconcileAsync(GameDiscoveryResult result, CancellationToken token)
    {
        var run = new DiscoveryTrackingRun(recipes: true);
        foreach (var instance in App.Recipes.Instances.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (!instance.Bindings.Any(binding => binding.Status == RecipeBindingStatus.Created)) continue;
            try
            {
                // Use the exact reviewed package. Refreshing the official catalog never changes these rules.
                var package = await RecipeLibrary.LoadAsync(instance.PackageDigest, token);
                if (package.Recipe == null) throw new InvalidDataException();
                var resolution = await RecipeResolution.ResolveAsync(package, instance, token, result);
                if (RecipeLibrary.Find(instance.Id)?.Revision != instance.Revision) continue;
                var fresh = resolution.Choices.Where(choice => choice.Resource != null
                    && RecipeTrackingPolicy.IsNew(instance, choice.Output.Id, choice.Match)
                    && !DiscoveryTrackingService.IsExcluded(choice.Set!, choice.Resource)).ToArray();
                foreach (var choice in fresh)
                {
                    // Optional groups must already have been chosen for this output.
                    var admitted = choice.Group.Required || instance.Bindings.Any(binding =>
                        binding.OutputId == choice.Output.Id && binding.Status == RecipeBindingStatus.Created
                        && binding.Resources.Any(r => r.GroupId == choice.Group.Id));
                    choice.Selected = admitted;
                }

                var plans = RecipeProjectPlanner.Build(package.Recipe, instance, resolution, includeExisting: true);
                var prior = instance;
                foreach (var plan in plans)
                {
                    token.ThrowIfCancellationRequested();
                    var additions = fresh.Where(choice => choice.Selected && choice.Output.Id == plan.Output.Id
                        && plan.Part.Matches.Any(match => match.InstanceId == choice.Match.InstanceId
                            && match.Path == choice.Match.Path && match.GroupId == choice.Group.Id)).ToArray();
                    if (additions.Length == 0) continue;
                    var current = RecipeLibrary.Find(prior.Id);
                    if (current?.Revision != prior.Revision) break;
                    var modes = additions.Select(choice => Mode(current, plan, choice)).ToArray();
                    if (modes.All(mode => mode == DiscoveryTrackingMode.Fixed)) continue;

                    // Any ambiguous candidate keeps the whole partition pending for an explicit decision.
                    if (modes.All(mode => mode == DiscoveryTrackingMode.Automatic)
                        && additions.All(choice => !choice.Match.RequiresReview && DiscoveryTrackingRun.Eligible(choice.Resource))
                        && await ApplyAsync(current, plan, additions, run, token))
                    {
                        prior = RecipeLibrary.Find(prior.Id)!;
                        continue;
                    }
                    foreach (var choice in additions.Where(choice => Mode(current, plan, choice) != DiscoveryTrackingMode.Fixed))
                        run.Review(instance.Id, choice.Key);
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ConfigEditRollbackException))
            {
                LogService.LogWarning(ex.Message, nameof(RecipeTrackingService));
                run.Review(instance.Id, instance.PackageDigest, "failed");
            }
        }
        await run.ReportAsync(token);
    }

    private static DiscoveryTrackingMode Mode(RecipeInstance instance, PlannedProject plan, RecipeChoice choice) =>
        RecipeTrackingPolicy.Mode(App.DiscoveryTracking, instance, plan.Output.Id, choice.Match.InstanceId, plan.Part.Key);

    private static async Task<bool> ApplyAsync(RecipeInstance instance, PlannedProject plan, RecipeChoice[] fresh,
        DiscoveryTrackingRun run, CancellationToken token)
    {
        if (plan.Project is not { } proposed || !plan.Part.Ready || plan.Problem.Length > 0) return false;
        var defaults = instance.Defaults.SingleOrDefault(setting => setting.OutputId == plan.Output.Id);
        if (defaults == null) return false;
        bool Current() => RecipeLibrary.Find(instance.Id)?.Revision == instance.Revision
            && fresh.All(choice => Mode(instance, plan, choice) == DiscoveryTrackingMode.Automatic
                && !DiscoveryTrackingService.IsExcluded(choice.Set!, choice.Resource!));

        var bindings = instance.Bindings.ToList();
        var next = instance with { Bindings = bindings };
        var index = bindings.FindIndex(binding =>
            binding.OutputId == plan.Output.Id && binding.Partition == plan.Part.Key);
        if (index < 0)
        {
            if (defaults.RequiresPassword || string.IsNullOrWhiteSpace(defaults.DestinationParent)
                || !Path.IsPathFullyQualified(defaults.DestinationParent)
                || plan.Binding.Resources.Count != fresh.Length
                || fresh.Any(choice => choice.Resource!.IsAuxiliary && !instance.Bindings.Any(binding =>
                    binding.OutputId == plan.Output.Id && binding.Status == RecipeBindingStatus.Created
                    && binding.Resources.Any(r => r.GroupId == choice.Group.Id)))) return false;
            // The planner already applies the locally confirmed policy and disarms schedules and cloud grants.
            var leaf = Path.GetFileName(proposed.DestinationPath);
            if (string.IsNullOrWhiteSpace(leaf) || leaf is "." or "..") return false;
            proposed.DestinationPath = Path.Combine(defaults.DestinationParent, leaf);
            bindings.Add(plan.Binding with { ProjectId = proposed.Id, Status = RecipeBindingStatus.Created });
            return await run.ApplyAsync(proposed, null, Current, token, recipe: new RecipeCommit(instance, next, [proposed]));
        }

        var binding = bindings[index];
        var project = App.BackupConfigs.SingleOrDefault(config => config.Id == binding.ProjectId);
        if (binding.Status != RecipeBindingStatus.Created || project == null || project.StorageMode != proposed.StorageMode
            || project.Kind.OwnerId != proposed.Kind.OwnerId || project.Kind.KindId != proposed.Kind.KindId
            || binding.Resources.Any(resource => !project.SourceFolders.Any(folder =>
                folder.Id == resource.SourceId && DiscoveryPathPolicy.Equals(folder.Path, resource.Path)))) return false;
        // A collection-specific project state cannot be applied to a second unrelated instance.
        if (fresh.Any(choice => choice.Set?.PluginDraftContext != null && !choice.Resource!.IsAuxiliary
            && project.ProviderStates.Count != 0 && !binding.Resources.Any(r => r.InstanceId == choice.Match.InstanceId)))
            return false;
        var paths = fresh.Select(choice => choice.Match.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (project.SourceFolders.Any(folder => paths.Contains(folder.Path))) return false;
        var added = proposed.SourceFolders.Where(folder => paths.Contains(folder.Path)).ToArray();
        var records = plan.Binding.Resources.Where(r => paths.Contains(r.Path)).ToArray();
        if (added.Length != paths.Count || records.Length != fresh.Length) return false;
        bindings[index] = binding with { Resources = [.. binding.Resources, .. records] };
        return await run.ApplyAsync(project, added, Current, token, recipe: new RecipeCommit(instance, next, []));
    }
}
