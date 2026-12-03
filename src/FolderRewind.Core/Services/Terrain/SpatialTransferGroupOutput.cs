using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using System.Security.Cryptography;

namespace FolderRewind.Services;

internal sealed class SpatialTransferGroupOutput(SpatialTransferPublication owner, string scratch, IReadOnlyList<string> authorized,
    SemanticMergeOutputBudget budget, CancellationToken token) : ISpatialTransferOutput, IDisposable
{
    private readonly HashSet<string> _allowed = authorized.ToHashSet(StringComparer.Ordinal);
    private readonly Dictionary<string, SemanticMergeStream?> _changes = new(StringComparer.Ordinal);
    private bool _closed;

    private void Check(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_closed, this);
        if (!_allowed.Contains(path) || _changes.ContainsKey(path)) throw new InvalidDataException("Unclaimed or repeated group output: " + path);
    }
    public ValueTask<Stream> OpenWriteAsync(string relativePath, CancellationToken cancellationToken)
    {
        lock (_changes)
        {
            Check(relativePath, cancellationToken);
            if (_changes.Values.Count(s => s is { IsClosed: false }) >= 64) throw new IOException("Too many open transfer writers.");
            budget.Charge(0, 1);
            // The plugin's relative name is only a claim key. Scratch files are fresh, opaque siblings.
            var path = Path.Combine(scratch, _changes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var file = owner.CreateFile(path);
            long highWater = 0;
            var stream = new SemanticMergeStream(file,
                () => { ObjectDisposedException.ThrowIf(_closed, this); token.ThrowIfCancellationRequested(); },
                end =>
                {
                    long extra = Math.Max(0, end - highWater);
                    var reservation = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(scratch, extra));
                    try { budget.Charge(extra); highWater = Math.Max(highWater, end); return reservation; }
                    catch { reservation.Dispose(); throw; }
                }, _ => file.Flush(true));
            _changes.Add(relativePath, stream);
            return ValueTask.FromResult<Stream>(stream);
        }
    }
    public ValueTask DeleteAsync(string relativePath, CancellationToken cancellationToken)
    {
        lock (_changes) { Check(relativePath, cancellationToken); _changes.Add(relativePath, null); }
        return ValueTask.CompletedTask;
    }
    internal async Task InstallAsync(string result, Dictionary<string,string> hashes)
    {
        lock (_changes)
        {
            _closed = true;
            if (_changes.Values.Any(s => s is { IsClosed: false })) throw new InvalidDataException("The provider left a group writer open.");
            if (!_allowed.SetEquals(_changes.Keys)) throw new InvalidDataException("The provider omitted a planned group output.");
        }
        int index = 0;
        foreach (var (relativePath, writer) in _changes)
        {
            token.ThrowIfCancellationRequested();
            string target = ArtifactPathRules.ResolveUnderRoot(result, relativePath);
            var source = Path.Combine(scratch, (index++).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (writer is null)
            {
                if (hashes.Remove(relativePath)) owner.RemoveFile(target);
            }
            else
            {
                await using (var reader = File.OpenRead(source))
                    hashes[relativePath] = Convert.ToHexString(await SHA256.HashDataAsync(reader, token).ConfigureAwait(false));
                owner.InstallFile(source, target);
            }
        }
    }
    public void Dispose()
    {
        lock (_changes) { _closed = true; foreach (var writer in _changes.Values) writer?.Dispose(); }
    }
}
