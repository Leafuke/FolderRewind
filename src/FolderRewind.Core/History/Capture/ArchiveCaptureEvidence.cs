using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace FolderRewind.History.Capture;

internal sealed record ArchiveCaptureEvidence(
    IReadOnlyDictionary<string, SourceCaptureFileState> Files,
    IReadOnlyList<string> SizeDrift)
{
    internal static bool TryMatch(ArchiveSafeListing listing, IReadOnlyDictionary<string, SourceCaptureFileState> planned,
        IReadOnlyList<string> emptyDirectories, string? marker, out ArchiveCaptureEvidence? evidence, out string error)
    {
        evidence = null;
        error = string.Empty;
        if (marker is not null && !listing.Files.ContainsKey(marker))
        {
            error = "Smart deletion marker is missing.";
            return false;
        }
        if (listing.Files.Count != planned.Count + (marker is null ? 0 : 1))
        {
            error = $"Archive file count mismatch. Planned {planned.Count}, found {listing.Files.Count}.";
            return false;
        }

        var actual = new Dictionary<string, SourceCaptureFileState>(StringComparer.Ordinal);
        var drift = new List<string>();
        var allowedDirectories = new HashSet<string>(emptyDirectories, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, observed) in planned)
        {
            if (marker is not null && StringComparer.OrdinalIgnoreCase.Equals(path, marker)
                || !listing.Files.TryGetValue(path, out var entry))
            {
                error = $"Archive entry is missing: {path}";
                return false;
            }
            actual.Add(path, observed with { Size = entry.Size });
            if (entry.Size != observed.Size) drift.Add(path);
            AddParents(allowedDirectories, path);
        }
        foreach (var directory in emptyDirectories) AddParents(allowedDirectories, directory);
        if (marker is not null) AddParents(allowedDirectories, marker);

        var archiveDirectories = new HashSet<string>(listing.Directories, StringComparer.OrdinalIgnoreCase);
        foreach (var directory in listing.Directories) AddParents(archiveDirectories, directory);
        if (listing.Directories.Any(path => !allowedDirectories.Contains(path))
            || emptyDirectories.Any(path => !archiveDirectories.Contains(path)))
        {
            error = "Archive directories differ from the capture plan.";
            return false;
        }

        evidence = new(actual, drift);
        return true;
    }

    internal ImmutableSortedDictionary<string, SourceCaptureFileState> Apply(
        SourceCaptureBaseline? parent, IEnumerable<string> deleted)
    {
        var logical = (parent?.FileStates ?? ImmutableSortedDictionary.Create<string, SourceCaptureFileState>(StringComparer.Ordinal)).ToBuilder();
        foreach (var path in deleted) logical.Remove(path);
        foreach (var file in Files) logical[file.Key] = file.Value;
        return logical.ToImmutable();
    }

    private static void AddParents(HashSet<string> directories, string path)
    {
        while (path.LastIndexOf('/') is var separator && separator >= 0)
        {
            path = path[..separator];
            directories.Add(path);
        }
    }
}
