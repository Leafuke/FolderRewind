using System.Security.Cryptography;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.IO;

namespace FolderRewind.Services;

internal enum FolderDifference { Same, LikelySame, Modified, LeftOnly, RightOnly, TypeChanged, Skipped }
internal sealed record ToolEntry(string Relative, bool Directory, long Length, DateTime Modified, string? Digest, bool Skipped);
internal sealed record ToolPair(string Relative, ToolEntry? Left, ToolEntry? Right, FolderDifference Status, string? Match)
{
    public bool IsDirectory => Left?.Directory == true || Right?.Directory == true;
    public bool Comparable => !IsDirectory && Left is { Skipped: false } && Right is { Skipped: false };
}

internal static class LocalToolFiles
{
    internal const int InputLimit = 2 << 20;
    internal const int MaxEntries = 100_000;

    internal static async Task<TextToolFile> ReadAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var directory = new DirectoryPathLease(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (stream.Length > InputLimit) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return new(Path.GetFileName(path), bytes);
    }

    internal static async Task<IReadOnlyList<ToolEntry>> InventoryAsync(string folder, bool exact, CancellationToken token)
    {
        using var root = new DirectoryPathLease(folder);
        var files = new List<ToolEntry>();
        var pending = new Stack<string>();
        pending.Push(root.PhysicalPath);
        while (pending.TryPop(out var path))
        {
            token.ThrowIfCancellationRequested();
            using var current = new DirectoryPathLease(path);
            if (!string.Equals(path, current.PhysicalPath, StringComparison.OrdinalIgnoreCase)) throw new IOException();
            foreach (var item in new DirectoryInfo(current.PhysicalPath).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (files.Count >= MaxEntries) throw new InvalidDataException();
                bool directory = item is DirectoryInfo;
                bool skipped = (item.Attributes & FileAttributes.ReparsePoint) != 0;
                string? hash = null;
                long length = 0;
                if (!skipped)
                {
                    if (directory) pending.Push(item.FullName);
                    else
                    {
                        length = ((FileInfo)item).Length;
                        if (exact)
                        {
                            await using var stream = new FileStream(item.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                            if (stream.Length != length) throw new IOException();
                            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                        }
                    }
                }
                files.Add(new(Path.GetRelativePath(root.PhysicalPath, item.FullName), directory, length,
                    item.LastWriteTimeUtc, hash, skipped));
            }
        }
        return files.OrderBy(x => x.Relative, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task<IReadOnlyList<ToolPair>> CompareAsync(string left, string right, bool exact, CancellationToken token)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var a = (await InventoryAsync(left, exact, token).ConfigureAwait(false)).ToDictionary(x => x.Relative, comparer);
        var b = (await InventoryAsync(right, exact, token).ConfigureAwait(false)).ToDictionary(x => x.Relative, comparer);
        static Dictionary<string, string> Index(Dictionary<string, ToolEntry> items, Dictionary<string, ToolEntry> other) =>
            items.Values.Where(f => f.Digest is not null && !other.ContainsKey(f.Relative)).GroupBy(f => f.Digest!)
                .ToDictionary(g => g.Key, g => g.First().Relative);
        var onlyLeft = Index(a, b);
        var onlyRight = Index(b, a);
        var rows = new List<ToolPair>();
        foreach (var path in a.Keys.Union(b.Keys, comparer).Order(comparer))
        {
            token.ThrowIfCancellationRequested();
            var l = a.GetValueOrDefault(path);
            var r = b.GetValueOrDefault(path);
            var status = (l, r) switch
            {
                ({ Skipped: true }, _) or (_, { Skipped: true }) => FolderDifference.Skipped,
                (null, _) => FolderDifference.RightOnly,
                (_, null) => FolderDifference.LeftOnly,
                _ when l.Directory != r.Directory => FolderDifference.TypeChanged,
                _ when l.Directory => FolderDifference.Same,
                _ when l.Length != r.Length => FolderDifference.Modified,
                _ when exact => l.Digest == r.Digest ? FolderDifference.Same : FolderDifference.Modified,
                _ => l.Modified == r.Modified ? FolderDifference.LikelySame : FolderDifference.Modified
            };
            string? match = l is null && r?.Digest is string rd ? onlyLeft.GetValueOrDefault(rd) :
                r is null && l?.Digest is string ld ? onlyRight.GetValueOrDefault(ld) : null;
            rows.Add(new(path, l, r, status, match));
        }
        return rows;
    }

    internal static async Task<TextToolFile> OpenEntryAsync(string folder, ToolEntry entry, CancellationToken token)
    {
        using var root = new DirectoryPathLease(folder);
        string file = Resolve(root.PhysicalPath, entry.Relative);
        using var directory = new DirectoryPathLease(Path.GetDirectoryName(file)!);
        if (entry.Skipped || entry.Directory || !string.Equals(directory.PhysicalPath, Path.GetDirectoryName(file),
                StringComparison.OrdinalIgnoreCase)) throw new IOException();
        var input = await ReadAsync(file, token).ConfigureAwait(false);
        if (input.Content.Length != entry.Length || (entry.Digest is null ? File.GetLastWriteTimeUtc(file) != entry.Modified :
            Convert.ToHexString(SHA256.HashData(input.Content.Span)) != entry.Digest)) throw new IOException();
        return input;
    }

    private static string Resolve(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(s => s is "" or "." or ".." ||
                s.EndsWith(' ') || s.EndsWith('.') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException();
        // A pinned volume path uses the extended Win32 namespace, where '/' is literal.
        return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    // Save a separate file, or publish an entire tree as a new directory. Never overwrite
    // a user-selected path, even if it appears after the destination picker closes.
    internal static async Task<string> ExportAsync(string folder, string name,
        IReadOnlyDictionary<string, byte[]> outputs, bool tree, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (outputs.Count == 0 || !tree && outputs.Count != 1 || Path.GetFileName(name) != name) throw new InvalidDataException();
        using var root = new DirectoryPathLease(folder);
        var target = Resolve(root.PhysicalPath, name);
        var staging = Path.Combine(root.PhysicalPath, ".fr-text-" + Guid.NewGuid().ToString("N"));
        bool created = false;
        try
        {
            if (tree) { Directory.CreateDirectory(staging); created = true; }
            foreach (var (relative, bytes) in outputs)
            {
                token.ThrowIfCancellationRequested();
                var path = tree ? Resolve(staging, relative) : staging;
                if (tree) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                created = true;
                await output.WriteAsync(bytes, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (tree) Directory.Move(staging, target);
            else File.Move(staging, target);
            created = false;
            return Path.Combine(Path.GetFullPath(folder), name);
        }
        finally
        {
            if (created)
            {
                if (tree) Directory.Delete(staging, recursive: true);
                else File.Delete(staging);
            }
        }
    }
}
