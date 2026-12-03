using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal enum HandoffReceiveReadiness { Apply, WaitingForPublication, Divergent, LocalIdentityUnproven, BoundaryChanged, ProtectionUnavailable }
internal enum HandoffApplyStatus { Applied, AlreadyApplied, NeedsPreservation, Blocked, RecoveryRequired, BindingReverted }

internal sealed record HandoffReceiveReview(CloudJobTarget Target, HistoryHandoffCandidate Candidate, string ConfigSignature,
    HistoryRestoreSourceBinding Binding, HistoryWorkspace? Workspace, HandoffReceiveReadiness Readiness);

internal sealed class PreparedHandoff(HandoffReceiveReview review, HistoryRuntime runtime, HistoryOfflineStatus status, IDisposable held)
    : IDisposable
{
    internal HandoffReceiveReview Review { get; } = review;
    internal HistoryRuntime Runtime { get; } = runtime;
    internal HistoryOfflineStatus Status { get; } = status;
    public void Dispose() => held.Dispose();
}

internal sealed record HandoffApplyResult(HandoffApplyStatus Status, string? Diagnostic = null);

internal static partial class NativeHistoryApplicationService
{
    internal static async Task<HandoffReceiveReview> ReviewHandoffAsync(BackupConfig config, CloudJobTarget target,
        HistoryHandoffCandidate candidate, CancellationToken token)
    {
        CloudSyncService.RequireHandoffTarget(target);
        var signature = NativeHistoryConfigLease.Signature(config);
        var receipt = candidate.Receipt;
        if (!receipt.ConfigId.Matches(config.Id)) throw new InvalidOperationException(I18n.GetString("HistoryHandoff_Changed"));
        var folder = config.SourceFolders.Single(item => Source(item) == receipt.SourceId);
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        var workspace = (await runtime.WorkspaceStore.LoadAsync(token).ConfigureAwait(false)).Value;
        HistoryRestoreSourceBinding binding;
        try { binding = await BindingAsync(config, folder, token).ConfigureAwait(false); }
        catch (InvalidOperationException)
        {
            RequireHandoffConfig(config, signature, target);
            return new(target, candidate, signature, new(receipt.SourceId, folder.Path), workspace, HandoffReceiveReadiness.BoundaryChanged);
        }
        var physicalDirectory = await Task.Run(() => WorkspaceSourceDirectory.TryRead(binding.ComparisonRoot), token).ConfigureAwait(false);
        var readiness = ReviewInPlace(config, candidate, binding, workspace, physicalDirectory);
        RequireHandoffConfig(config, signature, target);
        return new(target, candidate, signature, binding, workspace, readiness);
    }

    private static HandoffReceiveReadiness ReviewInPlace(BackupConfig config, HistoryHandoffCandidate candidate,
        HistoryRestoreSourceBinding binding, HistoryWorkspace? workspace, WorkspaceSourceDirectory? directory)
    {
        if (candidate.CurrentTips.Length > 1) return HandoffReceiveReadiness.Divergent;
        if (!candidate.IsCurrent) return HandoffReceiveReadiness.WaitingForPublication;
        if (candidate.Checkpoint.EffectiveSourceBoundaryFingerprint != binding.Boundary.Fingerprint)
            return HandoffReceiveReadiness.BoundaryChanged;
        if (!HistoryStoppedSourceProtection.IsAvailable(PluginV3RuntimeService.Runtime, PluginV3ModelMapper.ToKind(config)))
            return HandoffReceiveReadiness.ProtectionUnavailable;
        var baseline = workspace?.GetSourceState(binding.SourceId);
        if (baseline?.Relation != WorkspaceBaselineRelation.Exact || baseline.BaseVersionId is null || baseline.RequiresFullCapture
            || baseline.ActiveBranchId != candidate.Receipt.BranchId || baseline.ActiveBranchUpdateId is null
            || baseline.CheckpointAncestryAnchorId is null || baseline.ExactDirectory?.Matches(directory) != true)
            return HandoffReceiveReadiness.LocalIdentityUnproven;
        return HandoffReceiveReadiness.Apply;
    }

    internal static async Task<PreparedHandoff> DownloadHandoffAsync(BackupConfig config, HandoffReceiveReview review,
        Action<int, int>? reportProgress, CancellationToken token)
    {
        NativeHostMutationContext.ThrowIfNestedMutation();
        RequireHandoffConfig(config, review.ConfigSignature, review.Target);
        using var remote = await CloudSyncService.OpenHandoffReaderAsync(config, review.Target, token).ConfigureAwait(false);
        var downloaded = await remote.ReadFreshHandoffAsync(review.Candidate, requireSameTips: false, token).ConfigureAwait(false);
        var candidate = downloaded.Candidate;
        var receipt = candidate.Receipt;
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        await using (var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token).ConfigureAwait(false))
        {
            await using var guard = await NativeHistoryConfigLease.EnterInsideOperationAsync(config, review.ConfigSignature, operation, token).ConfigureAwait(false);
            CloudSyncService.RequireHandoffTarget(review.Target);
            await using var lease = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
            await runtime.Repository.ImportAsync(downloaded.Packs.Select(pack => (ReadOnlyMemory<byte>)pack.OriginalBytes), token).ConfigureAwait(false);
            await runtime.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
        }
        var held = await runtime.Offline.HoldAsync(receipt.RepresentationId, token).ConfigureAwait(false);
        try
        {
            var copies = CloudSyncService.CreateOfflineCopyService(config, runtime);
            var plan = await copies.PreviewAsync(receipt.VersionId, token, receipt.RepresentationId).ConfigureAwait(false)
                ?? throw new InvalidOperationException(I18n.GetString("HistoryOffline_Unavailable"));
            if (!plan.Closure.Select(item => item.RepresentationId).ToHashSet().SetEquals(candidate.Closure))
                throw new InvalidOperationException(I18n.GetString("HistoryHandoff_Changed"));
            var cache = new HistoryManagedOfflineCache(runtime, remote.PayloadTransport,
                () => NativeArtifactHostService.Store(config), config.Id);
            var done = 0;
            reportProgress?.Invoke(done, plan.Missing.Length);
            var status = await copies.PrepareAsync(plan, persistPin: null, async (source, representation, ct) =>
            {
                await cache.DownloadAsync(source, representation, ct).ConfigureAwait(false);
                reportProgress?.Invoke(++done, Math.Max(done, plan.Missing.Length));
            }, token).ConfigureAwait(false);
            RequireHandoffConfig(config, review.ConfigSignature, review.Target);
            if (!review.Candidate.Matches(candidate, compareTips: true))
                review = review with { Readiness = candidate.CurrentTips.Length > 1
                    ? HandoffReceiveReadiness.Divergent : HandoffReceiveReadiness.WaitingForPublication };
            return new(review, runtime, status, held);
        }
        catch { held.Dispose(); throw; }
    }

    internal static async Task<HandoffApplyResult> ApplyHandoffAsync(BackupConfig config, PreparedHandoff prepared,
        string? preservationBranchName, CancellationToken token)
    {
        NativeHostMutationContext.ThrowIfNestedMutation();
        if (HistoryHandoffNewLocationState.HasPending(config.Id))
            return new(HandoffApplyStatus.RecoveryRequired, I18n.GetString("HistoryHandoff_NewBindingPending"));
        var review = prepared.Review;
        if (prepared.Status != HistoryOfflineStatus.Ready || review.Readiness != HandoffReceiveReadiness.Apply || review.Workspace is null)
            return new(HandoffApplyStatus.Blocked, I18n.GetString("HistoryHandoff_NewLocationRequired"));
        RequireHandoffConfig(config, review.ConfigSignature, review.Target);
        using var remote = await CloudSyncService.OpenHandoffReaderAsync(config, review.Target, token).ConfigureAwait(false);
        var receipt = review.Candidate.Receipt;
        var runtime = prepared.Runtime;
        async Task RevalidateReceipt(CancellationToken ct)
        {
            RequireHandoffConfig(config, review.ConfigSignature, review.Target);
            var fresh = await remote.ReadFreshHandoffAsync(review.Candidate, requireSameTips: true, ct).ConfigureAwait(false);
            if (!fresh.Candidate.IsCurrent) throw new InvalidOperationException(I18n.GetString("HistoryHandoff_Changed"));
        }
        await RevalidateReceipt(token).ConfigureAwait(false);
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token).ConfigureAwait(false);
        RequireHandoffConfig(config, review.ConfigSignature, review.Target);
        var recovery = CreateRestoreService(config, runtime, expectedSignature: review.ConfigSignature, targetVolumeRestore: true);
        await recovery.RecoverInsideConfigurationAsync(operation, token).ConfigureAwait(false);
        await runtime.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
        var workspace = await RequireWorkspaceAsync(runtime, token).ConfigureAwait(false);
        if (!HistoryWorkspace.StateEquals(workspace, review.Workspace))
            return new(HandoffApplyStatus.Blocked, I18n.GetString("HistoryHandoff_Changed"));

        var folder = config.SourceFolders.Single(item => Source(item) == receipt.SourceId);
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        var baseline = workspace.GetSourceState(receipt.SourceId);
        var directory = baseline.ExactDirectory!;
        if (!directory.Matches(WorkspaceSourceDirectory.TryRead(binding.ComparisonRoot))
            || binding.Boundary.Fingerprint != review.Binding.Boundary.Fingerprint
            || !await CanContinueOriginalBranchAsync(runtime, receipt, baseline, token).ConfigureAwait(false))
            return new(HandoffApplyStatus.Blocked, I18n.GetString("HistoryHandoff_NewLocationRequired"));

        try
        {
            await using var stopped = await HistoryStoppedSourceProtection.AcquireAsync(PluginV3RuntimeService.Runtime, Guid.NewGuid(),
                PluginV3ModelMapper.ToSnapshot(config), binding, StoppedSourceOperation.Apply, token,
                new DirectoryObjectIdentity(directory.Volume, directory.FileIdLow, directory.FileIdHigh, true), receipt.Observations).ConfigureAwait(false);
            var restore = CreateStoppedCheckoutService(config, runtime, operation, binding, stopped, receipt.VersionId, receipt.RepresentationId,
                RevalidateReceipt);
            var compare = new HistoryExactWorkingStateProbe(runtime, restore);
            bool exact;
            using (var current = await compare.CompareWithEvidenceAsync(binding, baseline, token).ConfigureAwait(false))
            {
                exact = current.Comparison.IsEqual;
                if (exact && baseline.ActiveBranchUpdateId == receipt.BranchUpdateId && baseline.CheckpointAncestryAnchorId == receipt.CheckpointId
                    && baseline.BaseVersionId == receipt.VersionId)
                {
                    await RevalidateReceipt(token).ConfigureAwait(false);
                    await stopped.RequireAsync(PluginV3ModelMapper.ToSnapshot(config), binding, token).ConfigureAwait(false);
                    current.Validate();
                    return new(HandoffApplyStatus.AlreadyApplied);
                }
            }

            if (!exact)
            {
                var preserve = await PlanWorkingStatePreservationAsync(config, receipt.SourceId, token).ConfigureAwait(false);
                if (preserve is null) return new(HandoffApplyStatus.Blocked, I18n.GetString("HistoryHandoff_NewLocationRequired"));
                if (string.IsNullOrWhiteSpace(preservationBranchName)) return new(HandoffApplyStatus.NeedsPreservation);
                await RevalidateReceipt(token).ConfigureAwait(false);
                var backup = await PreserveWorkingStateInsideOperationAsync(config, preserve, preservationBranchName, operation, stopped, token)
                    .ConfigureAwait(false);
                workspace = backup.UpdatedWorkspace ?? throw new InvalidOperationException(I18n.GetString("History_Preserve_Failed"));
            }

            var checkout = new HistoryCheckoutService(runtime, restore, reloadBindings: async ct => [await BindingAsync(config, folder, ct).ConfigureAwait(false)]);
            var result = await checkout.CheckoutAsync(receipt.BranchUpdateId, [binding], workspace,
                HistoryCheckoutProtectionMode.ProtectCurrentWork, token).ConfigureAwait(false);
            result = await FinishRestoreMaintenanceAsync(config, runtime, result, operation, review.ConfigSignature, CancellationToken.None).ConfigureAwait(false);
            return result.Status switch
            {
                HistoryRestoreStatus.Committed or HistoryRestoreStatus.CommittedWithPostActionWarning => new(HandoffApplyStatus.Applied, result.PostActionDiagnostic),
                HistoryRestoreStatus.MutationFailedRecoveryRequired or HistoryRestoreStatus.CommittedRecoveryRequired => new(HandoffApplyStatus.RecoveryRequired),
                _ => new(HandoffApplyStatus.Blocked, result.Diagnostic)
            };
        }
        catch (StoppedSourceProtectionException error)
        {
            var diagnostic = error.Diagnostics.FirstOrDefault();
            return new(HandoffApplyStatus.Blocked, diagnostic is null ? I18n.GetString("HistoryHandoff_NewLocationRequired")
                : OperationDiagnosticFormatter.Describe(diagnostic));
        }
    }

    internal static async Task ExportHandoffCopyAsync(BackupConfig config, PreparedHandoff prepared, string destination, CancellationToken token)
    {
        var review = prepared.Review;
        RequireHandoffConfig(config, review.ConfigSignature, review.Target);
        if (prepared.Status != HistoryOfflineStatus.Ready) throw new InvalidOperationException(I18n.GetString("HistoryOffline_Unavailable"));
        var receipt = review.Candidate.Receipt;
        var folder = config.SourceFolders.Single(item => Source(item) == receipt.SourceId);
        await ExportVersionAsync(config, folder, receipt.VersionId, destination, token, receipt.RepresentationId).ConfigureAwait(false);
    }

    private static async Task<bool> CanContinueOriginalBranchAsync(HistoryRuntime runtime, HistoryHandoffReceipt receipt,
        WorkspaceSourceBaseline baseline, CancellationToken token)
    {
        if (baseline.ActiveBranchId != receipt.BranchId || baseline.ActiveBranchUpdateId is not { } original) return false;
        var tips = await runtime.Query.GetBranchTipsAsync(receipt.BranchId, token).ConfigureAwait(false);
        if (tips.Count != 1 || tips[0].UpdateId != receipt.BranchUpdateId || tips[0].TargetCheckpointId != receipt.CheckpointId)
            return false;
        var updates = await runtime.Query.GetAllBranchUpdatesAsync(token).ConfigureAwait(false);
        if (!updates.Any(update => update.UpdateId == original && update.BranchId == receipt.BranchId && update.SourceId == receipt.SourceId
            && !update.IsDeleted && update.TargetCheckpointId == baseline.CheckpointAncestryAnchorId)) return false;
        var checkpoint = await runtime.Query.GetCheckpointAsync(baseline.CheckpointAncestryAnchorId!.Value, token).ConfigureAwait(false);
        return checkpoint?.VersionId == baseline.BaseVersionId && checkpoint?.SourceId == receipt.SourceId
            && HistoryBranchProjection.IsGlobalAncestor(original, receipt.BranchUpdateId, updates);
    }

    private static void RequireHandoffConfig(BackupConfig config, string signature, CloudJobTarget target)
    {
        CloudSyncService.RequireHandoffTarget(target);
        if (NativeHistoryConfigLease.Signature(config) != signature)
            throw new InvalidOperationException(I18n.GetString("HistoryHandoff_Changed"));
    }
}
