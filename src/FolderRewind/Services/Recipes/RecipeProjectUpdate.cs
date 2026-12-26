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

/// <summary>One captured settings revision. The user reviews changes before any durable write.</summary>
internal sealed class RecipeProjectUpdate
{
    private readonly ConfigSettingsDraftService _settings;
    private readonly RecipeBinding _prior;
    private readonly PlannedProject? _plan;
    private readonly RecipePolicy _policy;
    private readonly BackupConfig _original;
    public string Name => _original.Name;
    public IReadOnlyList<PolicyChange> Changes { get; }
    public HashSet<PolicyField> Selected { get; }
    public bool ScopeAvailable { get; }
    public bool ScopeSelected { get; set; }
    public string CurrentScope => FormatScope(_original);
    public string ProposedScope => _plan?.Project is {} project ? FormatScope(project) : "";
    public bool HasChanges => Selected.Count > 0 || ScopeSelected;

    public RecipeProjectUpdate(BackupConfig project, RecipeBinding binding, RecipeOutput output, PlannedProject? plan)
    {
        _prior = binding;
        _original = ConfigSnapshotMapper.Copy(project);
        _settings = new(project);
        _plan = plan;
        var current = RecipePolicyMapper.Capture(project);
        _policy = RecipePolicyMapper.ForStorage(output.Policy,
            project.StorageMode == BackupStorageMode.FolderCopy ? "copy" : "history");
        Changes = RecipeSync.Changes(binding.Applied ?? current, current, _policy)
            .Where(change => !project.Filters.UseRegex || change.Field != PolicyField.Filters).ToList();
        Selected = Changes.Where(c => binding.Applied != null && !c.Customized && !c.RequiresConsent)
            .Select(c => c.Field).ToHashSet();
        ScopeAvailable = plan?.Project is { } proposed && proposed.Kind.OwnerId == project.Kind.OwnerId
            && proposed.Kind.KindId == project.Kind.KindId && proposed.StorageMode == project.StorageMode
            && (FormatScope(project, binding) != FormatScope(proposed)
                || binding.Resources.Any(r => project.SourceFolders.All(s => s.Id != r.SourceId)));
    }

    private static string FormatScope(BackupConfig project, RecipeBinding? bound = null) =>
        string.Join(Environment.NewLine, project.SourceFolders
            .Where(f => bound == null || bound.Resources.Any(r => r.SourceId == f.Id))
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Path + " · " + (f.SourceScope.IsPartial ? string.Join(", ", f.SourceScope.IncludePatterns)
                : I18n.GetString("Recipes_All"))));

    private List<BoundResource> UpdateScope(BackupConfig draft)
    {
        if (!ScopeAvailable || _plan?.Project == null) throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        var proposed = _plan.Project;
        var mapped = new Dictionary<string, string>();
        var originals = draft.SourceFolders.Where(f => _prior.Resources.Any(r => r.SourceId == f.Id)).ToList();
        foreach (var source in proposed.SourceFolders)
        {
            var existing = originals.FirstOrDefault(f => DiscoveryPathPolicy.Equals(f.Path, source.Path));
            if (existing == null)
            {
                if (draft.SourceFolders.Any(f => DiscoveryPathPolicy.Equals(f.Path, source.Path)))
                    throw new InvalidOperationException(I18n.GetString("Recipes_ScopeConflict"));
                var added = ConfigSnapshotMapper.Copy(source);
                draft.SourceFolders.Add(added);
                mapped.Add(source.Id, added.Id);
            }
            else
            {
                existing.SourceScope = ConfigSnapshotMapper.Copy(source).SourceScope;
                mapped.Add(source.Id, existing.Id);
                originals.Remove(existing);
            }
        }
        foreach (var removed in originals)
        {
            if (draft.Automation.Scope == AutomationScope.SingleFolder
                && DiscoveryPathPolicy.Equals(removed.Path, draft.Automation.TargetFolderPath))
                throw new InvalidOperationException(I18n.GetString("Recipes_ChangeTarget"));
            draft.SourceFolders.Remove(removed);
        }
        return _plan.Binding.Resources.Select(resource => resource with { SourceId = mapped[resource.SourceId] }).ToList();
    }

    public async Task<RecipeInstance?> ApplyAsync(RecipeInstance instance,
        Func<string, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        if (!HasChanges) return null;
        var draft = _settings.Draft;
        var resources = ScopeSelected ? UpdateScope(draft) : _prior.Resources;
        RecipePolicyMapper.Apply(draft, _policy, Selected);
        var applied = RecipeSync.Merge(_prior.Applied ?? RecipePolicyMapper.Capture(_original), _policy, Selected);
        var next = instance with
        {
            Bindings = instance.Bindings.Select(b => b.ProjectId == draft.Id
                ? b with { Applied = applied, Resources = resources } : b).ToList()
        };
        RecipePreview? preview = null;
        if (ScopeSelected || Selected.Contains(PolicyField.Filters))
        {
            var peers = ConfigService.CurrentConfig.BackupConfigs;
            string old;
            try { old = (await RecipePreview.InspectAsync(_original, peers, token)).Summary; }
            catch (Exception error) when (error is IOException or InvalidOperationException) { old = CurrentScope + "\n" + error.Message; }
            preview = await RecipePreview.InspectAsync(draft, peers, token);
            if (!await confirm(I18n.Format("Recipes_ReviewScope", Name, old, preview.Summary), token)) return null;
        }
        if (Changes.Any(c => c.Field == PolicyField.Retention && c.RequiresConsent && Selected.Contains(c.Field))
            && !await confirm(I18n.Format("Recipes_Reduce", Name, draft.Archive.KeepCount), token)) return null;
        var commit = new RecipeCommit(instance, next, [], preview?.Directories.Values.ToList());
        await commit.ValidateAsync(token);
        _settings.RecipeChange = commit;
        var saved = await _settings.CommitAsync(token);
        if (!saved.Success) throw new InvalidOperationException(saved.ErrorMessage);
        return commit.Committed ?? throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
    }
}
