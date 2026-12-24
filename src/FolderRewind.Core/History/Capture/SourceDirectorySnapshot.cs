using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.Artifacts;

namespace FolderRewind.History.Capture;

/// <summary>Host-owned directory inventory from the same stable view as the file witness.</summary>
public static class SourceDirectorySnapshot
{
    // Observe the strict file scan only for live capture, where links are skipped.
    // A different pruning decision means it cannot witness the directory tree.
    internal sealed class Capture(HistoryRestoreTreeScope scope, bool enforceLimits)
    {
        private readonly Builder _builder = new(enforceLimits);
        private bool _needsSeparateScan;

        internal void Observe(string relative, bool descend)
        {
            if (_needsSeparateScan) return;
            if (scope.MayDescend(relative) != descend)
            {
                _needsSeparateScan = true;
                return;
            }
            if (scope.Includes(relative, isDirectory: true)) _builder.Add(relative);
        }

        internal ImmutableArray<string> Complete(string root, IEnumerable<string> files, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return _needsSeparateScan
                ? Read(root, path => scope.Includes(path), files, token, enforceLimits, skipLinks: true,
                    includeDirectory: path => scope.Includes(path, isDirectory: true), mayDescend: scope.MayDescend)
                : _builder.Complete(files, token);
        }
    }

    public static ImmutableArray<string> Read(string root, Func<string, bool> include,
        IEnumerable<string> files, CancellationToken token, bool enforceLimits = true, bool skipLinks = false,
        Func<string, bool>? includeDirectory = null, Func<string, bool>? mayDescend = null)
    {
        using var timing = Services.HistoryOperationDiagnostics.Current?.Measure("source-directory-inventory");
        var builder = new Builder(enforceLimits);
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (Services.PreviewStoragePaths.IsReserved(entry.FullName)) continue;
                var attributes = entry.Attributes;
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    if (!include(Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'))) continue;
                    if (!skipLinks && (attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("A stable Native source cannot contain filesystem links.");
                    continue;
                }
                var relative = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                var included = (includeDirectory ?? include)(relative);
                var descend = mayDescend?.Invoke(relative) ?? true;
                if (!included && !descend) continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (skipLinks) continue;
                    throw new IOException("A stable Native source cannot contain filesystem links.");
                }
                if (descend) pending.Push(entry.FullName);
                if (included) builder.Add(relative);
            }
        }
        return builder.Complete(files, token);
    }

    private sealed class Builder(bool enforceLimits)
    {
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);

        internal ImmutableArray<string> Complete(IEnumerable<string> files, CancellationToken token)
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                AddParents(file);
            }
            return [.. _directories.Order(StringComparer.Ordinal)];
        }

        internal void Add(string path)
        {
            _directories.Add(ArtifactPathRules.NormalizeRelativePath(path));
            AddParents(path);
        }

        private void AddParents(string path)
        {
            while (path.LastIndexOf('/') is var separator && separator >= 0)
            {
                path = path[..separator];
                if (_directories.Contains(path)) break;
                _directories.Add(ArtifactPathRules.NormalizeRelativePath(path));
            }
            if (enforceLimits && _directories.Count > ArtifactTransformLimits.Default.MaximumFiles)
                throw new InvalidDataException("Native directory inventory exceeds its entry budget.");
        }
    }

    public static void Validate(IReadOnlyList<string> directories, IEnumerable<string> filePaths, bool enforceLimits = true)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in filePaths)
            if (file != ArtifactPathRules.NormalizeRelativePath(file) || !files.Add(file))
                throw new InvalidDataException("Native file inventory is ambiguous.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (enforceLimits && directories.Count + files.Count > ArtifactTransformLimits.Default.MaximumFiles)
            throw new InvalidDataException("Native logical tree exceeds its entry budget.");
        foreach (var directory in directories)
            if (directory != ArtifactPathRules.NormalizeRelativePath(directory) || !paths.Add(directory) || files.Contains(directory))
                throw new InvalidDataException("Native directory inventory is ambiguous.");
        foreach (var entry in directories.Concat(files))
        {
            var parent = entry;
            while (parent.LastIndexOf('/') is var separator && separator >= 0)
            { parent = parent[..separator]; if (!paths.Contains(parent)) throw new InvalidDataException("Native logical tree is missing a parent directory."); }
        }
    }
}
