using FolderRewind.History.LocalState;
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

/// <summary>Part of the same configuration edit as the affected projects. No separate save.</summary>
internal sealed class RecipeCommit(RecipeInstance? prior, RecipeInstance proposed, IReadOnlyList<BackupConfig> projects,
    IReadOnlyList<WorkspaceSourceDirectory>? roots = null)
{
    private RecipeState? _before;
    private RecipeState? _after;
    public RecipeInstance? Committed { get; private set; }

    internal Task ValidateAsync(CancellationToken token) => Task.Run(() =>
    {
        foreach (var root in roots ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (!root.Matches(WorkspaceSourceDirectory.TryRead(root.LogicalPath)))
                throw new IOException(I18n.GetString("SettingsProject_Stale"));
        }
    }, token);

    internal void Apply()
    {
        var app = ConfigService.CurrentConfig;
        _before = app.Recipes;
        var next = _before.Copy();
        RecipeLibrary.Replace(next, prior, Complete(false));
        app.Recipes = _after = next;
        Committed = next.Instances.Single(x => x.Id == proposed.Id);
    }

    internal void Rollback()
    {
        var app = ConfigService.CurrentConfig;
        if (_before != null && _after != null && app.Recipes == _after) app.Recipes = _before;
    }

    public Task SaveForLaterAsync() => RecipeLibrary.SaveAsync(prior, Complete(true), CancellationToken.None);

    private RecipeInstance Complete(bool defer)
    {
        var bindings = new List<RecipeBinding>();
        var defaults = proposed.Defaults.ToList();
        foreach (var binding in proposed.Bindings)
        {
            var project = projects.FirstOrDefault(p => p.Id == binding.ProjectId);
            if (project == null) { bindings.Add(binding); continue; }
            if (binding.Resources.Any(r => !project.SourceFolders.Any(f => f.Id == r.SourceId && DiscoveryPathPolicy.Equals(f.Path, r.Path))))
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
            var index = defaults.FindIndex(d => d.OutputId == binding.OutputId);
            if (index >= 0 && !defer)
                defaults[index] = defaults[index] with
                {
                    DestinationParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(project.DestinationPath)) ?? "",
                    RequiresPassword = project.IsEncrypted
                };
            bindings.Add(binding with
            {
                Status = defer ? RecipeBindingStatus.Pending : RecipeBindingStatus.Created,
                ProjectId = defer ? "" : project.Id, Name = project.Name,
                PendingDestination = defer ? project.DestinationPath : "",
                CopySlots = defer ? project.SourceFolders.Where(f => f.CopyFolderName != null)
                    .ToDictionary(f => f.Path, f => f.CopyFolderName!, StringComparer.OrdinalIgnoreCase) : [],
                Applied = RecipePolicyMapper.Capture(project)
            });
        }
        return proposed with { Bindings = bindings, Defaults = defaults };
    }
}
