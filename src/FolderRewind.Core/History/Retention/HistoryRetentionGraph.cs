using FolderRewind.History.Domain;

namespace FolderRewind.History.Retention;

internal static class HistoryRetentionGraph
{
    internal static IReadOnlyList<RepresentationId> DependencyFirst(
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph, IEnumerable<RepresentationId> roots)
    {
        var colors = new Dictionary<RepresentationId, byte>();
        var ordered = new List<RepresentationId>();
        var pending = new Stack<(RepresentationId Id, bool Exit)>();
        foreach (var root in roots)
        {
            pending.Push((root, false));
            while (pending.TryPop(out var frame))
            {
                if (frame.Exit) { colors[frame.Id] = 2; ordered.Add(frame.Id); continue; }
                if (colors.GetValueOrDefault(frame.Id) == 2) continue;
                if (colors.GetValueOrDefault(frame.Id) == 1) throw new InvalidOperationException("Cyclic archive dependency.");
                if (!graph.TryGetValue(frame.Id, out var node)) throw new InvalidOperationException("An archive dependency is missing.");
                colors[frame.Id] = 1;
                pending.Push((frame.Id, true));
                for (int i = node.DependencyRepresentationIds.Length - 1; i >= 0; i--)
                    pending.Push((node.DependencyRepresentationIds[i], false));
            }
        }
        return ordered;
    }

    internal static HashSet<RepresentationId> Descendants(
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph, IEnumerable<RepresentationId> roots)
    {
        _ = DependencyFirst(graph, graph.Keys);
        var children = new Dictionary<RepresentationId, List<RepresentationId>>();
        foreach (var node in graph.Values)
            foreach (var parent in node.DependencyRepresentationIds)
            {
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(node.RepresentationId);
            }
        var result = roots.ToHashSet();
        var queue = new Queue<RepresentationId>(result);
        while (queue.TryDequeue(out var id))
            foreach (var child in children.GetValueOrDefault(id) ?? [])
                if (result.Add(child)) queue.Enqueue(child);
        return result;
    }
}
