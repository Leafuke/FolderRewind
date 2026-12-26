using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Cloud;

public enum HistoryCloudItemState { Uploaded, Reused, Failed }
public sealed record HistoryCloudItemResult(RepresentationId RepresentationId, HistoryCloudItemState State, string Diagnostic)
{
    public ReplicaId? ReplicaId { get; init; }
    public HistoryReplicaCheckKind? RemoteCheck { get; init; }
}
public sealed record HistoryCloudBackupResult(IReadOnlyList<HistoryCloudItemResult> Items, IReadOnlyList<RepresentationId> Missing,
    HistoryMetadataSyncResult? Metadata, bool Canceled, DateTimeOffset ObservedAtUtc)
{
    public bool MetadataOnly { get; init; }
    public bool Complete => !Canceled && (MetadataOnly || Items.Count != 0) && Missing.Count == 0
        && Items.All(i => i.State != HistoryCloudItemState.Failed) && Metadata?.Succeeded == true;
}

public sealed class HistoryCloudBackupService(HistoryRuntime history, IHistoryReplicaTransport transport,
    Func<CancellationToken, Task<HistoryMetadataSyncResult>> syncMetadata)
{
    public async Task<HistoryCloudBackupResult> UploadClosureAsync(IReadOnlyList<RepresentationId> selected,
        Func<RepresentationId, CancellationToken, Task<string?>> localPath, CancellationToken token = default,
        Func<RepresentationId, ReplicaId>? replicaIntent = null,
        Func<HistoryReplicaManifest, CancellationToken, Task>? persistIntent = null,
        HistoryReplicaPayloadProtocol? payloads = null)
    {
        payloads ??= new(localPath);
        var graph = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(r => r.RepresentationId);
        var visited = new HashSet<RepresentationId>(); var visiting = new HashSet<RepresentationId>();
        var closure = new List<RepresentationId>(); var missing = new List<RepresentationId>();
        void Visit(RepresentationId id)
        {
            if (visited.Contains(id)) return;
            if (!visiting.Add(id) || visiting.Count + visited.Count > 1000) throw new InvalidDataException("Representation closure is cyclic or exceeds its bound.");
            if (!graph.TryGetValue(id, out var representation)) missing.Add(id);
            else { foreach (var dependency in representation.DependencyRepresentationIds) Visit(dependency); closure.Add(id); }
            visiting.Remove(id); visited.Add(id);
        }
        foreach (var id in selected) Visit(id);
        var results = new List<HistoryCloudItemResult>();
        if (missing.Count != 0) return new(results, missing, null, false, DateTimeOffset.UtcNow);
        var service = new HistoryReplicaSyncService(history, transport, syncMetadata);
        try
        {
            foreach (var id in closure)
            {
                token.ThrowIfCancellationRequested();
                bool reused = false;
                foreach (var replica in (await history.Query.GetStorageReplicasAsync(id, token).ConfigureAwait(false)).Where(r => r.ProviderKind == ReplicaProviderKind.Cloud))
                {
                    var updates = await history.Query.GetReplicaLifecycleUpdatesAsync(replica.ReplicaId, token).ConfigureAwait(false);
                    if (!HistoryCloudReplicaValidity.IsActive(updates)) continue;
                    var manifest = await transport.ReadManifestAsync(replica.ReplicaId, token).ConfigureAwait(false);
                    var expected = ExpectedManifest(graph[id], replica);
                    if (manifest is null || !HistoryCloudReplicaValidity.Matches(manifest, expected)) continue;
                    if (await payloads.CheckReuseAsync(graph[id], manifest, transport, token).ConfigureAwait(false) is { Success: true } check)
                    {
                        results.Add(new(id, HistoryCloudItemState.Reused, "")
                        { ReplicaId = manifest.ReplicaId, RemoteCheck = check.Kind });
                        reused = true;
                        break;
                    }
                }
                if (reused) continue;
                var replicaId = replicaIntent?.Invoke(id) ?? ReplicaId.New();
                using var payload = await payloads.PrepareAsync(graph[id], replicaId, token).ConfigureAwait(false);
                if (payload is null) { missing.Add(id); results.Add(new(id, HistoryCloudItemState.Failed, "Local payload is missing.")); break; }
                var uploaded = await service.UploadAsync(id, payload.Path, artifactRootId: HistoryCloudReplicaValidity.ArtifactRoot(graph[id]),
                    cancellationToken: token, stableReplicaId: replicaId, persistIntent: persistIntent,
                    publishPayloadDependencies: payload.PublishAsync).ConfigureAwait(false);
                if (uploaded.Status == HistoryReplicaOperationStatus.Succeeded) await payload.CompleteAsync(token).ConfigureAwait(false);
                results.Add(new(id, uploaded.Status == HistoryReplicaOperationStatus.Succeeded ? HistoryCloudItemState.Uploaded
                    : HistoryCloudItemState.Failed, uploaded.Diagnostic)
                {
                    ReplicaId = replicaId,
                    // Native 描述符散列不等于已核对全部 Native 对象的摘要。
                    RemoteCheck = uploaded.Status != HistoryReplicaOperationStatus.Succeeded ? null
                        : graph[id].Kind == RepresentationKind.PluginArtifact ? HistoryReplicaCheckKind.Existence : uploaded.RemoteCheck
                });
                if (uploaded.Status != HistoryReplicaOperationStatus.Succeeded) { missing.Add(id); break; }
            }
            missing.AddRange(closure.Where(id => !results.Any(r => r.RepresentationId == id)));
            var metadata = missing.Count == 0 ? await syncMetadata(token).ConfigureAwait(false) : null;
            if (metadata?.Succeeded == true)
                for (var index = 0; index < results.Count; index++)
                {
                    var item = results[index];
                    var evidence = await VerifyPublishedReplicaAsync(graph[item.RepresentationId], item, payloads, token).ConfigureAwait(false);
                    results[index] = evidence;
                    if (evidence.State == HistoryCloudItemState.Failed) missing.Add(item.RepresentationId);
                }
            return new(results, missing.Distinct().ToArray(), metadata, false, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return new(results, closure.Where(id => !results.Any(r => r.RepresentationId == id && r.State != HistoryCloudItemState.Failed)).ToArray(), null, true, DateTimeOffset.UtcNow); }
    }

    private async Task<HistoryCloudItemResult> VerifyPublishedReplicaAsync(VersionRepresentation representation, HistoryCloudItemResult item,
        HistoryReplicaPayloadProtocol payloads, CancellationToken token)
    {
        var replica = (await history.Query.GetStorageReplicasAsync(item.RepresentationId, token).ConfigureAwait(false))
            .SingleOrDefault(value => value.ReplicaId == item.ReplicaId);
        if (replica is null) return Failed("[cloud.manifest-invalid] The published cloud replica is missing from history.");
        var expected = ExpectedManifest(representation, replica);
        var observed = await transport.ReadManifestAsync(replica.ReplicaId, token).ConfigureAwait(false);
        if (observed is null || !HistoryCloudReplicaValidity.Matches(observed, expected))
            return Failed("[cloud.manifest-invalid] The published cloud manifest no longer matches history.");
        var verified = await payloads.CheckReuseAsync(representation, observed, transport, token).ConfigureAwait(false);
        return verified is { Success: true } ? item with { RemoteCheck = verified.Kind }
            : Failed("[cloud.payload-check-failed] The published payload or a dependency can no longer be verified. " + verified?.Diagnostic);

        HistoryCloudItemResult Failed(string diagnostic)
            => item with { State = HistoryCloudItemState.Failed, RemoteCheck = null, Diagnostic = diagnostic };
    }

    private static HistoryReplicaManifest ExpectedManifest(VersionRepresentation representation, StorageReplica replica)
        => new(representation.RepresentationId, replica.ReplicaId, HistoryCloudReplicaValidity.ArtifactRoot(representation),
            replica.ObjectKey, replica.ExpectedSize ?? -1, replica.ExpectedStorageSha256 ?? "");
}
