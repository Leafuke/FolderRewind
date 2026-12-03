using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Cloud;

public sealed class HistoryCloudPublicationService(HistoryRuntime history, IHistoryMetadataTransport transport,
    bool independentOfWorkingDirectory = false)
{
    public async Task<HistoryCloudPublicationAnchor?> RequireExistingAsync(CloudJobTarget target, CancellationToken token = default)
    {
        var canonical = RequireTargetIdentity(target);
        var descriptor = await transport.ReadDescriptorAsync(history.ConfigId, token).ConfigureAwait(false);
        RequireDescriptor(descriptor, canonical);
        var (recorded, anchor) = await ReadKnownTargetAsync(target, token).ConfigureAwait(false);
        if (anchor is not null)
        {
            await VerifyAnchorAsync(anchor, token).ConfigureAwait(false);
            if (recorded?.Anchor is null) await RecordAsync(target, anchor, token).ConfigureAwait(false);
            return anchor;
        }

        var observed = await ObserveAnchorAsync(token).ConfigureAwait(false);
        if (observed is not null) await RecordAsync(target, observed, token).ConfigureAwait(false);
        else if (recorded is null) throw new InvalidDataException("[cloud.publication-initialization-required] Empty cloud history needs explicit initialization.");
        return observed;
    }

    // Inspection may verify an existing repository, but must never create a remote descriptor.
    internal async Task<bool> NeedsInitializationAsync(CloudJobTarget target,
        Func<CancellationToken, Task<IReadOnlyList<PackId>>> listPacksAllowMissing, CancellationToken token)
    {
        var canonical = RequireTargetIdentity(target);
        var descriptor = await transport.ReadDescriptorAsync(history.ConfigId, token).ConfigureAwait(false);
        var (recorded, anchor) = await ReadKnownTargetAsync(target, token).ConfigureAwait(false);
        if (descriptor is not null) RequireDescriptor(descriptor, canonical);
        if (descriptor is null && (recorded is not null || anchor is not null))
            throw new InvalidDataException("[cloud.publication-descriptor-missing] Previously known repository is missing.");
        if (descriptor is null || recorded is null && anchor is null)
        {
            var packs = await listPacksAllowMissing(token).ConfigureAwait(false);
            if (packs.Count == 0) return descriptor is null;
            if (descriptor is null) throw new InvalidDataException("[cloud.publication-descriptor-missing] Nonempty history has lost its descriptor.");
        }
        await RequireExistingAsync(target, token).ConfigureAwait(false);
        return false;
    }

    // 仅显式初始化入口可创建描述符。曾见过的仓丢失时要求恢复原仓。
    public Task InitializeAsync(CloudJobTarget target,
        Func<CancellationToken, Task<IReadOnlyList<PackId>>> listPacksAllowMissing, CancellationToken token = default)
        => PrepareConfirmedAsync(target, listPacksAllowMissing, allowCreate: true, token);

    internal async Task PrepareConfirmedAsync(CloudJobTarget target,
        Func<CancellationToken, Task<IReadOnlyList<PackId>>> listPacksAllowMissing, bool allowCreate, CancellationToken token)
    {
        var canonical = RequireTargetIdentity(target);
        var (recorded, anchor) = await ReadKnownTargetAsync(target, token).ConfigureAwait(false);
        var descriptor = await transport.ReadDescriptorAsync(history.ConfigId, token).ConfigureAwait(false);
        if (descriptor is not null)
        {
            RequireDescriptor(descriptor, canonical);
            if (anchor is not null)
            {
                await VerifyAnchorAsync(anchor, token).ConfigureAwait(false);
                await RecordAsync(target, anchor, token).ConfigureAwait(false);
                return;
            }
            await RecordAsync(target, await ObserveAnchorAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);
            return;
        }
        if (!allowCreate || recorded is not null || anchor is not null || (await listPacksAllowMissing(token).ConfigureAwait(false)).Count != 0)
            throw new InvalidDataException("[cloud.publication-descriptor-missing] Previously known or nonempty cloud history has lost its descriptor.");
        await transport.CreateDescriptorOnceAsync(history.ConfigId, canonical, token).ConfigureAwait(false);
        RequireDescriptor(await transport.ReadDescriptorAsync(history.ConfigId, token).ConfigureAwait(false), canonical);
        await RecordAsync(target, null, token).ConfigureAwait(false);
    }

    public async Task VerifyPublishedAsync(CloudJobTarget target, PackId publishedPack,
        IReadOnlyList<HistoryCloudItemResult> closure, CancellationToken token = default)
    {
        await RequireExistingAsync(target, token).ConfigureAwait(false);
        var published = await history.Repository.ReadAllPacksAsync(token).ConfigureAwait(false);
        var jobPack = published.SingleOrDefault(pack => pack.Pack.PackId == publishedPack)
            ?? throw new InvalidDataException("[cloud.publication-pack-mismatch] The local publication Pack is missing.");
        var pending = new Stack<HistoryObjectKey>(jobPack.Pack.Objects.Select(value => value.Key));
        foreach (var item in closure)
        {
            if (item.ReplicaId is not { } replica)
                throw new InvalidDataException("[cloud.publication-pack-mismatch] A required representation or replica is missing.");
            pending.Push(new(HistoryObjectKinds.VersionRepresentation, item.RepresentationId.ToString()));
            await AddReplicaFactsAsync(pending, replica, token).ConfigureAwait(false);
        }
        await VerifyMetadataClosureAsync(published, pending, publishedPack, token).ConfigureAwait(false);
    }

    internal async Task VerifyRetrievableMetadataAsync(IEnumerable<ReplicaId> replicaIds, CancellationToken token)
    {
        RequireDescriptor(await transport.ReadDescriptorAsync(history.ConfigId, token).ConfigureAwait(false),
            HistoryRepositoryDescriptor.Create(history.ConfigId).ToCanonicalBytes());
        var pending = new Stack<HistoryObjectKey>();
        foreach (var replica in replicaIds.Distinct())
            await AddReplicaFactsAsync(pending, replica, token).ConfigureAwait(false);
        await VerifyMetadataClosureAsync(await history.Repository.ReadAllPacksAsync(token).ConfigureAwait(false), pending, null, token).ConfigureAwait(false);
    }

    private async Task AddReplicaFactsAsync(Stack<HistoryObjectKey> pending, ReplicaId replica, CancellationToken token)
    {
        pending.Push(new(HistoryObjectKinds.StorageReplica, replica.ToString()));
        var updates = await history.Query.GetReplicaLifecycleUpdatesAsync(replica, token).ConfigureAwait(false);
        if (!HistoryCloudReplicaValidity.IsActive(updates))
            throw new InvalidDataException("[cloud.publication-pack-mismatch] A required cloud replica is no longer active.");
        foreach (var update in updates)
            pending.Push(new(HistoryObjectKinds.ReplicaLifecycleUpdate, update.UpdateId.ToString()));
    }

    private async Task VerifyMetadataClosureAsync(IReadOnlyList<HistoryPackReadResult> published, Stack<HistoryObjectKey> pending,
        PackId? publishedPack, CancellationToken token)
    {
        var objects = HistoryRepositoryValidator.BuildObjectMap(published);
        var codec = new HistoryPackCodec();
        var required = new HashSet<HistoryObjectKey>();
        while (pending.TryPop(out var key))
        {
            token.ThrowIfCancellationRequested();
            if (!required.Add(key)) continue;
            if (!objects.TryGetValue(key, out var value))
                throw new InvalidDataException("[cloud.publication-pack-mismatch] A required history object is missing.");
            if (HistoryObjectKinds.IsKnown(value.Kind))
                foreach (var reference in PublicationReferences(codec.DeserializeKnown(value))) pending.Push(reference);
        }
        await VerifyRemotePackBytesAsync(published.Where(pack => pack.Pack.PackId == publishedPack
            || pack.Pack.Objects.Any(value => required.Contains(value.Key))), token).ConfigureAwait(false);
    }

    private static IEnumerable<HistoryObjectKey> PublicationReferences(object value)
    {
        switch (value)
        {
            case BackupRun run:
                foreach (var result in run.SourceResults)
                {
                    if (result.VersionId is { } versionId) yield return new(HistoryObjectKinds.SourceVersion, versionId.ToString());
                    if (result.CheckpointId is { } checkpointId) yield return new(HistoryObjectKinds.SourceCheckpoint, checkpointId.ToString());
                    if (result.BranchUpdateId is { } updateId) yield return new(HistoryObjectKinds.BranchUpdate, updateId.ToString());
                }
                break;
            case SourceVersion version:
                foreach (var parent in version.ParentVersionIds) yield return new(HistoryObjectKinds.SourceVersion, parent.ToString());
                break;
            case SourceCheckpoint checkpoint:
                yield return new(HistoryObjectKinds.SourceVersion, checkpoint.VersionId.ToString());
                foreach (var parent in checkpoint.ParentCheckpointIds) yield return new(HistoryObjectKinds.SourceCheckpoint, parent.ToString());
                break;
            case BranchUpdate branch:
                if (branch.TargetCheckpointId is { } target) yield return new(HistoryObjectKinds.SourceCheckpoint, target.ToString());
                foreach (var parent in branch.ParentUpdateIds) yield return new(HistoryObjectKinds.BranchUpdate, parent.ToString());
                if (branch.MergeProvenance is { } merge)
                {
                    yield return new(HistoryObjectKinds.BranchUpdate, merge.OursUpdateId.ToString());
                    yield return new(HistoryObjectKinds.BranchUpdate, merge.TheirsUpdateId.ToString());
                    if (merge.BaseCheckpointId is { } baseline) yield return new(HistoryObjectKinds.SourceCheckpoint, baseline.ToString());
                }
                break;
            case VersionRepresentation representation:
                yield return new(HistoryObjectKinds.SourceVersion, representation.VersionId.ToString());
                foreach (var dependency in representation.DependencyRepresentationIds)
                    yield return new(HistoryObjectKinds.VersionRepresentation, dependency.ToString());
                break;
            case StorageReplica replica:
                yield return new(HistoryObjectKinds.VersionRepresentation, replica.RepresentationId.ToString());
                break;
            case ReplicaLifecycleUpdate lifecycle:
                yield return new(HistoryObjectKinds.StorageReplica, lifecycle.ReplicaId.ToString());
                foreach (var parent in lifecycle.ParentUpdateIds) yield return new(HistoryObjectKinds.ReplicaLifecycleUpdate, parent.ToString());
                break;
        }
    }

    public async Task VerifyCatalogAsync(CloudJobTarget target, IReadOnlyList<HistoryPackReadResult> confirmed, CancellationToken token = default)
    {
        await RequireExistingAsync(target, token).ConfigureAwait(false);
        await VerifyRemotePackBytesAsync(confirmed, token).ConfigureAwait(false);
    }

    private async Task VerifyRemotePackBytesAsync(IEnumerable<HistoryPackReadResult> required, CancellationToken token)
    {
        foreach (var pack in required)
        {
            try
            {
                var remote = await transport.DownloadPackAsync(history.ConfigId, pack.Pack.PackId, token).ConfigureAwait(false);
                if (!remote.AsSpan().SequenceEqual(pack.OriginalBytes))
                    throw new InvalidDataException("[cloud.publication-pack-mismatch] Published metadata Pack contents differ.");
            }
            catch (FileNotFoundException error)
            { throw new InvalidDataException("[cloud.publication-pack-mismatch] A required published metadata Pack is missing.", error); }
        }
    }

    private byte[] RequireTargetIdentity(CloudJobTarget target)
    {
        var canonical = HistoryRepositoryDescriptor.Create(history.ConfigId).ToCanonicalBytes();
        if (target.ConfigId != history.ConfigId.Value || target.DescriptorSha256 != Convert.ToHexString(SHA256.HashData(canonical)))
            throw new InvalidDataException("[cloud.target-changed] Publication target identity differs.");
        return canonical;
    }

    private static void RequireDescriptor(byte[]? descriptor, byte[] canonical)
    {
        if (descriptor is null) throw new InvalidDataException("[cloud.publication-descriptor-missing] Remote history descriptor is missing.");
        if (!descriptor.AsSpan().SequenceEqual(canonical))
            throw new InvalidDataException("[cloud.history-conflict] Remote history descriptor differs from the frozen identity.");
    }

    private async Task<(HistoryCloudPublicationTarget? Recorded, HistoryCloudPublicationAnchor? Anchor)> ReadKnownTargetAsync(
        CloudJobTarget target, CancellationToken token)
    {
        var journal = history.CloudJobs.Read();
        var identity = target.PublicationRepositoryIdentity(independentOfWorkingDirectory);
        var recorded = journal.PublicationTargets.SingleOrDefault(item => item.Target.PublicationRepositoryIdentity(independentOfWorkingDirectory) == identity);
        if (recorded?.Anchor is not null) return (recorded, recorded.Anchor);
        var previous = journal.Jobs.FirstOrDefault(job => job.Phase == CloudJobPhase.Succeeded && job.Target.PublicationRepositoryIdentity(independentOfWorkingDirectory) == identity);
        if (previous is null) return (recorded, null);
        return (recorded, await LocalAnchorAsync(previous.PackId, token).ConfigureAwait(false));
    }

    private async Task<HistoryCloudPublicationAnchor?> ObserveAnchorAsync(CancellationToken token)
    {
        var candidates = await transport.ListPacksAsync(history.ConfigId, token).ConfigureAwait(false);
        if (candidates.Count == 0) return null;
        var pulled = await new HistoryMetadataSyncService(history, transport).PullAsync(token).ConfigureAwait(false);
        if (!pulled.Succeeded)
            throw new InvalidDataException("[cloud.metadata-sync-failed] " + pulled.Diagnostic);
        var anchor = await LocalAnchorAsync(candidates.OrderBy(id => id.Value).First(), token).ConfigureAwait(false);
        await VerifyAnchorAsync(anchor, token).ConfigureAwait(false);
        return anchor;
    }

    private async Task<HistoryCloudPublicationAnchor> LocalAnchorAsync(PackId id, CancellationToken token)
    {
        var path = history.Repository.Paths.GetPackPath(id);
        if (!File.Exists(path)) throw new InvalidDataException("[cloud.publication-anchor-missing] Known history Pack is missing from local evidence.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        return new(id, Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)));
    }

    private async Task VerifyAnchorAsync(HistoryCloudPublicationAnchor anchor, CancellationToken token)
    {
        byte[] bytes;
        try { bytes = await transport.DownloadPackAsync(history.ConfigId, anchor.PackId, token).ConfigureAwait(false); }
        catch (FileNotFoundException error)
        { throw new InvalidDataException("[cloud.publication-anchor-missing] The known remote Pack is missing.", error); }
        if (Convert.ToHexString(SHA256.HashData(bytes)) != anchor.Sha256)
            throw new InvalidDataException("[cloud.publication-anchor-changed] The known remote Pack digest differs.");
    }

    private async Task RecordAsync(CloudJobTarget target, HistoryCloudPublicationAnchor? anchor, CancellationToken token)
    {
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        history.CloudJobs.RecordPublicationTarget(target, anchor, independentOfWorkingDirectory);
    }
}
