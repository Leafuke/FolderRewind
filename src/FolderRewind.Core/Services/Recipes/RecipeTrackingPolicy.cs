using FolderRewind.Models;

namespace FolderRewind.Recipes;

/// <summary>Resolve authority from local bindings. A new partition is not necessarily a new game instance.</summary>
public static class RecipeTrackingPolicy
{
    public static RecipeState Detach(RecipeState state, string projectId)
    {
        if (string.IsNullOrEmpty(projectId)
            || !state.Instances.Any(item => item.Bindings.Any(binding => binding.ProjectId == projectId))) return state;
        var next = state.Copy();
        foreach (var instance in next.Instances)
        {
            for (var i = 0; i < instance.Bindings.Count; i++)
            {
                var binding = instance.Bindings[i];
                if (binding.ProjectId != projectId) continue;
                instance.Revision = Guid.NewGuid().ToString("N");
                instance.Bindings[i] = binding with { Status = RecipeBindingStatus.Detached, ProjectId = "" };
                foreach (var resource in binding.Resources)
                {
                    var key = RecipeComposition.MatchKey(binding.OutputId,
                        new(resource.GroupId, resource.InstanceId, resource.Path, resource.Include));
                    if (!instance.Exclusions.Contains(key)) instance.Exclusions.Add(key);
                }
            }
        }
        return next;
    }

    public static DiscoveryTrackingMode Mode(DiscoveryTrackingSettings tracking, RecipeInstance instance,
        string outputId, string instanceId, string partition)
    {
        var output = instance.Bindings.Where(b => b.OutputId == outputId).ToArray();
        var current = output.FirstOrDefault(b => b.Partition == partition);
        // Skipped, detached and unfinished batches are user decisions. Startup may never complete them by itself.
        if (current != null && current.Status != RecipeBindingStatus.Created) return DiscoveryTrackingMode.Fixed;
        var live = output.Where(b => b.Status == RecipeBindingStatus.Created && b.ProjectId.Length != 0).ToArray();
        if (live.Length == 0) return DiscoveryTrackingMode.Fixed;
        var siblings = live.Where(b => b.Resources.Any(r => r.InstanceId == instanceId)).ToArray();
        if (siblings.Length == 0)
        {
            if (output.Any(b => b.Resources.Any(r => r.InstanceId == instanceId))) return DiscoveryTrackingMode.Fixed;
            // A previously unknown instance in an aggregate is still a new instance.
            var mode = tracking.NewInstances;
            if (current != null) mode = MoreRestrictive(mode, tracking.ForProject(current.ProjectId));
            return Enum.IsDefined(mode) ? mode : DiscoveryTrackingMode.Fixed;
        }
        if (current != null) return tracking.ForProject(current.ProjectId);
        return siblings.Select(b => tracking.ForProject(b.ProjectId)).Aggregate(MoreRestrictive);
    }

    public static bool IsNew(RecipeInstance instance, string outputId, RecipeMatch match)
    {
        if (instance.Exclusions.Contains(RecipeComposition.MatchKey(outputId, match))) return false;
        return !instance.Bindings.Where(binding => binding.OutputId == outputId)
            .SelectMany(binding => binding.Resources)
            .Any(r => r.GroupId == match.GroupId && r.InstanceId == match.InstanceId
                && string.Equals(Path.TrimEndingDirectorySeparator(r.Path),
                    Path.TrimEndingDirectorySeparator(match.Path), StringComparison.OrdinalIgnoreCase));
    }

    private static DiscoveryTrackingMode MoreRestrictive(DiscoveryTrackingMode first, DiscoveryTrackingMode second) =>
        (DiscoveryTrackingMode)Math.Min((int)first, (int)second);
}
