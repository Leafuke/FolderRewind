using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FolderRewind.History.Merge;

public enum HistoryFileChangeKind { Added, Modified, Deleted, Filtered, Unknown, Structure }
public sealed record HistoryFileChange(string Path, MergePathPresence Left, MergePathPresence Right, HistoryFileChangeKind Kind);

internal sealed class HistoryFileComparisonInput(SourceVersion version, MergeTreeManifest tree, bool exactFiles)
{
    internal MergeTreeManifest Tree => tree;
    private readonly HistoryRestoreTreeScope? _scope = version.BoundaryConfidence == HistoricalBoundaryConfidence.Known
        && Path.IsPathFullyQualified(version.SourceDescriptorSnapshot.PathHint) && Enum.IsDefined(version.EffectiveSourceBoundary.ScopeMode)
        && Enum.IsDefined(version.EffectiveSourceBoundary.FilterMode)
        ? new(new(version.SourceId, version.SourceDescriptorSnapshot.PathHint, version.EffectiveSourceBoundary)) : null;

    internal MergePathPresence Presence(string path)
    {
        if (_scope is not null && !_scope.Includes(path)) return MergePathPresence.Filtered;
        if (tree.Files.ContainsKey(path)) return MergePathPresence.Present;
        return exactFiles && _scope is not null ? MergePathPresence.Absent : MergePathPresence.Unknown;
    }

    internal static IReadOnlyList<HistoryFileChange> Compare(HistoryFileComparisonInput left, HistoryFileComparisonInput right, CancellationToken token)
    {
        var paths = left.Tree.Files.Keys.Concat(right.Tree.Files.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var structural = GenericFileMergeProvider.StructuralGroups(left.Tree, right.Tree).SelectMany(group => group).ToHashSet(StringComparer.Ordinal);
        var result = new List<HistoryFileChange>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var a = left.Presence(path); var b = right.Presence(path);
            if (a != MergePathPresence.Present && b != MergePathPresence.Present) continue;
            if (a == b && left.Tree.Files[path].Digest == right.Tree.Files[path].Digest && left.Tree.Files[path].Length == right.Tree.Files[path].Length) continue;
            var kind = a == MergePathPresence.Filtered || b == MergePathPresence.Filtered ? HistoryFileChangeKind.Filtered
                : a == MergePathPresence.Unknown || b == MergePathPresence.Unknown ? HistoryFileChangeKind.Unknown
                : structural.Contains(path) ? HistoryFileChangeKind.Structure
                : a == MergePathPresence.Absent ? HistoryFileChangeKind.Added
                : b == MergePathPresence.Absent ? HistoryFileChangeKind.Deleted : HistoryFileChangeKind.Modified;
            result.Add(new(path, a, b, kind));
        }
        return result.AsReadOnly();
    }
}
