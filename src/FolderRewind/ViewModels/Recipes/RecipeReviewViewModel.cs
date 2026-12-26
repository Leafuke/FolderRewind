using FolderRewind.Models;
using FolderRewind.Recipes;
using FolderRewind.Services;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

internal sealed class RecipeReviewViewModel
{
    public RecipePackage Package { get; }
    public RecipeInstance? Prior { get; }
    public RecipeInstance Instance { get; private set; }
    public RecipeResolution Resolution { get; private set; } = new([], []);
    public List<PlannedProject> Plans { get; private set; } = [];
    public Dictionary<PlannedProject, RecipePreview> Previews { get; } = [];
    public Dictionary<PlannedProject, string> Errors { get; } = [];

    public RecipeReviewViewModel(RecipePackage package, string digest, RecipeInstance? prior)
    {
        Package = package;
        Prior = prior;
        var fresh = RecipeProjectPlanner.Start(package.Recipe!, digest);
        Instance = prior == null ? fresh : prior with
        {
            PackageDigest = digest,
            Defaults = fresh.Defaults.Select(d => prior.Defaults.Find(x => x.OutputId == d.OutputId) ?? d).ToList(),
            Bindings = [.. prior.Bindings],
            Exclusions = [.. prior.Exclusions],
            ManualRoots = new(prior.ManualRoots)
        };
    }

    public async Task SetRootAsync(string key, string? root, CancellationToken token)
    {
        var old = Instance.ManualRoots.GetValueOrDefault(key);
        if (root == null) Instance.ManualRoots.Remove(key);
        else Instance.ManualRoots[key] = root;
        try { await ResolveAsync(token); }
        catch
        {
            if (old == null) Instance.ManualRoots.Remove(key);
            else Instance.ManualRoots[key] = old;
            throw;
        }
    }

    public async Task ResolveAsync(CancellationToken token)
    {
        var selection = Resolution.Choices.ToLookup(c => c.Key, c => c.Selected);
        var result = await RecipeResolution.ResolveAsync(Package, Instance, token);
        token.ThrowIfCancellationRequested();
        foreach (var choice in result.Choices)
            if (selection.Contains(choice.Key)) choice.Selected = selection[choice.Key].First();
        Resolution = result;
    }

    public async Task PreviewAsync(CancellationToken token)
    {
        Plans = RecipeProjectPlanner.Build(Package.Recipe!, Instance, Resolution, includeExisting: true);
        Errors.Clear();
        Previews.Clear();
        foreach (var plan in Plans)
        {
            if (plan.Project is not { } project) continue;
            if (plan.Binding.PendingDestination.Length != 0)
                project.DestinationPath = plan.Binding.PendingDestination;
            foreach (var folder in project.SourceFolders)
                if (plan.Binding.CopySlots.TryGetValue(folder.Path, out var slot)) folder.CopyFolderName = slot;
            try
            {
                var peers = ConfigService.CurrentConfig.BackupConfigs.Where(c => c.Id != plan.Binding.ProjectId)
                    .Concat(Plans.Where(p => p != plan && p.Project != null && p.Binding.Status != RecipeBindingStatus.Created)
                        .Select(p => p.Project!));
                var preview = await RecipePreview.InspectAsync(project, peers, token);
                Previews.Add(plan, preview);
                if (preview.Overlap) plan.Selected = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Errors.Add(plan, ex.Message);
                plan.Selected = false;
            }
        }
    }

    public void Configure(string outputId, Func<OutputDefaults, OutputDefaults> change)
    {
        var index = Instance.Defaults.FindIndex(d => d.OutputId == outputId);
        Instance.Defaults[index] = change(Instance.Defaults[index]);
    }

    public (RecipeCommit Commit, List<BackupConfig> Projects) PrepareSubmission()
    {
        var projects = new List<BackupConfig>();
        var bindings = Instance.Bindings.Where(b => b.Status is RecipeBindingStatus.Created or RecipeBindingStatus.Detached
            || !Plans.Any(p => p.Output.Id == b.OutputId && (p.Part.Key == b.Partition || b.Partition.Length == 0))).ToList();
        var exclusions = new HashSet<string>(Instance.Exclusions);
        foreach (var choice in Resolution.Choices)
        {
            if (choice.Selected) exclusions.Remove(choice.Key);
            else exclusions.Add(choice.Key);
        }
        foreach (var plan in Plans.Where(p => p.Binding.Status != RecipeBindingStatus.Created))
        {
            if (plan.Skip || !plan.Selected || plan.Project == null || Errors.ContainsKey(plan))
            {
                var status = plan.Skip ? RecipeBindingStatus.Skipped :
                    plan.Part.NeedsReview ? RecipeBindingStatus.Review : RecipeBindingStatus.Pending;
                bindings.Add(plan.Binding with { Status = status, ProjectId = "" });
                continue;
            }
            projects.Add(plan.Project);
            bindings.Add(plan.Binding with { ProjectId = plan.Project.Id, Status = RecipeBindingStatus.Created });
        }
        var next = Instance with { Bindings = bindings, Exclusions = [.. exclusions] };
        return (new RecipeCommit(Prior, next, projects, Plans.Where(p => projects.Contains(p.Project!) && Previews.ContainsKey(p))
            .SelectMany(p => Previews[p].Directories.Values).ToList()), projects);
    }

    public static RecipePackage SubstituteDefinition(RecipePackage package, DiscoveryDefinition next)
    {
        var candidate = RecipeCodec.Read(RecipeCodec.Write(package));
        var index = candidate.Definitions.FindIndex(d => d.Id == next.Id);
        if (index < 0) throw new InvalidDataException(next.Id);
        candidate.Definitions[index] = next;
        foreach (var group in candidate.Recipe!.Outputs.SelectMany(o => o.Groups)
                     .Where(g => g.ProviderId == "recipe" && g.DefinitionId == next.Id))
            group.DefinitionVersion = next.Version;
        RecipeCodec.Validate(candidate);
        return candidate;
    }
}
