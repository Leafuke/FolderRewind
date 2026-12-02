using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using System.Security.Cryptography;
using System.Text.Json;

namespace FolderRewind.History.Retention;

public sealed record HistoryNativeRetentionWitness(VersionId VersionId, RepresentationId RepresentationId,
    Guid ArtifactRoot, string RegisteredPath, string ClosureDigest);

// The ledger may acquire unrelated objects between attempts. Bind only the immutable facts for
// this root, and hold the current ledger and its files through verification and reclamation.
internal sealed class NativeRetentionReadSet : IDisposable
{
    private readonly Dictionary<string, ArtifactLedgerDocument> _ledgers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileStream> _streams = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _expectedStorageHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HistoryRewriteFileWitness> _digests = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IDisposable> _guards = [];

    internal async Task<HistoryRewriteFileWitness?> DigestAsync(string path, CancellationToken token)
    {
        if (!_streams.TryGetValue(path, out var input)) return null;
        if (_digests.TryGetValue(path, out var cached)) return cached;
        var witness = new HistoryRewriteFileWitness(path, input.Length, await HistoryMaintenanceExecution.HashAsync(input, token).ConfigureAwait(false));
        if (_expectedStorageHashes.TryGetValue(path, out var expected) && !StringComparer.OrdinalIgnoreCase.Equals(expected, witness.StorageSha256))
            throw new InvalidDataException("Native payload differs from its ledger digest.");
        _digests.Add(path, witness);
        return witness;
    }

    internal bool Protects(HistoryRewriteFileWitness witness)
        => _digests.TryGetValue(witness.Path, out var existing) && existing == witness;

    internal async Task<HistoryNativeRetentionWitness> BindAsync(VersionRepresentation representation,
        HistoryConfigId config, SourceId source, string registeredPath, ISet<string> files, CancellationToken token)
    {
        if (!NativePluginArtifactBackend.IsSupported(representation)
            || !Guid.TryParse(representation.RepresentationSpecificMetadata.GetValueOrDefault("artifactRootId"), out var id))
            throw new InvalidDataException("The retained Native representation has no supported root.");
        var rootDirectory = Path.GetDirectoryName(registeredPath);
        var artifacts = Path.GetDirectoryName(rootDirectory);
        var store = Path.GetDirectoryName(artifacts);
        if (store is null || !Path.IsPathFullyQualified(store)
            || !string.Equals(registeredPath, Path.Combine(store, "artifacts", id.ToString("N"), "payload.7z"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Native registration does not identify the canonical root payload.");
        if (!_ledgers.TryGetValue(store, out var ledger))
        {
            var ledgerFile = Hold(Path.Combine(store, ".folderrewind", "artifact-ledger.v2.json"));
            ledger = await FileArtifactLedgerStore.ReadExistingAsync(ledgerFile, token).ConfigureAwait(false);
            _ledgers.Add(store, ledger);
        }
        var closure = NativeArtifactClosureLimits.Validate(ledger, new ArtifactId(id));
        var nodes = ledger.Artifacts.Where(n => closure.Reachable.Contains(n.ArtifactId)).OrderBy(n => n.ArtifactId.Value).ToArray();
        foreach (var node in nodes)
        {
            token.ThrowIfCancellationRequested();
            if (!config.Matches(node.ConfigId) || node.FolderId != source.Value
                || node.ContentRelativePath != "artifacts/" + node.ArtifactId.Value.ToString("N")
                || node.LocalAvailability != ArtifactAvailability.Available
                || File.Exists(Path.Combine(store, "integrity", node.ArtifactId.Value.ToString("N") + ".json")))
                throw new InvalidDataException("The retained Native dependency has changed ownership or availability.");
            if (node.ArtifactId.Value == id && !StringComparer.OrdinalIgnoreCase.Equals(
                node.StorageSha256, representation.RepresentationSpecificMetadata.GetValueOrDefault("storageSha256")))
                throw new InvalidDataException("Native root storage hash differs from the committed representation.");
            var directory = Path.Combine(store, "artifacts", node.ArtifactId.Value.ToString("N"));
            _expectedStorageHashes[Path.Combine(directory, "payload.7z")] = node.StorageSha256;
            foreach (var name in new[] { "payload.7z", "envelope.json" })
            {
                var path = Path.GetFullPath(Path.Combine(directory, name));
                Hold(path);
                files.Add(path);
            }
        }
        // Persist a projection of immutable restore facts. Upload status and unrelated ledger revisions may change.
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(nodes.Select(n => new
        {
            n.ArtifactId, n.Format, n.FormatVersion, n.RestoreStrategyId, n.ConfigId, n.FolderId,
            n.LogicalSha256, n.LogicalSize, n.StorageSha256, n.StorageSize, n.Completeness,
            n.CoreCaptureMode, n.Dependencies, n.LogicalEntryCount
        })));
        return new(representation.VersionId, representation.RepresentationId, id, registeredPath, Convert.ToHexString(digest));
    }

    private FileStream Hold(string path)
    {
        if (_streams.TryGetValue(path, out var existing)) return existing;
        if (_directories.Add(Path.GetDirectoryName(path)!)) _guards.Add(new WindowsDirectoryReadLease(path));
        var stream = WindowsDirectoryReadLease.OpenPayload(path);
        _guards.Add(stream);
        _streams.Add(path, stream);
        return stream;
    }

    public void Dispose()
    {
        for (int i = _guards.Count - 1; i >= 0; i--) _guards[i].Dispose();
        _guards.Clear();
        _streams.Clear();
        _ledgers.Clear();
        _directories.Clear();
        _digests.Clear();
        _expectedStorageHashes.Clear();
    }
}
