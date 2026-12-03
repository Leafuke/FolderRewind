using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    internal sealed record WorldHandoffCapture(string ConfigSignature, HistoryHandoffCaptureCommit Commit);

    internal static bool HasWorldHandoffProvider(BackupConfig config) => config.Kind.OwnerId == "com.folderrewind.minerewind"
        && HistoryStoppedSourceProtection.IsAvailable(PluginV3RuntimeService.Runtime, PluginV3ModelMapper.ToSnapshot(config).Kind);

    internal static async Task<HistoryHandoffCaptureBasis> ReviewWorldHandoffAsync(BackupConfig config, HistoryRuntime runtime,
        SourceId source, BranchId? branch, BranchUpdateId? merged, CancellationToken token, RepresentationId? reviewedMerge = null)
    {
        if (!HasWorldHandoffProvider(config)) throw new InvalidOperationException("[handoff.provider-required] MineRewind stopped Source protection is required.");
        await runtime.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
        var signature = NativeHistoryConfigLease.Signature(config);
        var folder = config.SourceFolders.SingleOrDefault(item => Source(item) == source)
            ?? throw new HistoryCommitConflictException("[handoff.selection-changed] The Source is no longer bound.");
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        if (binding.Boundary.ScopeMode != EffectiveBoundaryScopeMode.All)
            throw new HistoryCommitConflictException("[handoff.capture-incomplete] Handoff requires all of the Source.");
        using var directory = new DirectoryPathLease(binding.ComparisonRoot, allowNetwork: false);
        var load = await runtime.WorkspaceStore.LoadAsync(token).ConfigureAwait(false);
        if (load.Status is DeviceLocalStateStatus.Corrupt or DeviceLocalStateStatus.Inaccessible)
            throw new HistoryCommitConflictException("[handoff.selection-changed] Recover the local Workspace before sending.");
        var workspace = load.Value;
        var baseline = workspace?.GetSourceState(source);
        var updates = await runtime.Query.GetAllBranchUpdatesAsync(token).ConfigureAwait(false);
        BranchUpdateId? tip;
        if (merged is { } merge)
        {
            var update = updates.SingleOrDefault(value => value.UpdateId == merge);
            if (!IsPublishableMerge(update, source) || branch is not null && branch != update!.BranchId)
                throw new HistoryCommitConflictException("[handoff.selection-changed] Select a committed merge result for this Source.");
            branch = update!.BranchId;
            tip = update.UpdateId;
        }
        else
        {
            branch ??= baseline?.ActiveBranchId;
            tip = baseline?.ActiveBranchUpdateId;
            if (baseline?.ExactDirectory is { } anchored && !anchored.Matches(WorkspaceSourceDirectory.TryRead(binding.ComparisonRoot)))
                throw new HistoryCommitConflictException("[handoff.selection-changed] The active world directory moved or was replaced.");
            if (branch != baseline?.ActiveBranchId || branch is null && updates.Any(item => item.SourceId == source && !item.IsDeleted))
                throw new HistoryCommitConflictException("[handoff.selection-changed] Check out the branch before sending the current world.");
            if (branch is { } selected)
            {
                var state = HistoryBranchProjection.Build(updates).SingleOrDefault(value => value.BranchId == selected);
                if (tip is null || state is null || state.Tips.Length != 1 || state.Tips[0].UpdateId != tip || state.Tips[0].IsDeleted)
                    throw new HistoryCommitConflictException("[handoff.selection-changed] The active branch advanced or has diverged.");
            }
        }
        if (signature != NativeHistoryConfigLease.Signature(config))
            throw new HistoryCommitConflictException("[handoff.selection-changed] The Source configuration changed during review.");
        return new(source, branch, tip, merged, workspace?.StateRevision ?? -1, baseline?.BaseVersionId,
            signature, binding.Boundary.Fingerprint, directory.Identity, reviewedMerge);
    }

    internal static async Task CaptureWorldHandoffAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffSendIntent intent, NativeHistoryConfigurationOperationGate.Lease operation, CancellationToken token)
    {
        operation.Require(runtime.ConfigId);
        var basis = intent.Basis;
        var current = await ReviewWorldHandoffAsync(config, runtime, basis.SourceId, basis.BranchId, basis.MergedUpdate, token,
            basis.ReviewedMergeRepresentationId).ConfigureAwait(false);
        if (current != basis) throw new HistoryCommitConflictException("[handoff.selection-changed] Review the Source and branch again.");
        var folder = config.SourceFolders.Single(item => Source(item) == basis.SourceId);
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        var frozen = PluginV3ModelMapper.ToSnapshot(config);
        await using var protection = await HistoryStoppedSourceProtection.AcquireAsync(PluginV3RuntimeService.Runtime, intent.ReceiptId,
            frozen, binding, StoppedSourceOperation.Capture, token, basis.Directory).ConfigureAwait(false);
        var observations = FreezeHandoffObservations(protection.InitialCheck.Observations);
        async ValueTask RequireStopped(CancellationToken ct)
        {
            if (NativeHistoryConfigLease.Signature(config) != basis.ConfigSignature)
                throw new HistoryCommitConflictException("[handoff.selection-changed] The Source configuration changed.");
            var check = await protection.RequireAsync(frozen, binding, ct).ConfigureAwait(false);
            if (!FreezeHandoffObservations(check.Observations).SequenceEqual(observations))
                throw new HistoryCommitConflictException("[handoff.selection-changed] The world's environment changed during capture.");
        }

        if (basis.MergedUpdate is { } merge)
        {
            var selection = await SelectCommittedHandoffAsync(config, runtime, basis, merge, true, token).ConfigureAwait(false)
                ?? throw new HistoryCommitConflictException("[handoff.capture-incomplete] The merge result has no verified complete local representation.");
            await RequireStopped(token).ConfigureAwait(false);
            if (basis.BaseVersionId != selection.VersionId
                || !await BackupService.DeepProbeWorkspaceVersionAsync(config, folder, selection.VersionId, token).ConfigureAwait(false))
                throw new HistoryCommitConflictException("[handoff.merge-checkout-required] Check out and verify the selected merge result before sending it.");
            await WriteExistingSelectionAsync(selection with { Observations = observations }, token).ConfigureAwait(false);
            return;
        }
        if (basis.ExpectedTip is { } tip && basis.BaseVersionId is { } version)
        {
            var selection = await SelectCommittedHandoffAsync(config, runtime, basis, tip, false, token).ConfigureAwait(false);
            if (selection?.VersionId == version)
            {
                await RequireStopped(token).ConfigureAwait(false);
                if (await BackupService.DeepProbeWorkspaceVersionAsync(config, folder, version, token).ConfigureAwait(false))
                {
                    await WriteExistingSelectionAsync(selection with { Observations = observations }, token).ConfigureAwait(false);
                    return;
                }
            }
        }

        var strict = new HistoryHandoffCaptureCommit(RequireStopped, async (batch, ct) =>
        {
            var captured = batch.NewVersions.SingleOrDefault(item => item.SourceId == basis.SourceId);
            var checkpoint = batch.NewCheckpoints.SingleOrDefault(item => item.SourceId == basis.SourceId);
            var update = batch.NewBranchUpdates.SingleOrDefault(item => item.SourceId == basis.SourceId);
            var rep = batch.NewRepresentations.SingleOrDefault(item => item.VersionId == captured?.VersionId && item.Fidelity == MaterializationFidelity.Exact);
            if (captured is not { CaptureScope: CaptureScope.FullSource, BoundaryConfidence: HistoricalBoundaryConfidence.Known }
                || captured.EffectiveSourceBoundaryFingerprint != basis.BoundaryFingerprint
                || checkpoint is null || checkpoint.VersionId != captured.VersionId || update is null || update.IsDeleted
                || update.TargetCheckpointId != checkpoint.CheckpointId || rep is null || basis.BranchId is { } expected && update.BranchId != expected
                || !update.ParentUpdateIds.SequenceEqual(basis.ExpectedTip is { } parent ? [parent] : Array.Empty<BranchUpdateId>())
                || !(await new HistoryExactCheckpointAdmission(runtime).EvaluateAsync(checkpoint,
                    batch.NewVersions, batch.NewRepresentations, ct).ConfigureAwait(false)).IsReady)
                throw new HistoryCommitConflictException("[handoff.capture-incomplete] No complete anchored checkpoint was prepared.");
            var graph = (await runtime.Query.GetAllRepresentationsAsync(ct).ConfigureAwait(false)).Concat(batch.NewRepresentations)
                .ToDictionary(value => value.RepresentationId);
            var selection = new HistoryHandoffSendSelection(batch.Pack.PackId, batch.Pack.TransactionId, update.BranchId,
                update.UpdateId, checkpoint.CheckpointId, captured.VersionId, rep.RepresentationId,
                [.. HistoryRetentionGraph.DependencyFirst(graph, [rep.RepresentationId])], observations);
            runtime.HandoffSends.PrepareSelection(intent.ReceiptId, selection, alreadyCommitted: false);
        });
        var result = await BackupService.ExecuteBackupTransactionAsync(config, [folder], new BackupInvocationOptions
        {
            Source = BackupInvocationSource.Manual,
            ForceFullCapture = true,
            PhysicalSourceBindings = new Dictionary<SourceId, HistoryRestoreSourceBinding> { [basis.SourceId] = binding }
        }, cancellationToken: token, existingOperation: operation, handoff: new(basis.ConfigSignature, strict)).ConfigureAwait(false);
        if (result.Outcome == OperationOutcome.Canceled) token.ThrowIfCancellationRequested();
        if (result.CommittedBatch is null && runtime.HandoffSends.Require(intent.ReceiptId).Selection is null)
            throw new HistoryCommitConflictException(result.Diagnostic ?? "[handoff.capture-incomplete] The stopped capture did not commit.");

        async Task WriteExistingSelectionAsync(HistoryHandoffSendSelection selection, CancellationToken ct)
        {
            await using var gate = await runtime.MutationGate.EnterAsync(ct).ConfigureAwait(false);
            await RequireStopped(ct).ConfigureAwait(false);
            var verified = await ReviewWorldHandoffAsync(config, runtime, basis.SourceId, basis.BranchId, basis.MergedUpdate, ct,
                basis.ReviewedMergeRepresentationId).ConfigureAwait(false);
            if (verified != basis) throw new HistoryCommitConflictException("[handoff.selection-changed] The Source or branch advanced during verification.");
            runtime.HandoffSends.PrepareSelection(intent.ReceiptId, selection, alreadyCommitted: true);
        }
    }

    internal static async Task<HistoryHandoffSendSelection?> SelectCommittedHandoffAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffCaptureBasis basis, BranchUpdateId updateId, bool merge, CancellationToken token)
    {
        var update = (await runtime.Query.GetAllBranchUpdatesAsync(token).ConfigureAwait(false)).SingleOrDefault(item => item.UpdateId == updateId);
        if (update is null || update.SourceId != basis.SourceId || update.IsDeleted || update.BranchId != basis.BranchId
            || merge && !IsPublishableMerge(update, basis.SourceId) || update.TargetCheckpointId is not { } checkpointId) return null;
        var checkpoint = await runtime.Query.GetCheckpointAsync(checkpointId, token).ConfigureAwait(false);
        if (checkpoint is null || checkpoint.SourceId != basis.SourceId) return null;
        var version = await runtime.Query.GetVersionAsync(checkpoint.VersionId, token).ConfigureAwait(false);
        if (version is not { CaptureScope: CaptureScope.FullSource, BoundaryConfidence: HistoricalBoundaryConfidence.Known }
            || version.EffectiveSourceBoundaryFingerprint != basis.BoundaryFingerprint
            || !(await new HistoryExactCheckpointAdmission(runtime).EvaluateAsync(checkpoint, cancellationToken: token).ConfigureAwait(false)).IsReady) return null;
        var graph = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
        var candidates = graph.Values.ToArray();
        if (merge && basis.ReviewedMergeRepresentationId is { } frozenRepresentation)
        {
            if (!graph.TryGetValue(frozenRepresentation, out var representation) || representation.VersionId != version.VersionId) return null;
            candidates = HistoryRetentionGraph.DependencyFirst(graph, [frozenRepresentation]).Select(id => graph[id]).ToArray();
        }
        var verified = await HistoryRepresentationRuntimeFactory.Create(config, runtime).AssessVersionAsync(version.VersionId,
            candidates, await BuildEnvironmentAsync(runtime, token).ConfigureAwait(false), AssessmentDepth.Deep,
            MaterializationFidelity.Exact, token).ConfigureAwait(false);
        if (verified is not { Readiness: HistoryReadiness.Ready, Selected: { Fidelity: MaterializationFidelity.Exact } selected }) return null;
        var pack = (await runtime.Repository.ReadAllPacksAsync(token).ConfigureAwait(false))
            .FirstOrDefault(item => item.Pack.Objects.Any(value => value.Kind == HistoryObjectKinds.BranchUpdate && value.Id == updateId.ToString()));
        if (pack is null) return null;
        return new(pack.Pack.PackId, pack.Pack.TransactionId, update.BranchId, updateId, checkpointId, version.VersionId, selected.RepresentationId,
            [.. HistoryRetentionGraph.DependencyFirst(graph, [selected.RepresentationId])], ImmutableSortedDictionary<string, string>.Empty);
    }

    private static bool IsPublishableMerge(BranchUpdate? value, SourceId source)
        => value is { Reason: BranchUpdateReason.Merged, MergeProvenance: not null, IsDeleted: false } && value.SourceId == source;

    private static ImmutableSortedDictionary<string, string> FreezeHandoffObservations(IReadOnlyDictionary<string, string> facts)
        => facts.Where(fact => fact.Key switch
        {
            "minecraft.dataVersion" => fact.Value is { Length: > 0 and <= 8 } && fact.Value.All(char.IsAsciiDigit),
            "minecraft.layout" or "minecraft.loader" or "minecraft.modpack" or "minecraft.dataPacks" =>
                fact.Value is { Length: > 0 and <= 80 } && fact.Value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ','),
            _ => false
        }).ToImmutableSortedDictionary(StringComparer.Ordinal);
}
