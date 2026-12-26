using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.Artifacts;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record WorldHandoffSendPreview(Guid ReceiptId, HistoryConfigId ConfigId, HistoryHandoffCaptureBasis Basis,
    CloudJobTarget Target, string SourceName, long? EstimatedBytes);

internal enum WorldHandoffSendState { AwaitingCapture, AwaitingPublication, AwaitingReceipt, Published, Conflict, Abandoned }

internal sealed record WorldHandoffSendResult(Guid ReceiptId, WorldHandoffSendState State, HistoryHandoffReceipt? Receipt,
    string Diagnostic, bool WaitCanceled = false);

public static partial class CloudSyncService
{
    private static readonly object WorldHandoffDeviceGate = new();

    internal static async Task<WorldHandoffSendPreview> PreviewWorldHandoffSendAsync(BackupConfig config, SourceId source,
        BranchId? branchId = null, BranchUpdateId? mergedUpdate = null, CancellationToken token = default)
    {
        var target = RequirePublicationTarget(config);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        var basis = await NativeHistoryApplicationService.ReviewWorldHandoffAsync(config, runtime, source, branchId, mergedUpdate, token).ConfigureAwait(false);
        var name = config.SourceFolders.Single(folder => Guid.TryParse(folder.Id, out var id) && id == source.Value).DisplayName;
        long? bytes = null;
        if (mergedUpdate is { } merge)
        {
            var selection = await NativeHistoryApplicationService.SelectCommittedHandoffAsync(config, runtime, basis, merge, true, token).ConfigureAwait(false)
                ?? throw new HistoryCommitConflictException("[handoff.capture-incomplete] The selected merge is not fully verified on this device.");
            if (basis.BaseVersionId != selection.VersionId)
                throw new HistoryCommitConflictException("[handoff.merge-checkout-required] Check out the selected merge result before sending it.");
            basis = basis with { ReviewedMergeRepresentationId = selection.RepresentationId };
            var representations = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
            var estimates = selection.Closure.Select(id => BackupSizeMetadata.ReadBytes(representations[id].RepresentationSpecificMetadata,
                representations[id].Kind == RepresentationKind.PluginArtifact ? BackupSizeMetadata.NativeClosureBytesKey : BackupSizeMetadata.StoredBytesKey)).ToArray();
            if (estimates.All(size => size.HasValue)) bytes = estimates.Sum(size => size!.Value);
        }
        return new(Guid.NewGuid(), runtime.ConfigId, basis, target, name, bytes);
    }

    internal static async Task<WorldHandoffSendResult> CommitWorldHandoffSendAsync(BackupConfig config, WorldHandoffSendPreview preview,
        CancellationToken token = default, string? deviceAlias = null)
    {
        if (!preview.ConfigId.Matches(config.Id) || preview.ReceiptId == Guid.Empty)
            throw new HistoryCommitConflictException("[handoff.selection-changed] The review belongs to another project.");
        var current = RecheckPublicationTarget(preview.Target);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, token).ConfigureAwait(false);
        using var attempt = EnterWorldHandoffAttempt(runtime, preview.ReceiptId);
        await using (var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(current.Id, token).ConfigureAwait(false))
        await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
        {
            var prior = runtime.HandoffSends.Read().SingleOrDefault(item => item.ReceiptId == preview.ReceiptId);
            if (prior is null)
            {
                var basis = await NativeHistoryApplicationService.ReviewWorldHandoffAsync(current, runtime, preview.Basis.SourceId,
                    preview.Basis.BranchId, preview.Basis.MergedUpdate, token, preview.Basis.ReviewedMergeRepresentationId).ConfigureAwait(false);
                if (basis != preview.Basis) throw new HistoryCommitConflictException("[handoff.selection-changed] Review the Source and branch again.");
                var version = basis.BaseVersionId;
                if (basis.MergedUpdate is { } merge)
                {
                    var update = (await runtime.Query.GetAllBranchUpdatesAsync(token).ConfigureAwait(false)).Single(item => item.UpdateId == merge);
                    version = (await runtime.Query.GetCheckpointAsync(update.TargetCheckpointId!.Value, token).ConfigureAwait(false))?.VersionId;
                }
                var startingRoots = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false))
                    .Where(item => item.VersionId == version && item.Fidelity == MaterializationFidelity.Exact
                        && (basis.ReviewedMergeRepresentationId is null || item.RepresentationId == basis.ReviewedMergeRepresentationId))
                    .Select(item => item.RepresentationId);
                runtime.HandoffSends.Begin(new(preview.ReceiptId, basis, preview.Target, GetHandoffDeviceId(),
                    string.IsNullOrWhiteSpace(deviceAlias) ? null : deviceAlias.Trim(), DateTimeOffset.UtcNow, [.. startingRoots]));
            }
            else if (prior.Basis != preview.Basis || prior.Target != preview.Target)
                throw new HistoryCommitConflictException("[handoff.selection-changed] This receipt identity belongs to a different review.");
        }
        return await DriveWorldHandoffAsync(current, runtime, preview.ReceiptId, token).ConfigureAwait(false);
    }

    internal static async Task<WorldHandoffSendResult> ResumeWorldHandoffSendAsync(BackupConfig config, Guid receiptId, CancellationToken token = default)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        using var attempt = EnterWorldHandoffAttempt(runtime, receiptId);
        return await DriveWorldHandoffAsync(config, runtime, receiptId, token).ConfigureAwait(false);
    }

    internal static async Task<WorldHandoffSendResult> AbandonWorldHandoffSendAsync(BackupConfig config, Guid receiptId, CancellationToken token = default)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        using var attempt = EnterWorldHandoffAttempt(runtime, receiptId);
        var intent = runtime.HandoffSends.Require(receiptId);
        if (intent.IsTerminal) return await FinalizeWorldHandoffAsync(config, runtime, intent, CancellationToken.None).ConfigureAwait(false);
        if (intent.ReceiptBytes is not null)
        {
            var decision = await ReadWorldHandoffReceiptAsync(runtime, intent, token).ConfigureAwait(false);
            if (decision != HistoryHandoffReceiptDecision.Missing)
                return await RecordWorldHandoffDecisionAsync(config, runtime, intent, decision).ConfigureAwait(false);
        }
        await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
            intent = runtime.HandoffSends.Abandon(receiptId);
        return await FinalizeWorldHandoffAsync(config, runtime, intent, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<WorldHandoffSendResult> DriveWorldHandoffAsync(BackupConfig config, HistoryRuntime runtime, Guid id, CancellationToken token)
    {
        var intent = runtime.HandoffSends.Require(id);
        try
        {
            if (intent.IsTerminal) return await FinalizeWorldHandoffAsync(config, runtime, intent, CancellationToken.None).ConfigureAwait(false);
            if (intent.ReceiptBytes is not null)
            {
                var prior = await ReadWorldHandoffReceiptAsync(runtime, intent, token).ConfigureAwait(false);
                if (prior != HistoryHandoffReceiptDecision.Missing)
                    return await RecordWorldHandoffDecisionAsync(config, runtime, intent, prior).ConfigureAwait(false);
            }
            config = RecheckPublicationTarget(intent.Target);
            if (intent.Phase is HistoryHandoffSendPhase.Capturing or HistoryHandoffSendPhase.LocalCommitPrepared)
                intent = await PrepareLocalWorldHandoffAsync(config, runtime, intent, token).ConfigureAwait(false);
            if (intent.Phase == HistoryHandoffSendPhase.LocalCommitPrepared)
                return WorldHandoffResult(runtime, intent, "[handoff.local-commit-pending] Recover the local capture before sending.");
            var selection = intent.Selection ?? throw new InvalidDataException("The handoff has no selected checkpoint.");
            var pack = await ReadWorldHandoffPackAsync(runtime, selection, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("[handoff.local-commit-pending] The selected local Pack is missing.");
            await VerifyLocalWorldHandoffAsync(config, runtime, intent, token).ConfigureAwait(false);
            HistoryCloudJob job;
            await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
            {
                job = runtime.CloudJobs.RegisterHandoff(pack.Pack, intent.Target, selection.RepresentationId, id);
                if (job is { Phase: CloudJobPhase.Canceled, Protection: CloudProtectionDisposition.Held })
                    CloudJobAttempt.RequestRetry(runtime.CloudJobs, job, NotificationOrigins, DateTimeOffset.UtcNow);
            }
            if (job.Phase != CloudJobPhase.Succeeded)
            {
                var uploaded = await ExecuteCloudJobAsync(runtime, job, token).ConfigureAwait(false);
                if (!uploaded.Complete)
                {
                    var current = runtime.CloudJobs.Read().Jobs.Single(value => value.JobId == job.JobId);
                    return WorldHandoffResult(runtime, intent, current.Diagnostic, uploaded.Canceled || token.IsCancellationRequested);
                }
                job = runtime.CloudJobs.Read().Jobs.Single(value => value.JobId == job.JobId);
            }
            return await VerifyAndPublishWorldHandoffAsync(config, runtime, intent, job, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return WorldHandoffResult(runtime, runtime.HandoffSends.Require(id), "", true); }
        catch (StoppedSourceProtectionException error)
        { return WorldHandoffResult(runtime, runtime.HandoffSends.Require(id),
            error.Diagnostics.FirstOrDefault(item => item.Code.StartsWith("minerewind.stopped_source_", StringComparison.Ordinal))?.Code ?? error.Code); }
        catch (Exception error) when (error is IOException or InvalidDataException or HistoryCommitConflictException or InvalidOperationException or TimeoutException)
        { return WorldHandoffResult(runtime, runtime.HandoffSends.Require(id), CloudCommandSecurity.Redact(error.Message), token.IsCancellationRequested); }
    }

    private static async Task<HistoryHandoffSendIntent> PrepareLocalWorldHandoffAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffSendIntent intent, CancellationToken token)
    {
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token).ConfigureAwait(false);
        if (intent.Phase == HistoryHandoffSendPhase.LocalCommitPrepared)
        {
            var selection = intent.Selection!;
            if (await ReadWorldHandoffPackAsync(runtime, selection, token).ConfigureAwait(false) is not null)
            {
                await using var committed = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
                return runtime.HandoffSends.ConfirmLocalCommit(intent.ReceiptId);
            }
            var transactionExists = runtime.Repository.Journals.EnumerateJournalPaths().Select(runtime.Repository.Journals.Load)
                .Any(journal => journal.TransactionId == selection.TransactionId);
            if (transactionExists) return intent;
            // An interrupted preparation can be repeated only from the same reviewed local anchor.
            var reviewed = await NativeHistoryApplicationService.ReviewWorldHandoffAsync(config, runtime, intent.Basis.SourceId,
                intent.Basis.BranchId, intent.Basis.MergedUpdate, token, intent.Basis.ReviewedMergeRepresentationId).ConfigureAwait(false);
            if (reviewed != intent.Basis) return intent;
            await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
                intent = runtime.HandoffSends.ResetUncommittedSelection(intent.ReceiptId);
        }
        await NativeHistoryApplicationService.CaptureWorldHandoffAsync(config, runtime, intent, operation, token).ConfigureAwait(false);
        intent = runtime.HandoffSends.Require(intent.ReceiptId);
        if (intent.Phase == HistoryHandoffSendPhase.LocalCommitPrepared && await ReadWorldHandoffPackAsync(runtime, intent.Selection!, token).ConfigureAwait(false) is not null)
        {
            await using var committed = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
            return runtime.HandoffSends.ConfirmLocalCommit(intent.ReceiptId);
        }
        return intent;
    }

    private static async Task<HistoryPackReadResult?> ReadWorldHandoffPackAsync(HistoryRuntime runtime, HistoryHandoffSendSelection selection,
        CancellationToken token)
    {
        var packs = await runtime.Repository.ReadAllPacksAsync(token).ConfigureAwait(false);
        var pack = packs.SingleOrDefault(value => value.Pack.PackId == selection.PackId);
        if (pack is not null && (pack.Pack.TransactionId != selection.TransactionId
            || !pack.Pack.Objects.Any(value => value.Kind == HistoryObjectKinds.BranchUpdate && value.Id == selection.BranchUpdateId.ToString())))
            throw new InvalidDataException("The durable local Pack differs from the selected handoff.");
        return pack;
    }

    private static async Task VerifyLocalWorldHandoffAsync(BackupConfig config, HistoryRuntime runtime, HistoryHandoffSendIntent intent, CancellationToken token)
    {
        var selection = intent.Selection!;
        await runtime.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
        var update = (await runtime.Query.GetAllBranchUpdatesAsync(token).ConfigureAwait(false)).SingleOrDefault(item => item.UpdateId == selection.BranchUpdateId);
        var checkpoint = await runtime.Query.GetCheckpointAsync(selection.CheckpointId, token).ConfigureAwait(false);
        var version = await runtime.Query.GetVersionAsync(selection.VersionId, token).ConfigureAwait(false);
        if (update is null || update.SourceId != intent.Basis.SourceId || update.BranchId != selection.BranchId
            || update.TargetCheckpointId != selection.CheckpointId || update.IsDeleted || checkpoint is null || checkpoint.VersionId != selection.VersionId
            || checkpoint.SourceId != intent.Basis.SourceId
            || version is not { CaptureScope: CaptureScope.FullSource, BoundaryConfidence: HistoricalBoundaryConfidence.Known }
            || version.SourceId != intent.Basis.SourceId || version.EffectiveSourceBoundaryFingerprint != intent.Basis.BoundaryFingerprint)
            throw new InvalidDataException("[handoff.capture-incomplete] The local checkpoint no longer matches the selected Source.");
        var graph = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
        var closure = HistoryRetentionGraph.DependencyFirst(graph, [selection.RepresentationId]);
        if (!closure.SequenceEqual(selection.Closure) || closure.Any(id => graph[id].Fidelity != MaterializationFidelity.Exact))
            throw new InvalidDataException("[handoff.capture-incomplete] The selected complete closure changed.");
        var engine = HistoryRepresentationRuntimeFactory.Create(config, runtime);
        var proof = await engine.AssessVersionAsync(selection.VersionId, closure.Select(id => graph[id]).ToArray(),
            await NativeHistoryApplicationService.BuildEnvironmentAsync(runtime, token).ConfigureAwait(false), AssessmentDepth.Deep,
            MaterializationFidelity.Exact, token).ConfigureAwait(false);
        if (proof.Readiness != HistoryReadiness.Ready || proof.Selected?.RepresentationId != selection.RepresentationId)
            throw new InvalidDataException("[handoff.capture-incomplete] The selected closure could not be deeply verified on this device.");
    }

    private static async Task<WorldHandoffSendResult> VerifyAndPublishWorldHandoffAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffSendIntent intent, HistoryCloudJob job, CancellationToken token)
    {
        await CommandSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = RecheckPublicationTarget(intent.Target);
            var prepared = await PrepareConnectionAsync(current, token).ConfigureAwait(false);
            using var dependency = await AcquireHistoryDependencyAsync(prepared, token).ConfigureAwait(false);
            using var context = CreateBoundConnection(prepared) ?? throw new InvalidOperationException(I18n.GetString("CloudSetup_ExplicitConfigRequired"));
            context.TargetGuard = () => RecheckPublicationTarget(intent.Target);
            var transport = new RcloneNativeHistoryTransport(context, prepared.Cloud.TimeoutSeconds);
            var selection = intent.Selection!;
            var receipt = intent.ReceiptBytes is { } existing ? DecodeWorldHandoffReceipt(runtime, intent, existing)
                : new HistoryHandoffReceipt(1, intent.ReceiptId, runtime.ConfigId, intent.Basis.SourceId, selection.BranchId,
                    selection.BranchUpdateId, selection.CheckpointId, selection.VersionId, selection.RepresentationId, intent.DeviceId,
                    intent.DeviceAlias, DateTimeOffset.UtcNow, selection.Observations);
            var canonical = intent.ReceiptBytes ?? HistoryHandoffReceiptCodec.Encode(receipt);
            if (intent.ReceiptBytes is null)
            {
                await using var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
                intent = runtime.HandoffSends.PrepareReceipt(intent.ReceiptId, canonical);
            }
            var decision = await HistoryHandoffReceiptDelivery.PublishAsync(canonical, ct => transport.ReadHandoffReceiptAsync(receipt, ct),
                ct => VerifyRemoteWorldHandoffClosureAsync(runtime, current, intent, job, transport, context, ct),
                (bytes, ct) => transport.WriteHandoffReceiptOnceAsync(receipt, bytes, ct), token).ConfigureAwait(false);
            if (decision == HistoryHandoffReceiptDecision.Missing && token.IsCancellationRequested)
                return WorldHandoffResult(runtime, intent, "", true);
            return await RecordWorldHandoffDecisionAsync(config, runtime, intent, decision).ConfigureAwait(false);
        }
        finally { CommandSemaphore.Release(); }
    }

    private static async Task VerifyRemoteWorldHandoffClosureAsync(HistoryRuntime runtime, BackupConfig config, HistoryHandoffSendIntent intent,
        HistoryCloudJob job, RcloneNativeHistoryTransport transport, RcloneExecutionContext context, CancellationToken token)
    {
        try
        {
            var selection = intent.Selection!;
            var graph = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
            var root = job.PublishedRepresentations.SingleOrDefault(value => value.RepresentationId == selection.RepresentationId);
            if (root is null || !selection.Closure.ToHashSet().SetEquals(job.PublishedRepresentations.Select(value => value.RepresentationId)))
                throw new InvalidDataException("[handoff.remote-closure-unverified] Upload did not cover every selected representation.");
            var cache = new HistoryManagedOfflineCache(runtime, transport, () => Plugins.V3.NativeArtifactHostService.Store(config), config.Id);
            if (!await cache.CanRetrieveClosureAsync(graph[selection.RepresentationId], graph, root.ReplicaId,
                transport.VerifyReplicaContentAsync, transport.VerifyObjectContentAsync, token,
                job.PublishedRepresentations.ToDictionary(value => value.RepresentationId, value => value.ReplicaId)).ConfigureAwait(false))
                throw new InvalidDataException("[handoff.remote-closure-unverified] Remote content did not match the whole selected closure.");
            var publication = new HistoryCloudPublicationService(runtime, transport, context.IsDirectWebDav);
            await publication.VerifyPublishedAsync(intent.Target, selection.PackId, [], token).ConfigureAwait(false);
            context.RequireUnchanged();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException)
        {
            await using var gate = await runtime.MutationGate.EnterAsync(CancellationToken.None).ConfigureAwait(false);
            var current = runtime.CloudJobs.Read().Jobs.Single(value => value.JobId == job.JobId);
            if (current is { Phase: CloudJobPhase.Succeeded, Protection: CloudProtectionDisposition.Held })
                runtime.CloudJobs.Update(current with { Phase = CloudJobPhase.RetryableFailure, Diagnostic = "handoff.remote-closure-unverified" });
            throw;
        }
    }

    private static async Task<HistoryHandoffReceiptDecision> ReadWorldHandoffReceiptAsync(HistoryRuntime runtime,
        HistoryHandoffSendIntent intent, CancellationToken token)
    {
        if (!IsFrozenTargetCurrent(intent.Target, out var current) || current is null)
            throw RcloneConnectionDiagnostics.InvalidFailure("cloud.target-changed", "CloudJob_TargetChanged");
        var prepared = await PrepareConnectionAsync(current, token).ConfigureAwait(false);
        using var dependency = await AcquireHistoryDependencyAsync(prepared, token).ConfigureAwait(false);
        using var context = CreateBoundConnection(prepared) ?? throw new InvalidOperationException(I18n.GetString("CloudSetup_ExplicitConfigRequired"));
        context.TargetGuard = () => RequireOfflineConnection(intent.Target);
        var canonical = intent.ReceiptBytes!;
        var receipt = DecodeWorldHandoffReceipt(runtime, intent, canonical);
        return HistoryHandoffReceiptDelivery.Compare(await new RcloneNativeHistoryTransport(context, prepared.Cloud.TimeoutSeconds)
            .ReadHandoffReceiptAsync(receipt, token).ConfigureAwait(false), canonical);
    }

    private static async Task<WorldHandoffSendResult> RecordWorldHandoffDecisionAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffSendIntent intent, HistoryHandoffReceiptDecision decision)
    {
        await using (var gate = await runtime.MutationGate.EnterAsync(CancellationToken.None).ConfigureAwait(false))
            intent = runtime.HandoffSends.ResolveReceipt(intent.ReceiptId, decision);
        return intent.IsTerminal ? await FinalizeWorldHandoffAsync(config, runtime, intent, CancellationToken.None).ConfigureAwait(false)
            : WorldHandoffResult(runtime, intent, decision == HistoryHandoffReceiptDecision.Conflict ? "handoff.receipt-conflict" : "handoff.receipt-pending");
    }

    private static async Task<WorldHandoffSendResult> FinalizeWorldHandoffAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffSendIntent intent, CancellationToken token)
    {
        if (intent.Selection is not null)
        {
            await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
            {
                var job = runtime.CloudJobs.Read().Jobs.SingleOrDefault(value => value.JobId == intent.JobId && value.IsHandoff);
                if (job?.Protection == CloudProtectionDisposition.Held)
                    runtime.CloudJobs.Update(job with
                    {
                        Phase = intent.Phase == HistoryHandoffSendPhase.Published ? CloudJobPhase.Succeeded : CloudJobPhase.Canceled,
                        Protection = intent.Phase == HistoryHandoffSendPhase.Published ? CloudProtectionDisposition.Released : CloudProtectionDisposition.Abandoned
                    });
            }
            try { await CompleteNativeJobTransfersAsync(config, runtime, intent.JobId, token).ConfigureAwait(false); }
            catch (Exception error) { LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(CloudSyncService)); }
        }
        return WorldHandoffResult(runtime, intent, "");
    }

    private static WorldHandoffSendResult WorldHandoffResult(HistoryRuntime runtime, HistoryHandoffSendIntent intent, string diagnostic, bool canceled = false)
        => new(intent.ReceiptId, intent.Phase switch
        {
            HistoryHandoffSendPhase.Capturing => WorldHandoffSendState.AwaitingCapture,
            HistoryHandoffSendPhase.ReceiptPending => WorldHandoffSendState.AwaitingReceipt,
            HistoryHandoffSendPhase.Published => WorldHandoffSendState.Published,
            HistoryHandoffSendPhase.Conflict => WorldHandoffSendState.Conflict,
            HistoryHandoffSendPhase.Abandoned => WorldHandoffSendState.Abandoned,
            _ => WorldHandoffSendState.AwaitingPublication
        }, intent.Phase == HistoryHandoffSendPhase.Published ? DecodeWorldHandoffReceipt(runtime, intent, intent.ReceiptBytes!) : null, diagnostic, canceled);

    private static HistoryHandoffReceipt DecodeWorldHandoffReceipt(HistoryRuntime runtime, HistoryHandoffSendIntent intent, byte[] bytes)
        => HistoryHandoffReceiptCodec.Decode(bytes, runtime.ConfigId, intent.Basis.SourceId, intent.Selection!.BranchId, intent.ReceiptId);

    private static FileStream EnterWorldHandoffAttempt(HistoryRuntime runtime, Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Handoff receipt identity is required.", nameof(id));
        var directory = Path.Combine(runtime.Repository.Paths.LocalStateRoot, "handoff-attempts");
        HostArtifactWorkspace.CreatePrivateDirectory(directory);
        return new(Path.Combine(directory, id.ToString("N") + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
    }

    private static Guid GetHandoffDeviceId()
    {
        lock (WorldHandoffDeviceGate)
        {
            var path = Path.Combine(ConfigService.ConfigDirectory, "local-state", "handoff-device-id");
            if (File.Exists(path))
            {
                if (new FileInfo(path).Length != 32 || !Guid.TryParseExact(File.ReadAllText(path), "N", out var existing) || existing == Guid.Empty)
                    throw new InvalidDataException("The installation's handoff identity is invalid.");
                return existing;
            }
            var generated = Guid.NewGuid();
            AtomicFileService.Write(path, stream => stream.Write(System.Text.Encoding.ASCII.GetBytes(generated.ToString("N"))));
            return generated;
        }
    }
}
