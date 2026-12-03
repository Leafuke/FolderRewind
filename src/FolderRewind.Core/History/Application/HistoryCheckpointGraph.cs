using FolderRewind.History.Domain;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.History.Application;

public enum HistoryMergeMode { NoOp, FastForwardLike, ThreeWay, NoCommonBase, MultipleMergeBases }
public sealed record HistoryMergeBase(HistoryMergeMode Mode, CheckpointId? BaseCheckpointId);

public sealed class HistoryCheckpointGraph
{
    private readonly Dictionary<CheckpointId, SourceCheckpoint> _nodes;
    public HistoryCheckpointGraph(IEnumerable<SourceCheckpoint> checkpoints, HistoryConfigId configId)
    {
        _nodes = checkpoints.ToDictionary(c => c.CheckpointId);
        var children = _nodes.Keys.ToDictionary(id => id, _ => new List<CheckpointId>());
        var remaining = new Dictionary<CheckpointId, int>();
        foreach (var node in _nodes.Values)
        {
            HistoryDomainValidator.ValidateNative(node);
            if (node.ConfigId != configId) throw new InvalidOperationException("Checkpoint graph crosses Config identity.");
            remaining[node.CheckpointId] = node.ParentCheckpointIds.Length;
            foreach (var parent in node.ParentCheckpointIds)
            {
                if (_nodes.TryGetValue(parent, out var owner) && owner.SourceId != node.SourceId) throw new InvalidOperationException("Checkpoint ancestry crosses Source identity.");
                if (!children.TryGetValue(parent, out var list)) throw new InvalidOperationException("Checkpoint parent is missing.");
                list.Add(node.CheckpointId);
            }
        }
        var ready = new Queue<CheckpointId>(remaining.Where(p => p.Value == 0).Select(p => p.Key));
        int visited = 0;
        while (ready.TryDequeue(out var id))
        {
            visited++;
            foreach (var child in children[id]) if (--remaining[child] == 0) ready.Enqueue(child);
        }
        if (visited != _nodes.Count) throw new InvalidOperationException("Checkpoint graph contains a cycle.");
    }

    public static IReadOnlySet<CheckpointId> ReachableCheckpoints(IEnumerable<SourceCheckpoint> checkpoints,
        SourceId source, IEnumerable<CheckpointId> tips)
    {
        var nodes = checkpoints.Where(c => c.SourceId == source).ToDictionary(c => c.CheckpointId);
        var visited = new HashSet<CheckpointId>();
        var pending = new Stack<CheckpointId>(tips);
        while (pending.TryPop(out var id))
        {
            if (!visited.Add(id)) continue;
            if (!nodes.TryGetValue(id, out var node)) throw new InvalidOperationException("Missing source checkpoint.");
            foreach (var parent in node.ParentCheckpointIds) pending.Push(parent);
        }
        return visited;
    }

    internal long LastTraversalCount { get; private set; }

    public HistoryMergeBase FindBase(CheckpointId ours, CheckpointId theirs)
    {
        LastTraversalCount = 0;
        var o = Ancestors(ours); var t = Ancestors(theirs);
        if (o.Contains(theirs)) return new(HistoryMergeMode.NoOp, null);
        if (t.Contains(ours)) return new(HistoryMergeMode.FastForwardLike, null);
        var best = CommonBases(o, t);
        if (best.Count == 0) return new(HistoryMergeMode.NoCommonBase, null);
        return best.Count == 1 ? new(HistoryMergeMode.ThreeWay, best.Single())
            : new(HistoryMergeMode.MultipleMergeBases, null);
    }

    internal IReadOnlyCollection<CheckpointId> FindPreservationBases(CheckpointId left, CheckpointId right)
        => CommonBases(Ancestors(left), Ancestors(right));

    private HashSet<CheckpointId> CommonBases(HashSet<CheckpointId> left, HashSet<CheckpointId> right)
    {
        left.IntersectWith(right);
        var best = new HashSet<CheckpointId>(left);
        foreach (var candidate in left)
        {
            LastTraversalCount++;
            foreach (var parent in _nodes[candidate].ParentCheckpointIds) { LastTraversalCount++; best.Remove(parent); }
        }
        return best;
    }

    private HashSet<CheckpointId> Ancestors(CheckpointId id)
    {
        var result = new HashSet<CheckpointId>(); var pending = new Stack<CheckpointId>(); pending.Push(id);
        while (pending.TryPop(out var current))
        {
            if (!result.Add(current)) continue;
            LastTraversalCount++;
            if (!_nodes.TryGetValue(current, out var node)) throw new InvalidOperationException("Checkpoint is missing.");
            foreach (var parent in node.ParentCheckpointIds) { LastTraversalCount++; pending.Push(parent); }
        }
        return result;
    }
}
