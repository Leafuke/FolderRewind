using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Cloud;

internal sealed record HistoryOfflineCacheRelease(int Removed, long Bytes, int Retained);

internal sealed class HistoryManagedOfflineCache(HistoryRuntime history, IHistoryReplicaTransport transport,
    Func<NativeArtifactStore> nativeStore, string? nativeConfigId = null)
{
    private readonly HistoryReplicaSyncService _replicas = new(history, transport,
        _ => throw new InvalidOperationException("Device offline retrieval never publishes metadata."));
    private string ArchiveRoot => Path.Combine(history.Repository.Paths.LocalStateRoot, "offline-archives");

    internal static async Task<bool> VerifyNativeStorageAsync(NativeArtifactStore store, VersionRepresentation representation,
        string path, bool verifyHash, CancellationToken token)
    {
        if (!NativePluginArtifactBackend.IsSupported(representation) || HistoryCloudReplicaValidity.ArtifactRoot(representation) is not { } value)
            return false;
        try
        {
            var ledger = await store.Ledger.LoadAsync(token).ConfigureAwait(false);
            var root = new FolderRewind.Plugin.Abstractions.ArtifactId(value);
            var nodes = ledger.Artifacts.ToDictionary(node => node.ArtifactId);
            if (!nodes.TryGetValue(root, out var selected) || !StringComparer.OrdinalIgnoreCase.Equals(path, store.PayloadPath(selected))
                || !StringComparer.OrdinalIgnoreCase.Equals(selected.StorageSha256,
                    representation.RepresentationSpecificMetadata.GetValueOrDefault("storageSha256"))) return false;
            foreach (var id in NativeArtifactClosureLimits.Validate(ledger, root).TopologicallySorted)
            {
                var node = nodes[id];
                var payload = store.ExistingPayloadPath(node);
                if (payload is null || new FileInfo(payload).Length != node.StorageSize) return false;
                var envelopePath = Path.Combine(Path.GetDirectoryName(payload)!, "envelope.json");
                DirectoryPathBoundary.RequireUnlinkedPath(envelopePath, store.Root);
                if (ArtifactMetadataFile.ReadJson<NativeEnvelope>(envelopePath, 4096) is not { Version: 1 }) return false;
                if (verifyHash && !StringComparer.OrdinalIgnoreCase.Equals(node.StorageSha256,
                    (await HistoryReplicaRecoveryService.ReadFileFactsAsync(payload, token).ConfigureAwait(false)).Hash)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return false; }
    }

    internal async Task DownloadAsync(SourceId sourceId, VersionRepresentation representation, CancellationToken token)
    {
        string? failure = null;
        foreach (var manifest in await ActiveManifestsAsync(representation, token).ConfigureAwait(false))
        {
            HistoryReplicaOperationResult result;
            if (representation.Kind == RepresentationKind.PluginArtifact)
            {
                result = await new NativeArtifactReplicaService(nativeStore(), _replicas)
                    .DownloadAsync(representation, manifest, nativeConfigId ?? history.ConfigId.Value, sourceId.Value, token, managedCache: true)
                    .ConfigureAwait(false);
            }
            else
            {
                await EnsureArchiveRootAsync(token).ConfigureAwait(false);
                using var root = BindArchiveRoot();
                var archiveId = manifest.ReplicaId.Value;
                var path = ArchivePath(archiveId);
                DirectoryPathBoundary.RequireUnlinkedPath(path, ArchiveRoot);
                result = await _replicas.DownloadAsync(manifest, path, token, recordOfflineCache: () =>
                    new LocalOfflineCacheOrigin(manifest.ReplicaId, manifest.Size, manifest.StorageSha256, archiveId)).ConfigureAwait(false);
            }
            if (result.Status == HistoryReplicaOperationStatus.Succeeded)
            {
                await history.RefreshLocalStateHealthAsync(CancellationToken.None).ConfigureAwait(false);
                history.ChangeFeed.Publish(history.ConfigId, HistoryChangeKind.LocalStateChanged);
                return;
            }
            failure = result.Diagnostic;
        }
        throw new IOException("[cloud.offline-payload-unavailable] " + (failure ?? "No active cloud replica matches this representation."));
    }

    internal async Task<HistoryOfflineCacheRelease> ReleaseUnprotectedAsync(
        Func<CancellationToken, Task<HistoryRetentionPlan>> evaluateProtection,
        Func<HistoryReplicaManifest, CancellationToken, Task<bool>> verifyArchiveContent,
        Func<string, long, string, CancellationToken, Task<bool>> verifyObjectContent,
        Action requireConnection, CancellationToken token)
    {
        int removed = 0, retained = 0;
        long bytes = 0;
        var proposed = (await RequireCatalogAsync(token).ConfigureAwait(false)).Entries;
        var graph = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
        foreach (var entry in proposed.Where(item => item.OfflineCache is not null))
        {
            token.ThrowIfCancellationRequested();
            var tag = entry.OfflineCache!;
            bool unregistered = false;
            try
            {
                if (!graph.TryGetValue(entry.RepresentationId, out var representation)
                    || (await history.Offline.ProtectedAsync(graph.Values.ToArray(), token).ConfigureAwait(false)).Contains(entry.RepresentationId))
                { retained++; continue; }

                await using var operation = await NativeHistoryConfigurationOperationGate.EnterHistoryAsync(history.ConfigId, token).ConfigureAwait(false);
                await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
                var current = await RequireCatalogAsync(token).ConfigureAwait(false);
                var registration = current.Entries.SingleOrDefault(candidate => candidate.LocalReplicaId == entry.LocalReplicaId);
                if (registration is null || registration.OfflineCache is not { } origin || registration != entry with { OfflineCache = origin }
                    || origin != tag with { NativeObjects = origin.NativeObjects } || !origin.NativeObjects.SequenceEqual(tag.NativeObjects))
                { retained++; continue; }
                var plan = await evaluateProtection(token).ConfigureAwait(false);
                var protectedIds = plan.ProtectedOperationRepresentations
                    .Concat(plan.ProtectedClosures.SelectMany(closure => closure.DependencyFirstRepresentationIds)).ToHashSet();
                var revealedGraph = await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
                var currentGraph = revealedGraph.ToDictionary(item => item.RepresentationId);
                protectedIds.UnionWith(history.MergeSessions.ProtectedRepresentations(revealedGraph));
                if (!plan.CanExecute || protectedIds.Contains(entry.RepresentationId)
                    || plan.ProtectedVersions.Any(version => version.VersionId == representation.VersionId)
                    || HistoryChainRewriteJournalStore.ProtectedWitnessPaths(history.Repository.Paths.LocalStateRoot).Contains(entry.Locator.AbsolutePath))
                { retained++; continue; }

                // A live remote verification authorizes this candidate only under the still-current target and local identity.
                requireConnection();
                IReadOnlySet<FolderRewind.Plugin.Abstractions.ArtifactId>? eligibleNative = null;
                if (tag.ArchiveId is { } archive)
                {
                    if (representation.Kind == RepresentationKind.PluginArtifact || tag.ArchiveFileIdentity is not { } ownership)
                    { retained++; continue; }
                    using var root = BindArchiveRoot();
                    var expected = ArchivePath(archive);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(expected, entry.Locator.AbsolutePath)) { retained++; continue; }
                    DirectoryPathBoundary.RequireUnlinkedPath(expected, ArchiveRoot);
                    var identity = new RestoreObjectIdentity(ownership.Volume, ownership.Low, ownership.High, false);
                    if (WindowsRestoreFileSystem.TryIdentity(expected) is { } currentIdentity)
                    {
                        if (currentIdentity != identity) { retained++; continue; }
                        await WindowsRestoreFileSystem.DeleteVerifiedFileAsync(expected, identity, tag.Size, tag.StorageSha256.ToUpperInvariant(),
                            HistoryMaintenanceExecution.HashAsync, RecheckOwnershipAsync, token).ConfigureAwait(false);
                        bytes = checked(bytes + tag.Size);
                    }
                    else if (Directory.Exists(expected)) { retained++; continue; }
                    else await RequireRetrievableAsync(token).ConfigureAwait(false);
                }
                else
                {
                    if (representation.Kind != RepresentationKind.PluginArtifact || !NativePluginArtifactBackend.IsSupported(representation))
                    { retained++; continue; }
                    var store = nativeStore();
                    var ledger = await store.Ledger.LoadAsync(token).ConfigureAwait(false);
                    var artifact = ledger.Artifacts.SingleOrDefault(item => item.ArtifactId.Value == HistoryCloudReplicaValidity.ArtifactRoot(representation));
                    if (artifact is null || !tag.NativeObjects.Contains(artifact.ArtifactId.Value)
                        || !await VerifyNativeStorageAsync(store, representation, entry.Locator.AbsolutePath, true, token).ConfigureAwait(false))
                    { retained++; continue; }
                    var imported = tag.NativeObjects.Select(id => new FolderRewind.Plugin.Abstractions.ArtifactId(id)).ToHashSet();
                    var reachable = NativeArtifactClosureLimits.Validate(ledger, artifact.ArtifactId).Reachable;
                    if (!imported.IsSubsetOf(reachable)) { retained++; continue; }
                    eligibleNative = imported;
                    using (await RecheckOwnershipAsync(token).ConfigureAwait(false)) { }
                }
                // The bytes and the catalog are two decisions. A stop after deleting an archive leaves a harmless missing
                // registration; a stop before Native GC leaves orphan bytes governed by the existing ledger.
                await history.LocalReplicaCatalogStore.SaveAsync(new(history.ConfigId, checked(current.CatalogRevision + 1),
                    current.Entries.Remove(registration)), current.CatalogRevision, CancellationToken.None).ConfigureAwait(false);
                unregistered = true;
                removed++;
                if (eligibleNative is not null)
                {
                    var collection = await NativeArtifactRetention.CollectRegisteredAsync(history, nativeStore(), CancellationToken.None,
                        eligible: eligibleNative).ConfigureAwait(false);
                    bytes = checked(bytes + collection.Sum(receipt => receipt.ReclaimedBytes));
                }
                history.ChangeFeed.Publish(history.ConfigId, HistoryChangeKind.LocalStateChanged);

                async Task<IDisposable> RecheckOwnershipAsync(CancellationToken cancellation)
                {
                    // Verify after waiting for local operation admission and reading the exact local file.
                    await RequireRetrievableAsync(cancellation).ConfigureAwait(false);
                    var held = await HistoryArchiveStorageOwnership.EnterReferenceMutationAsync(cancellation).ConfigureAwait(false);
                    try
                    {
                        requireConnection();
                        if (history.Repository.StorageOwnership is { } ownership)
                            using (await ownership.PinAsync(history.ConfigId, [entry.Locator.AbsolutePath], cancellation,
                                releasing: new HashSet<LocalReplicaId> { entry.LocalReplicaId }).ConfigureAwait(false)) { }
                        else if (current.Entries.Any(other => other.LocalReplicaId != entry.LocalReplicaId
                            && other.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
                            && WindowsRestoreFileSystem.TryIdentity(other.Locator.AbsolutePath) is { } alias
                            && alias == WindowsRestoreFileSystem.Identity(entry.Locator.AbsolutePath)))
                            throw new IOException("Another registration owns this local cache object.");
                        return held;
                    }
                    catch { held.Dispose(); throw; }
                }

                async Task RequireRetrievableAsync(CancellationToken cancellation)
                {
                    requireConnection();
                    if (!await CanRetrieveClosureAsync(representation, currentGraph, tag.ReplicaId, verifyArchiveContent, verifyObjectContent, cancellation).ConfigureAwait(false))
                        throw new IOException("The complete remote copy could not be verified for cache release.");
                    requireConnection();
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
            { if (!unregistered) retained++; }
        }
        return new(removed, bytes, retained);
    }

    internal async Task<bool> CanRetrieveClosureAsync(VersionRepresentation root, IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph,
        ReplicaId? selectedReplica, Func<HistoryReplicaManifest, CancellationToken, Task<bool>> verifyArchiveContent,
        Func<string, long, string, CancellationToken, Task<bool>> verifyObjectContent, CancellationToken token,
        IReadOnlyDictionary<RepresentationId, ReplicaId>? selectedClosureReplicas = null)
    {
        if (transport is not IHistoryMetadataTransport metadata) return false;
        var replicas = new List<ReplicaId>();
        foreach (var id in HistoryRetentionGraph.DependencyFirst(graph, [root.RepresentationId]))
        {
            var representation = graph[id];
            var selectedForItem = selectedClosureReplicas is not null && selectedClosureReplicas.TryGetValue(id, out var exact)
                ? exact : id == root.RepresentationId ? selectedReplica : null;
            bool proven = false;
            foreach (var expected in await ActiveManifestsAsync(representation, token).ConfigureAwait(false))
            {
                if (selectedForItem is { } replica && expected.ReplicaId != replica) continue;
                var actual = await transport.ReadManifestAsync(expected.ReplicaId, token).ConfigureAwait(false);
                if (actual is null || !HistoryCloudReplicaValidity.Matches(actual, expected)) continue;
                proven = representation.Kind == RepresentationKind.PluginArtifact
                    ? await VerifyNativeClosureAsync(representation, expected, verifyObjectContent, token).ConfigureAwait(false)
                    : await verifyArchiveContent(expected, token).ConfigureAwait(false);
                if (proven) { replicas.Add(expected.ReplicaId); break; }
            }
            if (!proven) return false;
        }
        await new HistoryCloudPublicationService(history, metadata).VerifyRetrievableMetadataAsync(replicas, token).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> VerifyNativeClosureAsync(VersionRepresentation representation, HistoryReplicaManifest manifest,
        Func<string, long, string, CancellationToken, Task<bool>> verifyObject, CancellationToken token)
    {
        if (!NativePluginArtifactBackend.IsSupported(representation) || manifest.ArtifactRootId is not { } root
            || manifest.Size is < 1 or > 16 * 1024 * 1024) return false;
        await using var temp = await OwnedArtifactTemporaryWorkspace.CreateAsync(Path.Combine(history.Repository.Paths.LocalStateRoot, "offline-verification"), token);
        var path = Path.Combine(temp.Root, "descriptor");
        await transport.DownloadAsync(manifest, path, token).ConfigureAwait(false);
        var facts = await HistoryReplicaRecoveryService.ReadFileFactsAsync(path, token).ConfigureAwait(false);
        if (facts.Size != manifest.Size || !StringComparer.OrdinalIgnoreCase.Equals(facts.Hash, manifest.StorageSha256)) return false;
        var descriptor = ArtifactMetadataFile.ReadJson<NativeArtifactObjectClosure>(path, 16 * 1024 * 1024);
        if (descriptor?.Objects?.SingleOrDefault(item => item?.Node?.ArtifactId.Value == root)?.Node is not { } node
            || !history.ConfigId.Matches(node.ConfigId)) return false;
        var version = await history.Query.GetVersionAsync(representation.VersionId, token).ConfigureAwait(false);
        if (version is null) return false;
        var closure = NativeArtifactStore.ValidateObjectClosure(descriptor, new(root),
            representation.RepresentationSpecificMetadata["storageSha256"], node.ConfigId, version.SourceId.Value);
        foreach (var item in closure.Objects.DistinctBy(value => NativeArtifactStore.CloudObjectKey(value.Node)))
            if (!await verifyObject(NativeArtifactStore.CloudObjectKey(item.Node), item.Node.StorageSize, item.Node.StorageSha256, token)
                    .ConfigureAwait(false)) return false;
        return true;
    }

    private async Task<IReadOnlyList<HistoryReplicaManifest>> ActiveManifestsAsync(VersionRepresentation representation, CancellationToken token)
    {
        var manifests = new List<HistoryReplicaManifest>();
        foreach (var replica in (await history.Query.GetStorageReplicasAsync(representation.RepresentationId, token).ConfigureAwait(false))
            .Where(value => value.ProviderKind == ReplicaProviderKind.Cloud && value.ExpectedSize is >= 0
                && value.ExpectedStorageSha256 is { Length: 64 } && value.ExpectedStorageSha256.All(Uri.IsHexDigit))
            .OrderBy(value => value.ReplicaId.Value))
        {
            if (replica.ObjectKey != HistoryRepositoryPaths.CreateReplicaObjectKey(replica.ReplicaId)
                || !HistoryCloudReplicaValidity.IsActive(await history.Query.GetReplicaLifecycleUpdatesAsync(replica.ReplicaId, token).ConfigureAwait(false)))
                continue;
            manifests.Add(new(representation.RepresentationId, replica.ReplicaId, HistoryCloudReplicaValidity.ArtifactRoot(representation),
                replica.ObjectKey, replica.ExpectedSize!.Value, replica.ExpectedStorageSha256!));
        }
        return manifests;
    }

    private string ArchivePath(Guid id) => Path.Combine(ArchiveRoot, id.ToString("N") + ".7z");

    private async Task EnsureArchiveRootAsync(CancellationToken token)
    {
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        if (!Directory.Exists(ArchiveRoot))
        {
            HostArtifactWorkspace.CreatePrivateDirectory(ArchiveRoot);
            AtomicFileService.Write(Path.Combine(ArchiveRoot, "owner"), stream =>
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes("offline-archives/v1\n" + history.ConfigId.Value));
            });
        }
        using var verified = BindArchiveRoot();
    }

    private DirectoryPathLease BindArchiveRoot()
    {
        DirectoryPathBoundary.RequireUnlinkedPath(ArchiveRoot, history.Repository.Paths.LocalStateRoot);
        var lease = new DirectoryPathLease(ArchiveRoot, allowNetwork: false);
        try
        {
            var owner = Path.Combine(ArchiveRoot, "owner");
            DirectoryPathBoundary.RequireUnlinkedPath(owner, ArchiveRoot);
            if (new FileInfo(owner).Length > 1024 || File.ReadAllText(owner) != "offline-archives/v1\n" + history.ConfigId.Value)
                throw new IOException("Managed archive cache ownership is unknown.");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<LocalReplicaCatalog> RequireCatalogAsync(CancellationToken token)
    {
        var load = await history.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false);
        return load.Status == DeviceLocalStateStatus.Valid ? load.Value!
            : throw new InvalidDataException("Recover the local replica catalog before releasing downloaded files.");
    }
}
