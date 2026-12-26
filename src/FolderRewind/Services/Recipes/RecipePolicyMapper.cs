using FolderRewind.Plugin.Abstractions;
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

internal static class RecipePolicyMapper
{
    public static RecipePolicy Capture(BackupConfig project)
    {
        var history = project.StorageMode == BackupStorageMode.VersionHistory;
        var whitelist = project.Filters.BackupFilterMode == BackupFilterMode.Whitelist;
        return new()
        {
            CompressionLevel = history ? project.Archive.CompressionLevel : null,
            KeepCount = history ? project.Archive.KeepCount : null,
            Smart = history ? project.Archive.Mode == BackupMode.Smart : null,
            SkipUnchanged = history ? project.Archive.SkipIfUnchanged : null,
            IntervalMinutes = project.Automation.IntervalMinutes,
            Whitelist = whitelist,
            Filters = (whitelist ? project.Filters.BackupWhitelist : project.Filters.Blacklist)
                .Select(r => new RecipeFilter { Pattern = r.Pattern, Target = r.Target.ToString(), Semantics = r.SemanticsVersion }).ToList()
        };
    }

    public static void Apply(BackupConfig project, RecipePolicy policy, IReadOnlySet<PolicyField>? selected = null)
    {
        bool Has(PolicyField key) => selected == null || selected.Contains(key);
        RecipeCodec.ValidatePolicy(policy, project.StorageMode == BackupStorageMode.FolderCopy);
        var archive = project.Archive;
        if (Has(PolicyField.Compression) && policy.CompressionLevel is { } level) archive.CompressionLevel = level;
        if (Has(PolicyField.Retention) && policy.KeepCount is { } keep) archive.KeepCount = keep;
        if (Has(PolicyField.Smart) && policy.Smart is { } smart) archive.Mode = smart ? BackupMode.Smart : BackupMode.Full;
        if (Has(PolicyField.SkipUnchanged) && policy.SkipUnchanged is { } skip) archive.SkipIfUnchanged = skip;
        if (Has(PolicyField.Interval) && policy.IntervalMinutes is { } interval)
            project.Automation.IntervalMinutes = interval;
        if (!Has(PolicyField.Filters)) return;
        var rules = policy.Filters.Select(x => new PathFilterRule(x.Pattern, Enum.Parse<PathFilterTarget>(x.Target), x.Semantics)).ToArray();
        PathRuleMatcher.ValidateRules(rules);
        project.Filters.UseRegex = false;
        project.Filters.BackupFilterMode = policy.Whitelist ? BackupFilterMode.Whitelist : BackupFilterMode.Blacklist;
        if (policy.Whitelist) project.Filters.BackupWhitelist = new(rules);
        else project.Filters.Blacklist = new(rules);
    }

    public static RecipePolicy ForStorage(RecipePolicy policy, string storage) =>
        storage == "copy" ? policy with { CompressionLevel = null, KeepCount = null, Smart = null, SkipUnchanged = null } : policy;

    public static RecipePackage Empty(bool definitionOnly = false)
    {
        var id = "local." + Guid.NewGuid().ToString("N");
        var name = I18n.GetString("Recipes_NewName");
        if (definitionOnly) return RecipeCodec.DefinitionPackage(new()
        {
            Id = id, Name = name, Version = "1.0.0", Rules = [new DiscoveryRule { Root = "manual", Role = "data" }]
        });
        return new RecipePackage
        {
            Format = RecipeCodec.Format, Recipe = new Recipe
            {
                Id = id, Name = name, Version = "1.0.0",
                Outputs = [new RecipeOutput
                {
                    Id = "main", Name = name,
                    Groups = [new RecipeGroup { Id = "data", Name = I18n.GetString("Recipes_Data") }]
                }]
            }
        };
    }

    public static async Task<RecipePackage> FromProjectAsync(BackupConfig project, bool infer, CancellationToken token)
    {
        if (project.Filters.UseRegex) throw new InvalidOperationException(I18n.GetString("Recipes_Regex"));
        var package = Empty();
        var recipe = package.Recipe!;
        recipe.Name = project.Name;
        var output = recipe.Outputs.Single();
        output.Name = project.Name;
        output.OwnerId = project.Kind.OwnerId;
        output.KindId = project.Kind.KindId;
        output.Storage = project.StorageMode == BackupStorageMode.FolderCopy ? "copy" : "history";
        output.Policy = Capture(project);
        if (!string.IsNullOrEmpty(project.RequiredPluginId)) recipe.RequiredPlugins.Add(project.RequiredPluginId);
        var def = new DiscoveryDefinition { Id = recipe.Id + ".locations", Name = recipe.Name, Version = "1.0.0", Rules = [] };
        output.Groups.Clear();
        foreach (var folder in project.SourceFolders)
        {
            var n = output.Groups.Count + 1;
            var role = "data" + n;
            var group = new RecipeGroup
            {
                Id = role, Name = I18n.Format("Recipes_GroupN", n),
                Include = folder.SourceScope.IsPartial ? [.. folder.SourceScope.IncludePatterns] : []
            };
            if (folder.SourceScope.IsPartial && group.Include.Count == 0)
                throw new InvalidDataException(I18n.GetString("Recipes_EmptyScope"));
            if (infer)
            {
                def.Rules.Add(await RecipeDiscoveryService.InferAsync(folder.Path, role, group.Include, token));
                group.ProviderId = "recipe";
                group.DefinitionId = def.Id;
                group.DefinitionVersion = def.Version;
                group.Role = role;
                group.Include = [];
            }
            output.Groups.Add(group);
        }
        if (def.Rules.Count > 0) package.Definitions.Add(def);
        if (output.Groups.Count == 0) output.Groups.Add(new() { Id = "data", Name = I18n.GetString("Recipes_Data") });
        if (output.Groups.Count > 1) output.Organization = "aggregate";
        return package;
    }
}
