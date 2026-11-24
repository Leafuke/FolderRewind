using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Merge;
using FolderRewind.History.Storage;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;

namespace FolderRewind.History.Cloud;

internal sealed record HistoryHandoffCandidate(HistoryHandoffReceipt Receipt, string ReceiptSha256, string HistorySha256,
    SourceCheckpoint Checkpoint, string BranchName, ImmutableArray<BranchUpdateId> CurrentTips,
    ImmutableArray<RepresentationId> Closure, long? EstimatedBytes)
{
    internal bool IsCurrent => CurrentTips.Length == 1 && CurrentTips[0] == Receipt.BranchUpdateId;

    internal bool Matches(HistoryHandoffCandidate fresh, bool compareTips)
        => ReceiptSha256 == fresh.ReceiptSha256 && HistorySha256 == fresh.HistorySha256
            && (!compareTips || CurrentTips.SequenceEqual(fresh.CurrentTips));
}

/// <summary>Projects validated, remote-only Pack facts. Local and cached branch tips are deliberately excluded.</summary>
internal sealed class HistoryHandoffRemoteGraph
{
    private readonly HistoryConfigId _config;
    private readonly IReadOnlyDictionary<HistoryObjectKey, HistoryPackObject> _objects;
    private readonly IReadOnlyDictionary<BranchUpdateId, BranchUpdate> _updates;
    private readonly IReadOnlyDictionary<CheckpointId, SourceCheckpoint> _checkpoints;
    private readonly IReadOnlyDictionary<VersionId, SourceVersion> _versions;
    private readonly IReadOnlyDictionary<RepresentationId, VersionRepresentation> _representations;
    private readonly IReadOnlyDictionary<BranchId, HistoryBranchState> _branches;
    private readonly ILookup<RepresentationId, StorageReplica> _replicas;
    private readonly HistoryExactCheckpointAdmission.EvaluationContext _admission;

    internal HistoryHandoffRemoteGraph(HistoryConfigId config, IEnumerable<HistoryPackReadResult> packs, CancellationToken token)
    {
        _config = config;
        var codec = new HistoryPackCodec();
        var complete = packs.ToArray();
        if (complete.Any(pack => pack.ContainsUnsupportedObjectSchema))
            throw new HistoryPackCompatibilityException("The remote History contains a newer object schema.");
        _objects = complete.SelectMany(pack => pack.Pack.Objects).Where(item => item.SchemaVersion == 1 && HistoryObjectKinds.IsKnown(item.Kind))
            .DistinctBy(item => item.Key).ToDictionary(item => item.Key);
        var facts = _objects.Values.Select(codec.DeserializeKnown).ToArray();
        _updates = facts.OfType<BranchUpdate>().ToDictionary(item => item.UpdateId);
        _checkpoints = facts.OfType<SourceCheckpoint>().ToDictionary(item => item.CheckpointId);
        _versions = facts.OfType<SourceVersion>().ToDictionary(item => item.VersionId);
        _representations = facts.OfType<VersionRepresentation>().ToDictionary(item => item.RepresentationId);
        _branches = HistoryBranchProjection.Build(_updates.Values).ToDictionary(item => item.BranchId);
        var lifecycle = facts.OfType<ReplicaLifecycleUpdate>().ToLookup(item => item.ReplicaId);
        _replicas = facts.OfType<StorageReplica>().Where(replica => replica.ProviderKind == ReplicaProviderKind.Cloud
            && replica.ExpectedStorageSha256 is not null && HistoryCloudReplicaValidity.IsActive(lifecycle[replica.ReplicaId]))
            .ToLookup(item => item.RepresentationId);
        _admission = new(_versions, _representations, token);
    }

    internal IEnumerable<BranchId> BranchesFor(SourceId source)
        => _branches.Values.Where(branch => branch.Tips.Any(tip => tip.SourceId == source)).Select(branch => branch.BranchId);

    internal HistoryHandoffCandidate? Resolve(HistoryHandoffReceipt receipt, string canonicalSha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (receipt.ConfigId != _config || !_updates.TryGetValue(receipt.BranchUpdateId, out var update) || update.IsDeleted
            || update.SourceId != receipt.SourceId || update.BranchId != receipt.BranchId || update.TargetCheckpointId != receipt.CheckpointId
            || !_checkpoints.TryGetValue(receipt.CheckpointId, out var checkpoint) || checkpoint.SourceId != receipt.SourceId
            || checkpoint.ConfigId != _config || checkpoint.VersionId != receipt.VersionId
            || !_versions.TryGetValue(receipt.VersionId, out var version) || version.CaptureScope != CaptureScope.FullSource
            || version.BoundaryConfidence != HistoricalBoundaryConfidence.Known
            || !_representations.TryGetValue(receipt.RepresentationId, out var representation) || representation.VersionId != receipt.VersionId
            || representation.Fidelity != MaterializationFidelity.Exact || !_admission.Evaluate(checkpoint, token).IsReady
            || !_branches.TryGetValue(receipt.BranchId, out var branch))
            return null;

        var closure = ExactReplicaPreparation.Closure(representation, _representations);
        if (closure.Any(item => item.Fidelity != MaterializationFidelity.Exact || !_versions.TryGetValue(item.VersionId, out var dependency)
            || dependency.ConfigId != _config || dependency.SourceId != receipt.SourceId)) return null;

        var keys = new HashSet<HistoryObjectKey>
        {
            new(HistoryObjectKinds.BranchUpdate, update.UpdateId.ToString()),
            new(HistoryObjectKinds.SourceCheckpoint, checkpoint.CheckpointId.ToString())
        };
        long? estimatedBytes = 0;
        foreach (var item in closure)
        {
            keys.Add(new(HistoryObjectKinds.VersionRepresentation, item.RepresentationId.ToString()));
            keys.Add(new(HistoryObjectKinds.SourceVersion, item.VersionId.ToString()));
            var size = item.Kind == RepresentationKind.PluginArtifact ? null
                : _replicas[item.RepresentationId].Where(replica => replica.ExpectedSize >= 0).Select(replica => replica.ExpectedSize).Max();
            estimatedBytes = size is { } count && estimatedBytes is { } total && count <= long.MaxValue - total ? total + count : null;
        }
        var historyProof = string.Join('\n', keys.OrderBy(key => key.Kind, System.StringComparer.Ordinal).ThenBy(key => key.Id, System.StringComparer.Ordinal)
            .Select(key => $"{key.Kind}/{key.Id}:{_objects[key].PayloadHash}"));
        return new(receipt, canonicalSha256, HistoryPackCodec.ComputeSha256(Encoding.UTF8.GetBytes(historyProof)), checkpoint, update.Name,
            [.. branch.Tips.Select(item => item.UpdateId).OrderBy(id => id.Value)], [.. closure.Select(item => item.RepresentationId)], estimatedBytes);
    }

    internal ImmutableArray<HistoryHandoffCandidate> Latest(IEnumerable<HistoryHandoffCandidate> candidates, CancellationToken token)
    {
        var latest = ImmutableArray.CreateBuilder<HistoryHandoffCandidate>();
        foreach (var branch in candidates.GroupBy(item => item.Receipt.BranchId))
        {
            var publishedAncestors = new HashSet<BranchUpdateId>();
            var pending = new Stack<BranchUpdateId>(branch.SelectMany(item => _updates[item.Receipt.BranchUpdateId].ParentUpdateIds));
            while (pending.TryPop(out var id))
            {
                token.ThrowIfCancellationRequested();
                if (publishedAncestors.Add(id) && _updates.TryGetValue(id, out var update))
                    foreach (var parent in update.ParentUpdateIds) pending.Push(parent);
            }
            latest.AddRange(branch.Where(candidate => !publishedAncestors.Contains(candidate.Receipt.BranchUpdateId))
                .GroupBy(candidate => candidate.Receipt.BranchUpdateId)
                .Select(receipts => receipts.OrderBy(candidate => candidate.Receipt.ReceiptId).First()));
        }
        return latest.ToImmutable();
    }
}
