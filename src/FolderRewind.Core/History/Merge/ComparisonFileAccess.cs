using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Merge;

/// <summary>Shares a verified, bounded prefix across opens. Every stream expires with the comparison invocation.</summary>
internal sealed class ComparisonFileAccess(string version, string representation, MergePathPresence presence,
    string root, MergeFileValue? value, int limit, CancellationToken token) : IComparisonFile, IDisposable, IAsyncDisposable
{
    private readonly SemanticMergeSourceView _view = new(MergeTreeManifest.Empty, root, token);
    private readonly List<SemanticMergeStream> _streams = [];
    private Task<byte[]>? _content;
    private bool _disposed;
    internal FileComparisonSide Side => new(version, representation, presence, presence == MergePathPresence.Present ? value?.Length : null,
        presence == MergePathPresence.Present && value is not null ? this : null);

    public async ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken)
    {
        Task<byte[]> content;
        lock (_streams)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested(); token.ThrowIfCancellationRequested();
            if (presence != MergePathPresence.Present || value is null) throw new UnauthorizedAccessException("File not present in this input.");
            content = _content ??= LoadAsync(value, cancellationToken);
        }
        var bytes = await content.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_streams)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested();
            _streams.RemoveAll(stream => stream.IsClosed);
            if (_streams.Count >= 64) throw new IOException("Too many open comparison streams.");
            var stream = new SemanticMergeStream(new MemoryStream(bytes, false), token.ThrowIfCancellationRequested, null);
            _streams.Add(stream);
            return stream;
        }
    }

    private async Task<byte[]> LoadAsync(MergeFileValue file, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, token);
        await using var verified = await _view.OpenVerifiedAsync(file, linked.Token).ConfigureAwait(false);
        var bytes = new byte[(int)Math.Min(file.Length, limit)];
        await verified.ReadExactlyAsync(bytes, linked.Token).ConfigureAwait(false);
        return bytes;
    }

    public void Dispose()
    {
        lock (_streams)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var stream in _streams) stream.Dispose();
            _streams.Clear(); _content = null; _view.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<byte[]>? content;
        lock (_streams) { content = _content; Dispose(); }
        if (content is null) return;
        // A reader can still be validating the historical file when a non-cooperative
        // provider returns. Drain that local read before the host deletes its workspace.
        try { await content.ConfigureAwait(false); }
        catch (Exception) when (content.IsFaulted || content.IsCanceled) { }
    }
}
