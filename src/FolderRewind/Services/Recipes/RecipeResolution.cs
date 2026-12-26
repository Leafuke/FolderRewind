using FolderRewind.Services.Plugins;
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

internal sealed record RecipeChoice(RecipeOutput Output, RecipeGroup Group, RecipeMatch Match,
    BackupSetCandidate? Set, BackupResourceCandidate? Resource)
{
    public string Key => RecipeComposition.MatchKey(Output.Id, Match);
    public bool Selected { get; set; } = Match.Selected;
    public string? Error { get; init; }
}

internal sealed record RecipeResolution(List<RecipeChoice> Choices, List<string> Diagnostics)
{
    internal static async Task<RecipeResolution> ResolveAsync(RecipePackage package, RecipeInstance instance,
        CancellationToken token, GameDiscoveryResult? snapshot = null)
    {
        var recipe = package.Recipe!;
        var targets = recipe.Outputs.SelectMany(o => o.Groups).Where(g => g.ProviderId is not ("manual" or "recipe"))
            .Select(g => (g.ProviderId, g.DefinitionId)).Distinct()
            .Select(key => new DiscoveryDefinitionReference { ProviderId = key.ProviderId, DefinitionId = key.DefinitionId }).ToArray();
        var warnings = new List<string>();
        var byProvider = new Dictionary<string, GameDiscoveryResult>(StringComparer.OrdinalIgnoreCase);
        if (targets.Length > 0)
        {
            var cache = new LudusaviManifestCacheService(Path.Combine(ConfigService.ConfigDirectory, "cache", "ludusavi"));
            var composition = GameDiscoveryProviderFactory.Create(cache);
            var localRequest = RecipeDiscoveryService.LocalRequest();
            var discovery = new GameDiscoveryService(composition.Providers, composition.Diagnostics);
            var requests = targets.GroupBy(t => instance.ManualRoots.GetValueOrDefault(ProviderRootKey(t.ProviderId)) ?? "");
            foreach (var targetsAtRoot in requests)
            {
                var result = snapshot;
                if (result == null || targetsAtRoot.Key.Length > 0)
                    result = await discovery.DiscoverAsync(new DiscoveryRequest
                    {
                        Mode = DiscoveryRequestMode.PresetTargeted, Definitions = targetsAtRoot.ToArray(),
                        StoreRoots = localRequest.StoreRoots, DisabledAutoRoots = localRequest.DisabledAutoRoots,
                        UserRoots = targetsAtRoot.Key.Length == 0 ? [] : [targetsAtRoot.Key]
                    }, null, token, OnboardingOperationBudgets.Discovery, OnboardingOperationBudgets.DiscoveryCandidates);
                warnings.AddRange(result.Diagnostics.Select(d => d.Message));
                foreach (var target in targetsAtRoot) byProvider[target.ProviderId] = result;
            }
        }
        var groups = recipe.Outputs.SelectMany(o => o.Groups.Select(g => (Output: o, Group: g))).ToArray();
        var choices = new List<RecipeChoice>();
        var local = new Dictionary<(string, string?), GameDiscoveryResult>();
        foreach (var (output, group) in groups)
        {
            token.ThrowIfCancellationRequested();
            var root = instance.ManualRoots.GetValueOrDefault(RootKey(output, group));
            if (group.ProviderId == "manual")
            {
                if (root != null && await Task.Run(() => Directory.Exists(root), token))
                    choices.Add(new(output, group, new(group.Id, "manual", root, group.Include), null, null));
                continue;
            }
            var result = byProvider.GetValueOrDefault(group.ProviderId);
            if (group.ProviderId == "recipe")
            {
                var def = package.Definitions.Single(d => d.Id == group.DefinitionId);
                if (!local.TryGetValue((def.Id, root), out result))
                {
                    result = await RecipeDiscoveryService.ResolveAsync(def, root, token);
                    warnings.AddRange(result.Diagnostics.Select(d => d.Message));
                    local[(def.Id, root)] = result;
                }
            }
            if (result == null) continue;
            foreach (var set in result.Candidates.SelectMany(c => c.BackupSets))
            {
                if (!DiscoveryDefinitionMatchPolicy.Matches(group.ProviderId, group.DefinitionId,
                    set.Identity.ProviderId, set.Identity.DefinitionId)) continue;
                foreach (var resource in set.Resources.Where(r => DiscoveryPresentationService.CanSelect(r)
                    && r.FixedRootExists && (group.Role.Length == 0 || group.Role == r.Role)))
                {
                    var instanceId = resource.InstanceId.Length == 0 ? set.Identity.SetId : resource.InstanceId;
                    var key = string.Join("/", new[] { set.Identity.ProviderId.ToLowerInvariant(),
                        set.Identity.DefinitionId, instanceId, resource.AccountId }.Select(Uri.EscapeDataString));
                    bool confirm = instanceId.Length == 0 || resource.RequiresExplicitConfirmation
                        || resource.RequiresAccountConfirmation || DiscoveryTrackingService.IsExcluded(set, resource);
                    IReadOnlyList<string> patterns = resource.IncludePatterns;
                    try
                    {
                        if (group.Include.Count != 0)
                            patterns = patterns.Count == 0 ? group.Include :
                                SourceScopeIntersection.Intersect(patterns, group.Include, token);
                    }
                    catch (InvalidDataException error)
                    {
                        warnings.Add(error.Message);
                        continue;
                    }
                    var match = new RecipeMatch(group.Id, key, resource.FixedRoot, patterns,
                        group.Required && !confirm && resource.IsSelectedByDefault, confirm);
                    choices.Add(new(output, group, match, set, resource));
                }
            }
        }
        foreach (var choice in choices)
        {
            if (instance.Exclusions.Contains(choice.Key)) choice.Selected = false;
            if ((choice.Set == null || !DiscoveryTrackingService.IsExcluded(choice.Set, choice.Resource!))
                && instance.Bindings.Where(b => b.OutputId == choice.Output.Id && b.Status != RecipeBindingStatus.Detached)
                    .SelectMany(b => b.Resources).Any(r => r.GroupId == choice.Group.Id && r.InstanceId == choice.Match.InstanceId
                        && DiscoveryPathPolicy.Equals(r.Path, choice.Match.Path)
                        && (!choice.Match.RequiresReview || r.Include.SequenceEqual(choice.Match.Include, StringComparer.OrdinalIgnoreCase))))
                choice.Selected = !instance.Exclusions.Contains(choice.Key);
        }
        return new(choices, warnings.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList());
    }

    private static string ProviderRootKey(string id) => "@provider/" + id;
    internal static string RootKey(RecipeOutput output, RecipeGroup group) =>
        group.ProviderId is "manual" or "recipe" ? output.Id + "/" + group.Id : ProviderRootKey(group.ProviderId);
}

internal sealed record PlannedProject(RecipeOutput Output, RecipePartition Part, BackupConfig? Project,
    RecipeBinding Binding, string Problem)
{
    public bool Selected { get; set; } = Project != null && Binding.Status == RecipeBindingStatus.Pending;
    public bool Skip { get; set; } = Binding.Status == RecipeBindingStatus.Skipped;
}

internal static class RecipeProjectPlanner
{
    public static RecipeInstance Start(Recipe recipe, string digest) => new()
    {
        Name = recipe.Name, PackageDigest = digest,
        Defaults = recipe.Outputs.Select(o => new OutputDefaults(o.Id, o.Organization, o.Storage, o.Policy)).ToList()
    };

    internal static RecipeOutput Configured(RecipeOutput output, RecipeInstance instance)
    {
        var settings = instance.Defaults.FirstOrDefault(d => d.OutputId == output.Id);
        return settings == null ? output : output with
        {
            Storage = settings.Storage, Organization = settings.Organization,
            Policy = RecipePolicyMapper.ForStorage(settings.Policy, settings.Storage)
        };
    }

    public static List<PlannedProject> Build(Recipe recipe, RecipeInstance instance, RecipeResolution resolution,
        bool includeExisting = false)
    {
        var plans = new List<PlannedProject>();
        var usedNames = ConfigService.CurrentConfig.BackupConfigs.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static bool DependsOn(RecipeOutput output, string id) =>
            output.OwnerId == id || output.Groups.Any(g => g.ProviderId == id);
        var inactive = recipe.RequiredPlugins.Where(id => !PluginService.GetPluginEnabled(id)).ToArray();
        // An unscoped dependency applies to the whole recipe. A provider or project
        // owner affects only its own output, so an offline plug-in cannot block unrelated work.
        var global = inactive.Where(id => !recipe.Outputs.Any(o => DependsOn(o, id))).ToHashSet();
        var options = PluginService.GetAllSupportedConfigKinds();
        foreach (var original in recipe.Outputs)
        {
            var output = Configured(original, instance);
            var candidates = resolution.Choices.Where(c => c.Output.Id == output.Id && c.Selected).ToList();
            var partitions = RecipeComposition.Partition(output, candidates.Select(c => c.Match with { Selected = true, RequiresReview = false }));
            var kind = options.FirstOrDefault(k => k.Kind.OwnerId == output.OwnerId && k.Kind.KindId == output.KindId);
            var unavailable = inactive.Where(id => global.Contains(id) || DependsOn(output, id));
            if (kind?.RequiredPluginId is { Length: > 0 } pluginId && !PluginService.GetPluginEnabled(pluginId))
                unavailable = unavailable.Append(pluginId);
            var missing = unavailable.Distinct().ToArray();
            foreach (var part in partitions)
            {
                var previous = instance.Bindings.FirstOrDefault(b => b.OutputId == output.Id && b.Partition == part.Key);
                if (previous == null && instance.Bindings.Any(b => b.OutputId == output.Id
                    && b.Partition.Length == 0 && b.Status == RecipeBindingStatus.Skipped))
                    previous = new RecipeBinding(output.Id, part.Key, RecipeBindingStatus.Skipped);
                if (previous?.Status == RecipeBindingStatus.Detached
                    || previous?.Status == RecipeBindingStatus.Created && !includeExisting) continue;
                var name = previous?.Name is { Length: > 0 } n ? n : output.Name;
                var selected = candidates.Where(c => part.Matches.Any(m => m.Path == c.Match.Path &&
                    m.InstanceId == c.Match.InstanceId && c.Group.Id == m.GroupId)).ToList();
                var pending = previous ?? new RecipeBinding(output.Id, part.Key, RecipeBindingStatus.Pending, Name: name);
                if (missing.Length > 0 || kind == null || !part.Ready)
                {
                    var problem = missing.Length > 0 ? I18n.Format("Recipes_MissingPlugins", string.Join(", ", missing))
                        : kind == null ? I18n.Format("Recipes_ConfigKindUnavailable", output.OwnerId + "/" + output.KindId)
                        : part.NeedsReview ? I18n.GetString("Recipes_ScopeConflict") : I18n.GetString("Recipes_Missing");
                    plans.Add(new(output, part, null, pending, problem));
                    continue;
                }
                if (partitions.Count > 1 && previous == null)
                    name += " · " + (output.Organization == "resource" ? Path.GetFileName(selected[0].Match.Path)
                        : selected[0].Set?.DisplayName ?? selected[0].Group.Name);
                if (previous?.Status != RecipeBindingStatus.Created)
                {
                    var stem = name;
                    for (var suffix = 2; !usedNames.Add(name); suffix++) name = $"{stem} ({suffix})";
                }
                var project = new BackupConfig
                {
                    Name = name, DestinationPath = ConfigService.BuildDefaultDestinationPath(name),
                    Kind = kind.CreateReference(), RequiredPluginId = kind.RequiredPluginId ?? string.Empty,
                    StorageMode = output.Storage == "copy" ? BackupStorageMode.FolderCopy : BackupStorageMode.VersionHistory,
                    IsEncrypted = output.Storage == "history" && instance.Defaults.Any(d => d.OutputId == output.Id && d.RequiresPassword)
                };
                if (project.IsEncrypted && !PluginService.GetAllSupportedConfigKinds(true).Any(option =>
                    option.IsEncrypted && option.Kind.OwnerId == output.OwnerId && option.Kind.KindId == output.KindId))
                {
                    plans.Add(new(output, part, null, pending, I18n.GetString("Recipes_EncryptionUnavailable")));
                    continue;
                }
                RecipePolicyMapper.Apply(project, output.Policy);
                project.Automation.AutoBackupEnabled = false;
                project.Cloud.Enabled = false;
                var primary = selected.Where(c => c.Resource?.IsAuxiliary == false && c.Set?.PluginDraftContext != null)
                    .Select(c => c.Set!).Distinct().ToList();
                if (primary.Count == 1 && primary[0].PluginDraftContext is { } plugin &&
                    plugin.Kind.OwnerId == output.OwnerId && plugin.Kind.KindId == output.KindId)
                {
                    project.HostOrigin.DiscoveryProviderId = plugin.ProviderId;
                    project.HostOrigin.DiscoveryCandidateId = plugin.CandidateId;
                    project.ProviderStates = plugin.ConfigProviderStates.ToDictionary(x => x.Key, x => ConfigSnapshotMapper.Copy(x.Value));
                }
                var mapped = new List<BoundResource>();
                foreach (var byRoot in selected.GroupBy(c => c.Match.Path, StringComparer.OrdinalIgnoreCase))
                {
                    var rules = byRoot.SelectMany(c => c.Match.Include).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var folder = new ManagedFolder
                    {
                        Path = byRoot.Key,
                        DisplayName = FolderNameConflictService.ResolveDisplayName(null, byRoot.Key),
                        SourceScope = new() { Mode = rules.Length == 0 ? BackupSourceScopeMode.All : BackupSourceScopeMode.Include,
                            IncludePatterns = new(rules) }
                    };
                    var stem = folder.DisplayName;
                    for (var i = 2; project.SourceFolders.Any(f => string.Equals(f.DisplayName, folder.DisplayName, StringComparison.OrdinalIgnoreCase)); i++)
                        folder.DisplayName = $"{stem} ({i})";
                    foreach (var choice in byRoot)
                    {
                        if (choice.Set?.PluginDraftContext is { } context && context.Kind.OwnerId == output.OwnerId
                            && context.Kind.KindId == output.KindId && choice.Resource != null
                            && context.FolderProviderStatesByResourceId.TryGetValue(choice.Resource.ResourceId, out var states))
                            foreach (var pair in states) folder.ProviderStates[pair.Key] = ConfigSnapshotMapper.Copy(pair.Value);
                        mapped.Add(new(choice.Group.Id, choice.Match.InstanceId, folder.Path, [.. choice.Match.Include], folder.Id)
                        {
                            ProviderId = choice.Group.ProviderId, DefinitionId = choice.Group.DefinitionId,
                            SetId = choice.Set?.Identity.SetId ?? ""
                        });
                    }
                    project.SourceFolders.Add(folder);
                }
                var binding = pending with { Name = name, Resources = mapped, Applied = RecipePolicyMapper.Capture(project) };
                plans.Add(new(output, part, project, binding, ""));
            }
        }
        return plans;
    }
}
