using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;

namespace FolderRewind.Services;

/// <summary>Plugin-visible streams are limited to the risk batch and come only from captured local bytes.</summary>
public sealed class FolderCopyRiskView : ICapturedSourceView, IDisposable
{
    private readonly IReadOnlyDictionary<string, CopyCandidate> _files;
    private readonly HashSet<string> _risks;
    private readonly FolderCopyRequest _request;
    private readonly int _fileLimit;
    private readonly long _byteLimit;
    private readonly Dictionary<string, Stream> _streams = new(StringComparer.OrdinalIgnoreCase);
    private bool _opened, _disposed;

    internal FolderCopyRiskView(IReadOnlyDictionary<string, CopyCandidate> files, IEnumerable<string> risks,
        FolderCopyRequest request, int maximumFiles, long maximumBytes)
    {
        _files = files;
        _risks = risks.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _request = request;
        _fileLimit = maximumFiles;
        _byteLimit = maximumBytes;
    }

    public IEnumerable<string> LogicalPaths => _files.Values.Where(f => !f.Directory && !f.ReadFailed).Select(f => f.Path);
    public CapturedPathPresence GetPathPresence(string relativePath)
    {
        var path = ArtifactPathRules.NormalizeRelativePath(relativePath);
        if (_files.TryGetValue(path, out var entry) && !entry.Directory && !entry.ReadFailed) return CapturedPathPresence.Present;
        if (_request.IncludeFile?.Invoke(path) is false || PreviewStoragePaths.IsReserved(path)) return CapturedPathPresence.OutsideBoundary;
        while (path.LastIndexOf('/') is var split && split >= 0)
        {
            path = path[..split];
            if (_request.MayDescend?.Invoke(path) is false) return CapturedPathPresence.OutsideBoundary;
        }
        return CapturedPathPresence.Missing;
    }

    public ValueTask<IReadOnlyDictionary<string, Stream>> OpenRiskFilesAsync(IReadOnlyList<string> relativePaths, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_opened) throw new InvalidOperationException("A capture view supplies one batch.");
        _opened = true;
        long remaining = _byteLimit;
        foreach (var path in relativePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (_streams.Count >= _fileLimit) break;
            if (!_risks.Contains(path) || !_files.TryGetValue(path, out var file) || file.SealedFile is null || file.Size > remaining) continue;
            var stream = FolderCopyFileSystem.OpenContent(file.SealedFile);
            _streams.Add(path, stream);
            if (stream.Length != file.Size) throw new IOException("Risk file differs from the sealed inventory.");
            remaining -= file.Size;
        }
        return ValueTask.FromResult<IReadOnlyDictionary<string, Stream>>(_streams);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var stream in _streams.Values) stream.Dispose();
    }
}

