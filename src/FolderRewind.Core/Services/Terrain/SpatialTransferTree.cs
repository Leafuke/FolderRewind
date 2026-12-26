using FolderRewind.History.Merge;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using System.Globalization;
using System.Security.Cryptography;

namespace FolderRewind.Services;

/// <summary>Strict inventory under one pinned world. A partial materialization retains its inventory but refuses
/// opens outside the frozen files, so a missing payload can never masquerade as an ungenerated cell.</summary>
internal sealed class SpatialTransferTree : IMergeSourceView, IDisposable
{
    private readonly string _root;
    private readonly MergeInputEntry[] _page;
    private readonly Dictionary<string, MergeInputEntry> _entries;
    private readonly HashSet<string> _excluded;
    private readonly IReadOnlySet<string>? _captured;
    private readonly CancellationToken _token;
    private readonly List<SemanticMergeStream> _streams = [];
    private bool _disposed;

    private SpatialTransferTree(string root, Dictionary<string, MergeInputEntry> entries, HashSet<string> excluded,
        IReadOnlySet<string>? captured, CancellationToken token)
    {
        _root = root;
        _entries = entries;
        _page = entries.Values.OrderBy(e => e.RelativePath, StringComparer.Ordinal).ToArray();
        _excluded = excluded;
        _captured = captured;
        _token = token;
    }

    internal static SpatialTransferTree Scan(string root, IReadOnlyList<string> runtimeFiles, CancellationToken token)
    {
        using var binding = new DirectoryPathLease(root);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in runtimeFiles) { SemanticMergeSourceView.Canonical(path); excluded.Add(path); }
        var entries = new Dictionary<string, MergeInputEntry>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(binding.PhysicalPath);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            using var parent = new DirectoryPathLease(directory);
            if (!StringComparer.OrdinalIgnoreCase.Equals(parent.PhysicalPath, directory))
                throw new IOException("A world directory changed or redirects outside its root.");
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var path = Path.GetRelativePath(binding.PhysicalPath, item.FullName).Replace('\\', '/');
                SemanticMergeSourceView.Canonical(path);
                if (excluded.Contains(path)) continue;
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("World contains a filesystem link: " + path);
                var isDirectory = item is DirectoryInfo;
                if (entries.Count >= 1_000_000 || !entries.TryAdd(path, new(path, isDirectory, item is FileInfo file ? file.Length : 0, "")))
                    throw new InvalidDataException("World inventory exceeds its limit or contains a case collision: " + path);
                if (isDirectory) pending.Push(item.FullName);
            }
        }
        return new(binding.PhysicalPath, entries, excluded, null, token);
    }

    internal long SizeOf(IReadOnlySet<string>? paths) => _entries.Values.Where(e => !e.IsDirectory && (paths is null || paths.Contains(e.RelativePath))).Sum(e => e.Length);

    internal async Task<(SpatialTransferTree Tree, Dictionary<string, string> Hashes)> FreezeAsync(string destination,
        IReadOnlySet<string>? paths, CancellationToken token, SpatialTransferPublication? owner = null)
    {
        EnsureDirectory(destination);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var buffer = new byte[128 * 1024];
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in _page)
        {
            token.ThrowIfCancellationRequested();
            if (paths is not null && !paths.Contains(entry.RelativePath)) continue;
            var path = ArtifactPathRules.ResolveUnderRoot(destination, entry.RelativePath);
            if (entry.IsDirectory) { EnsureDirectory(path); continue; }
            EnsureDirectory(Path.GetDirectoryName(path)!);
            await using var source = await OpenReadAsync(entry.RelativePath, token);
            await using var target = owner?.CreateFile(path) ?? new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true);
            int read; long length = 0;
            while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                length = checked(length + read);
                if (length > entry.Length) throw new IOException("A world file grew during capture: " + entry.RelativePath);
                digest.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            if (length != entry.Length) throw new IOException("A world file changed during capture: " + entry.RelativePath);
            target.Flush(true);
            hashes.Add(entry.RelativePath, Convert.ToHexString(digest.GetHashAndReset()));
        }
        return (new(destination, _entries, _excluded, paths, _token), hashes);
        void EnsureDirectory(string path)
        {
            if (owner is null) Directory.CreateDirectory(path);
            else owner.EnsureDirectory(path);
        }
    }

    internal static async Task VerifyTreeAsync(SpatialTransferTree output, IReadOnlyDictionary<string, string> expected,
        IEnumerable<string> expectedDirectories, CancellationToken token)
    {
        if (output._entries.Values.Count(e => !e.IsDirectory) != expected.Count ||
            expectedDirectories.Any(directory => !output._entries.TryGetValue(directory, out var e) || !e.IsDirectory))
            throw new InvalidDataException("The generated world inventory changed.");
        foreach (var (path, digest) in expected)
        {
            await using var stream = await output.OpenReadAsync(path, token);
            if (Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != digest)
                throw new InvalidDataException("Generated world content failed verification: " + path);
        }
    }
    internal IEnumerable<string> Directories => _page.Where(e => e.IsDirectory).Select(e => e.RelativePath);

    public ValueTask<MergeInputPage> ReadPageAsync(string? cursor, int count, CancellationToken cancellationToken)
    {
        Check(); cancellationToken.ThrowIfCancellationRequested();
        int offset = cursor is null ? 0 : int.Parse(cursor, NumberStyles.None, CultureInfo.InvariantCulture);
        if (offset < 0 || offset > _page.Length || count is < 1 or > 500) throw new InvalidDataException("Invalid transfer inventory page.");
        var page = _page.AsSpan(offset, Math.Min(count, _page.Length - offset)).ToArray();
        int next = offset + page.Length;
        return ValueTask.FromResult(new MergeInputPage(page, next < _page.Length ? next.ToString(CultureInfo.InvariantCulture) : null));
    }

    public ValueTask<MergePathCoverage> InspectPathAsync(string relativePath, CancellationToken cancellationToken)
    {
        Check(); cancellationToken.ThrowIfCancellationRequested(); SemanticMergeSourceView.Canonical(relativePath);
        _entries.TryGetValue(relativePath, out var entry);
        if (entry is not null && entry.RelativePath != relativePath) throw new InvalidDataException("World path casing differs: " + relativePath);
        var state = entry is not null ? MergePathPresence.Present : _excluded.Contains(relativePath) ? MergePathPresence.Filtered : MergePathPresence.Absent;
        return ValueTask.FromResult(new MergePathCoverage(relativePath, state, entry, []));
    }
    public ValueTask<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_streams)
        {
            Check(); SemanticMergeSourceView.Canonical(relativePath);
            if (!_entries.TryGetValue(relativePath, out var entry) || entry.IsDirectory || entry.RelativePath != relativePath
                || (_captured is not null && !_captured.Contains(relativePath))) throw new IOException("File is outside the fixed transfer input: " + relativePath);
            _streams.RemoveAll(s => s.IsClosed);
            if (_streams.Count >= 64) throw new IOException("Too many open transfer files.");
            var path = ArtifactPathRules.ResolveUnderRoot(_root, relativePath);
            using var root = new DirectoryPathLease(_root);
            using var parent = new WindowsDirectoryReadLease(path);
            var expected = Path.GetDirectoryName(ArtifactPathRules.ResolveUnderRoot(root.PhysicalPath, relativePath));
            if (!StringComparer.OrdinalIgnoreCase.Equals(expected, parent.PhysicalDirectory)) throw new IOException("World path redirects: " + relativePath);
            var file = WindowsDirectoryReadLease.OpenPayload(path);
            var stream = new SemanticMergeStream(file, Check, null);
            _streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        }
    }
    private void Check() { ObjectDisposedException.ThrowIf(_disposed, this); _token.ThrowIfCancellationRequested(); }
    public void Dispose()
    {
        lock (_streams) { _disposed = true; foreach (var stream in _streams) stream.Dispose(); _streams.Clear(); }
    }
}
