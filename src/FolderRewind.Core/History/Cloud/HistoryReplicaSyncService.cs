using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Index;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Cloud;

public sealed class HistoryReplicaSyncService
{
#if FOLDERREWIND_PROTOCOL_TESTS
    internal static Action<string>? TestFault;
#endif
    private readonly HistoryRuntime _history;
    private readonly IHistoryReplicaTransport _transport;
    public FolderRewind.Plugin.Runtime.Artifacts.INativeArtifactObjectTransport? ArtifactObjects
        => _transport as FolderRewind.Plugin.Runtime.Artifacts.INativeArtifactObjectTransport;
    private readonly Func<CancellationToken, Task<HistoryMetadataSyncResult>> _syncMetadata;
    private readonly HistoryPackCodec _codec = new();

    public HistoryReplicaSyncService(
        HistoryRuntime history,
        IHistoryReplicaTransport transport,
        Func<CancellationToken, Task<HistoryMetadataSyncResult>> syncMetadata)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _syncMetadata = syncMetadata ?? throw new ArgumentNullException(nameof(syncMetadata));
    }

    public async Task<HistoryReplicaOperationResult> UploadAsync(
        RepresentationId representationId,
        string localPath,
        Guid? artifactRootId = null,
        CancellationToken cancellationToken = default,
        ReplicaId? stableReplicaId = null,
        Func<HistoryReplicaManifest, CancellationToken, Task>? persistIntent = null,
        Func<CancellationToken, Task>? publishPayloadDependencies = null)
    {
        var replicaId = stableReplicaId ?? ReplicaId.New();
        try
        {
            if (await _history.Query.GetRepresentationAsync(representationId, cancellationToken).ConfigureAwait(false) is null)
                throw new InvalidOperationException("Representation does not exist.");
            await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            var expectedSize = source.Length;
            var expectedHash = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
            var intent = new HistoryReplicaManifest(representationId, replicaId, artifactRootId,
                HistoryRepositoryPaths.CreateReplicaObjectKey(replicaId), expectedSize, expectedHash);
            if (persistIntent is not null) await persistIntent(intent, cancellationToken).ConfigureAwait(false);
            if (publishPayloadDependencies is not null) await publishPayloadDependencies(cancellationToken).ConfigureAwait(false);
            await _transport.UploadAsync(replicaId, localPath, cancellationToken).ConfigureAwait(false);
            var verification = await _transport.VerifyRemoteAsync(intent, localPath, cancellationToken).ConfigureAwait(false);
            if (!verification.Success)
                throw new InvalidDataException("[cloud.payload-check-failed] " + verification.Diagnostic);
            var objectKey = HistoryRepositoryPaths.CreateReplicaObjectKey(replicaId);
            var manifest = new HistoryReplicaManifest(
                representationId, replicaId, artifactRootId, objectKey,
                expectedSize, expectedHash);
            try { await _transport.CommitManifestOnceAsync(manifest, cancellationToken).ConfigureAwait(false); }
            catch (IOException error)
            { throw new IOException("[cloud.manifest-write-failed] " + error.Message, error); }
            var remoteManifest = await _transport.ReadManifestAsync(replicaId, cancellationToken).ConfigureAwait(false);
            if (remoteManifest is null || !HistoryCloudReplicaValidity.Matches(remoteManifest, manifest))
                throw new InvalidDataException("[cloud.manifest-invalid] Remote manifest does not match the upload intent.");

            var replica = new StorageReplica(
                replicaId, representationId, ReplicaProviderKind.Cloud, objectKey,
                expectedSize, expectedHash, HistoryProvenance.Native("cloud-upload"));
            var active = new ReplicaLifecycleUpdate(
                ReplicaLifecycleUpdateId.New(), replicaId, [], ReplicaLifecycleState.Active,
                DateTimeOffset.UtcNow, "Remote payload check: " + verification.Kind + "; manifest verified.");
            var existing = (await _history.Query.GetStorageReplicasAsync(representationId, cancellationToken).ConfigureAwait(false))
                .SingleOrDefault(r => r.ReplicaId == replicaId);
            if (existing is null)
            {
                await CommitFactsAsync([replica, active], cancellationToken).ConfigureAwait(false);
            }
            else if (existing.ObjectKey != objectKey || existing.ExpectedSize != manifest.Size
                || !StringComparer.OrdinalIgnoreCase.Equals(existing.ExpectedStorageSha256, manifest.StorageSha256)
                || !HistoryCloudReplicaValidity.IsActive(await _history.Query.GetReplicaLifecycleUpdatesAsync(replicaId, cancellationToken).ConfigureAwait(false)))
                throw new InvalidDataException("[cloud.replica-lifecycle-conflict] Existing replica facts conflict with the upload intent.");
            var sync = await _syncMetadata(cancellationToken).ConfigureAwait(false);
            if (!sync.Succeeded)
                throw new InvalidOperationException("[cloud.metadata-sync-failed] Replica facts are durable locally. " + sync.Diagnostic);
            return new(HistoryReplicaOperationStatus.Succeeded, replicaId, string.Empty) { RemoteCheck = verification.Kind };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new(HistoryReplicaOperationStatus.Failed, replicaId, ex.Message);
        }
    }

    public async Task<HistoryReplicaOperationResult> DownloadAsync(
        HistoryReplicaManifest manifest,
        string finalLocalPath,
        CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<string>>? importVerifiedPayload = null,
        Func<LocalOfflineCacheOrigin>? recordOfflineCache = null)
    {
        var staging = finalLocalPath + ".download-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Fact 只是候选证据，下载前必须读取实际远端 Manifest；只读恢复不补写。
            var actual = await _transport.ReadManifestAsync(manifest.ReplicaId, cancellationToken).ConfigureAwait(false);
            if (actual is null || !HistoryCloudReplicaValidity.Matches(actual, manifest))
                throw new InvalidDataException("[cloud.manifest-invalid] Remote manifest is missing or conflicts with history.");
            var representation = await _history.Query.GetRepresentationAsync(manifest.RepresentationId, cancellationToken).ConfigureAwait(false);
            if (representation is null || HistoryCloudReplicaValidity.ArtifactRoot(representation) is { } root && root != actual.ArtifactRootId)
                throw new InvalidDataException("[cloud.manifest-invalid] Artifact root does not match history.");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(finalLocalPath))!);
            await _transport.DownloadAsync(manifest, staging, cancellationToken).ConfigureAwait(false);
            var installed = recordOfflineCache is not null && importVerifiedPayload is null
                ? WindowsRestoreFileSystem.Identity(staging) : null;
            var verification = VerifyLocal(staging, manifest);
            if (!verification.Success) throw new InvalidDataException(verification.Diagnostic);
            if (File.Exists(finalLocalPath))
            {
                if (!VerifyLocal(finalLocalPath, manifest).Success)
                    throw new IOException("Existing local realization differs; download will not overwrite it.");
                File.Delete(staging);
                installed = null;
            }
            else if (installed is not null)
                WindowsRestoreFileSystem.MoveOwnedNoReplace(staging, finalLocalPath, installed, expectedContentHash: verification.StorageSha256.ToUpperInvariant());
            else
            {
                File.Move(staging, finalLocalPath, false);
            }
            var registrationPath = importVerifiedPayload is null ? finalLocalPath
                : await importVerifiedPayload(finalLocalPath, cancellationToken).ConfigureAwait(false);
            await using var mutation = recordOfflineCache is null ? null
                : await _history.MutationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
            var origin = recordOfflineCache?.Invoke();
            if (origin?.ArchiveId is not null && installed is not null && WindowsRestoreFileSystem.TryIdentity(registrationPath) == installed)
                origin = origin with { ArchiveFileIdentity = new(installed.Volume, installed.Low, installed.High) };
            await RegisterLocalAsync(manifest.RepresentationId, registrationPath, origin, cancellationToken).ConfigureAwait(false);
            await _history.Index.UpsertObservationAsync(new HistoryReplicaObservation(
                manifest.ReplicaId.ToString(), ReplicaAvailabilityObservation.Available,
                ReplicaIntegrityObservation.Verified, DateTimeOffset.UtcNow, "Downloaded and verified."), cancellationToken)
                .ConfigureAwait(false);
            return new(HistoryReplicaOperationStatus.Succeeded, manifest.ReplicaId, string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new(HistoryReplicaOperationStatus.Failed, manifest.ReplicaId, ex.Message); }
        finally { try { if (File.Exists(staging)) File.Delete(staging); } catch { } }
    }

    private async Task CommitFactsAsync(IEnumerable<object> facts, CancellationToken cancellationToken)
    {
        await using var lease = await _history.MutationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        var objects = facts.Select(fact => _codec.CreateObject(fact)).ToArray();
        var pack = new HistoryCommitPack(PackId.New(), HistoryTransactionId.New(), DateTimeOffset.UtcNow, objects);
#if FOLDERREWIND_PROTOCOL_TESTS
        TestFault?.Invoke("CloudFacts:before");
#endif
        await _history.Repository.CommitAsync(pack, cancellationToken: cancellationToken).ConfigureAwait(false);
#if FOLDERREWIND_PROTOCOL_TESTS
        TestFault?.Invoke("CloudFacts:after");
#endif
        await _history.EnsureIndexCurrentAsync(cancellationToken).ConfigureAwait(false);
        _history.ChangeFeed.Publish(_history.ConfigId, HistoryChangeKind.TransactionCommitted, objects.Select(item => item.Id));
    }

    private async Task RegisterLocalAsync(
        RepresentationId representationId,
        string path,
        LocalOfflineCacheOrigin? offlineCache,
        CancellationToken cancellationToken)
    {
        var load = await _history.LocalReplicaCatalogStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (load.Status is DeviceLocalStateStatus.Corrupt or DeviceLocalStateStatus.Inaccessible)
            throw new DeviceLocalStateConflictException("Local Replica Catalog requires recovery.");
        var current = load.Value;
        if (current?.Entries.Any(item => item.RepresentationId == representationId
            && item.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
            && StringComparer.OrdinalIgnoreCase.Equals(item.Locator.AbsolutePath, Path.GetFullPath(path))) == true) return;
        var revision = current?.CatalogRevision ?? LocalReplicaCatalogStore.MissingRevision;
        var updated = new LocalReplicaCatalog(
            _history.ConfigId, checked(revision + 1),
            (current?.Entries ?? []).Append(new LocalReplicaCatalogEntry(
                representationId, LocalReplicaId.New(), LocalReplicaLocator.ControlledAbsolute(path), DateTimeOffset.UtcNow)
                { OfflineCache = offlineCache }));
        await _history.LocalReplicaCatalogStore.SaveAsync(updated, revision, cancellationToken).ConfigureAwait(false);
    }

    private static HistoryReplicaVerification VerifyLocal(string path, HistoryReplicaManifest manifest)
    {
        if (!File.Exists(path)) return new(false, 0, string.Empty, "Downloaded payload is missing.");
        var info = new FileInfo(path);
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return info.Length == manifest.Size && StringComparer.OrdinalIgnoreCase.Equals(hash, manifest.StorageSha256)
            ? new(true, info.Length, hash, string.Empty)
            : new(false, info.Length, hash, "Downloaded payload size or hash differs from manifest.");
    }
}
