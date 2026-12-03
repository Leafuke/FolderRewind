using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Application;

public sealed class HistoryBranchReconciliationService
{
    private const string IdentityDomain = "folderrewind/branch-reconciliation/v1";
    private readonly HistoryRuntime _runtime;
    private readonly HistoryPackCodec _codec;
    private readonly HistoryExactCheckpointAdmission _admission;

    public HistoryBranchReconciliationService(HistoryRuntime runtime, HistoryPackCodec? codec = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _codec = codec ?? new HistoryPackCodec();
        _admission = new HistoryExactCheckpointAdmission(_runtime);
    }

    public async Task<HistoryBranchCommandResult> ReconcileAsync(
        BranchId branchId,
        IEnumerable<BranchUpdateId> expectedTipIds,
        BranchUpdateId? selectedWinnerTipId = null,
        CancellationToken cancellationToken = default)
    {
        var expected = expectedTipIds?
            .Distinct()
            .OrderBy(item => item.ToString(), StringComparer.Ordinal)
            .ToImmutableArray()
            ?? throw new ArgumentNullException(nameof(expectedTipIds));
        if (expected.Length < 2)
            throw new HistoryBranchCommandException("Branch reconciliation requires at least two expected tips.");

        await using var lease = await _runtime.MutationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        await _runtime.EnsureIndexCurrentAsync(cancellationToken).ConfigureAwait(false);
        var updates = await _runtime.Query.GetAllBranchUpdatesAsync(cancellationToken).ConfigureAwait(false);
        var actualTips = HistoryBranchProjection.FindLocalTips(updates)
            .Where(item => item.BranchId == branchId)
            .OrderBy(item => item.UpdateId.ToString(), StringComparer.Ordinal)
            .ToImmutableArray();
        if (!expected.SequenceEqual(actualTips.Select(item => item.UpdateId)))
            throw new HistoryBranchCommandException("Branch tips changed; rebuild the reconciliation plan.");

        var equivalent = actualTips.All(item => EquivalentState(item, actualTips[0]));
        BranchUpdate winner;
        if (equivalent)
        {
            winner = actualTips[0];
        }
        else
        {
            if (selectedWinnerTipId is null)
                throw new HistoryBranchCommandException("Non-equivalent tips require an explicit winner.");
            winner = actualTips.SingleOrDefault(item => item.UpdateId == selectedWinnerTipId.Value)
                ?? throw new HistoryBranchCommandException("Selected winner is not in the expected current tip set.");
        }
        if (!winner.IsDeleted && winner.TargetCheckpointId is { } winnerCheckpointId)
        {
            var winnerCheckpoint = await _runtime.Query.GetCheckpointAsync(winnerCheckpointId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new HistoryBranchCommandException("Selected winner checkpoint is missing.");
            var admission = await _admission.EvaluateAsync(winnerCheckpoint, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!admission.IsReady)
                throw new HistoryBranchCommandException(
                    $"Selected winner is not a complete Exact checkpoint: {admission.Diagnostic}");
        }

        var createdAtUtc = actualTips.Max(item => item.CreatedAtUtc).ToUniversalTime();
        var updateId = BranchUpdateId.FromGuid(DeterministicHistoryId.Create(
            IdentityDomain,
            [
                branchId.ToString(),
                string.Join(",", expected),
                winner.TargetCheckpointId?.ToString() ?? string.Empty,
                winner.Name,
                winner.IsDeleted ? "1" : "0",
                ((int)BranchUpdateReason.Reconciled).ToString(CultureInfo.InvariantCulture),
                createdAtUtc.ToString("O", CultureInfo.InvariantCulture)
            ]));
        var reconciliation = new BranchUpdate(
            updateId,
            branchId,
            expected,
            winner.Name,
            winner.TargetCheckpointId,
            winner.IsDeleted,
            createdAtUtc,
            BranchUpdateReason.Reconciled, sourceId: winner.SourceId);
        HistoryDomainValidator.ValidateNative(reconciliation);

        var workspaceLoad = await _runtime.WorkspaceStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (workspaceLoad.Status is DeviceLocalStateStatus.Corrupt or DeviceLocalStateStatus.Inaccessible)
            throw new HistoryBranchCommandException("Workspace recovery is required before reconciliation.");
        var workspace = workspaceLoad.Value;
        HistoryWorkspace? updatedWorkspace = null;
        if (workspace?.GetSourceState(winner.SourceId).ActiveBranchId == branchId
            && workspace.GetSourceState(winner.SourceId).ActiveBranchUpdateId is { } activeId
            && actualTips.SingleOrDefault(item => item.UpdateId == activeId) is { } activeTip
            && EquivalentState(activeTip, winner))
        {
            updatedWorkspace = workspace.WithSourceStates([workspace.GetSourceState(winner.SourceId) with { ActiveBranchUpdateId = reconciliation.UpdateId }]);
        }

        // Branch-tip retention sees the displaced checkpoints and their merge bases in the
        // same durable Pack that moves the original branch. There is no unprotected interval.
        var facts = equivalent ? new List<BranchUpdate>()
            : await CreatePreservationBranchesAsync(actualTips, cancellationToken).ConfigureAwait(false);
        facts.Add(reconciliation);
        var committed = await HistoryCommandCommitter.CommitInsideGateAsync(
            _runtime,
            _codec,
            facts,
            updatedWorkspace is null ? null : workspace,
            updatedWorkspace,
            cancellationToken).ConfigureAwait(false);
        return new(
            committed.Pack.PackId,
            reconciliation,
            null,
            updatedWorkspace is not null,
            committed.IndexRefreshSucceeded);
    }

    private async Task<List<BranchUpdate>> CreatePreservationBranchesAsync(
        ImmutableArray<BranchUpdate> tips, CancellationToken token)
    {
        var source = tips[0].SourceId;
        if (tips.Any(tip => tip.SourceId != source))
            throw new HistoryBranchCommandException("Conflicting updates belong to different Sources.");
        var checkpoints = (await _runtime.Query.GetAllCheckpointsAsync(token).ConfigureAwait(false))
            .Where(item => item.SourceId == source).ToDictionary(item => item.CheckpointId);
        var graph = new HistoryCheckpointGraph(checkpoints.Values, _runtime.ConfigId);
        var ends = tips.Where(tip => tip.TargetCheckpointId.HasValue)
            .Select(tip => tip.TargetCheckpointId!.Value).Distinct().ToArray();
        var keep = ends.ToHashSet();
        for (var i = 0; i < ends.Length; i++)
            for (var j = i + 1; j < ends.Length; j++)
            {
                token.ThrowIfCancellationRequested();
                keep.UnionWith(graph.FindPreservationBases(ends[i], ends[j]));
            }

        var versions = await _runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false);
        var representations = await _runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var admission = new HistoryExactCheckpointAdmission.EvaluationContext(
            versions.ToDictionary(item => item.VersionId), representations.ToDictionary(item => item.RepresentationId), token);
        var review = string.Join(",", tips.Select(tip => tip.UpdateId));
        var created = tips.Max(tip => tip.CreatedAtUtc);
        var result = new List<BranchUpdate>();
        foreach (var id in keep.OrderBy(id => id.ToString(), StringComparer.Ordinal))
        {
            if (!checkpoints.TryGetValue(id, out var checkpoint) || !admission.Evaluate(checkpoint, token).IsReady)
                throw new HistoryBranchCommandException($"A complete Exact checkpoint is required to preserve {id}.");
            var branch = BranchId.FromGuid(DeterministicHistoryId.Create("folderrewind/preserved-branch/v1",
                [_runtime.ConfigId.Value, source.ToString(), review, id.ToString()]));
            var update = BranchUpdateId.FromGuid(DeterministicHistoryId.Create("folderrewind/preserved-update/v1", [branch.ToString()]));
            result.Add(new(update, branch, [], $"{tips[0].Name} ({id.ToString()[..12]})", id, false,
                created, BranchUpdateReason.Created, source));
        }
        return result;
    }

    private static bool EquivalentState(BranchUpdate left, BranchUpdate right)
        => left.TargetCheckpointId == right.TargetCheckpointId
            && StringComparer.Ordinal.Equals(left.Name, right.Name)
            && left.IsDeleted == right.IsDeleted;
}
