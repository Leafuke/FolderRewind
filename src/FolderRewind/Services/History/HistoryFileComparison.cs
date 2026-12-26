using FolderRewind.History.Domain;
using FolderRewind.History.Merge;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

/// <summary>Owns the two materialized historical trees until all in-flight reads have drained.</summary>
internal sealed class HistoryFileComparison : IAsyncDisposable
{
    private readonly HistoricalPreviewWorkspace _left, _right;
    private readonly MergeTreeManifest _leftTree, _rightTree;
    private readonly Dictionary<string, HistoryFileChange> _paths;
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private Task? _disposal;
    internal IReadOnlyList<HistoryFileChange> Changes { get; }
    internal IReadOnlyList<HistoryComparisonProvider> Providers { get; }

    internal HistoryFileChange? FindChange(string path) => _paths.GetValueOrDefault(path);
    internal VersionId VersionForSide(bool left) => (left ? _left : _right).Version.VersionId;

    internal bool IsReadLimited(string path)
    {
        var limit = FileComparisonLimits.Default.MaximumReadBytesPerSide;
        return _leftTree.Files.TryGetValue(path, out var a) && a.Length > limit ||
            _rightTree.Files.TryGetValue(path, out var b) && b.Length > limit;
    }

    internal async Task<FileComparisonLayout> LayoutAsync(string path, FileComparisonResult result, CancellationToken token)
    {
        if (!result.IsTruncated || !FileComparisonLayout.HasGaps(result.Lines) || IsReadLimited(path) ||
            !_paths.TryGetValue(path, out var row) || row.Left != MergePathPresence.Present || row.Right != MergePathPresence.Present)
            return FileComparisonLayout.Create(result.Lines, token);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _reader.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Both files fit the comparison byte budget. Read past the normal 5,000-line
            // preview cutoff without granting the plugin any additional file access.
            var a = await MergeFilePreview.ReadVerifiedAsync(_leftTree.Files[path], _left.DirectoryPath, linked.Token, forFileUnits: true).ConfigureAwait(false);
            var b = await MergeFilePreview.ReadVerifiedAsync(_rightTree.Files[path], _right.DirectoryPath, linked.Token, forFileUnits: true).ConfigureAwait(false);
            return FileComparisonLayout.Create(result.Lines, linked.Token, a.CanCompare ? a.Text : null, b.CanCompare ? b.Text : null);
        }
        finally { _reader.Release(); }
    }

    private HistoryFileComparison(HistoricalPreviewWorkspace left, HistoricalPreviewWorkspace right, MergeTreeManifest a, MergeTreeManifest b, CancellationToken token)
    {
        _left = left; _right = right; _leftTree = a; _rightTree = b;
        Changes = HistoryFileComparisonInput.Compare(new(left.Version, a, !left.IsPartial), new(right.Version, b, !right.IsPartial), token);
        _paths = Changes.ToDictionary(row => row.Path, StringComparer.Ordinal);
        Providers = PluginV3FileComparison.Options(left.Origin.Kind);
    }

    internal static async Task<HistoryFileComparison> OpenAsync(BackupConfig config, Guid sourceId, VersionId left, VersionId right, CancellationToken token)
    {
        var a = await NativeHistoryApplicationService.PrepareHistoricalInputAsync(config, sourceId, left, null, false, token).ConfigureAwait(false);
        HistoricalPreviewWorkspace? b = null;
        try
        {
            b = left == right ? a : await NativeHistoryApplicationService.PrepareHistoricalInputAsync(config, sourceId, right, null, false, token).ConfigureAwait(false);
            var first = await MergeTreeManifest.ReadAsync(a.DirectoryPath, _ => true, token).ConfigureAwait(false);
            var second = a == b ? first : await MergeTreeManifest.ReadAsync(b.DirectoryPath, _ => true, token).ConfigureAwait(false);
            return new(a, b, first, second, token);
        }
        catch
        {
            try { if (b is not null && b != a) await b.DisposeAsync().ConfigureAwait(false); }
            finally { await a.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    internal async Task<FileComparisonResult?> CompareAsync(string path, string providerKey, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _reader.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_paths.TryGetValue(path, out var row)) throw new UnauthorizedAccessException("The file does not belong to this comparison.");
            var provider = Providers.Single(p => p.Key == providerKey);
            ComparisonInputFile Side(HistoricalPreviewWorkspace side, MergeTreeManifest tree, MergePathPresence presence)
                => new(side.Version.VersionId.ToString(), side.RepresentationId!.Value.ToString(), presence, side.DirectoryPath,
                    presence == MergePathPresence.Present ? tree.Files[path] : null);
            return await PluginV3FileComparison.CompareAsync(provider, _left.Origin.Kind, _left.FolderId, path,
                Side(_left, _leftTree, row.Left), Side(_right, _rightTree, row.Right), linked.Token).ConfigureAwait(false);
        }
        finally { _reader.Release(); }
    }

    internal async Task ExportFileAsync(string path, bool left, Stream destination, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _reader.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_paths.TryGetValue(path, out var row) || (left ? row.Left : row.Right) != MergePathPresence.Present)
                throw new UnauthorizedAccessException("This comparison side has no readable file.");
            using var view = new SemanticMergeSourceView(MergeTreeManifest.Empty, (left ? _left : _right).DirectoryPath, linked.Token);
            await using var file = await view.OpenVerifiedAsync((left ? _leftTree : _rightTree).Files[path], linked.Token).ConfigureAwait(false);
            await file.CopyToAsync(destination, linked.Token).ConfigureAwait(false);
        }
        finally { _reader.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetime) return new(_disposal ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _reader.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            try { if (_right != _left) await _right.DisposeAsync().ConfigureAwait(false); }
            finally { await _left.DisposeAsync().ConfigureAwait(false); }
        }
        finally { _reader.Release(); _lifetime.Dispose(); }
    }
}
