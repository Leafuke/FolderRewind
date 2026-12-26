using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Services.Plugins.V3;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    internal static bool CanContinueInNewHandoffLocation(PreparedHandoff prepared)
        => prepared.Status == HistoryOfflineStatus.Ready && prepared.Review.Candidate.IsCurrent
            && prepared.Review.Readiness is (HandoffReceiveReadiness.Apply or HandoffReceiveReadiness.LocalIdentityUnproven)
            && HasComparableWorldEvidence(prepared.Review.Candidate.Receipt);

    internal static async Task<HandoffApplyResult> ContinueHandoffInNewLocationAsync(BackupConfig config, PreparedHandoff prepared,
        string destination, CancellationToken token)
    {
        NativeHostMutationContext.ThrowIfNestedMutation();
        if (!CanContinueInNewHandoffLocation(prepared)) throw ChangedHandoffLocation();
        var review = prepared.Review;
        var receipt = review.Candidate.Receipt;
        RequireHandoffConfig(config, review.ConfigSignature, review.Target);
        using var remote = await CloudSyncService.OpenHandoffReaderAsync(config, review.Target, token).ConfigureAwait(false);
        var fresh = await remote.ReadFreshHandoffAsync(review.Candidate, requireSameTips: true, token).ConfigureAwait(false);
        var runtime = prepared.Runtime;
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token).ConfigureAwait(false);
        RequireHandoffConfig(config, review.ConfigSignature, review.Target);
        var folder = config.SourceFolders.Single(item => Source(item) == receipt.SourceId);
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        if (binding.Boundary.Fingerprint != fresh.Candidate.Checkpoint.EffectiveSourceBoundaryFingerprint)
            throw new InvalidOperationException(I18n.GetString("HistoryHandoff_BoundaryChanged"));
        var load = await runtime.WorkspaceStore.LoadAsync(token).ConfigureAwait(false);
        if (load.Status is not (DeviceLocalStateStatus.Valid or DeviceLocalStateStatus.Missing) || !SameWorkspace(load.Value, review.Workspace))
            throw ChangedHandoffLocation();

        destination = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(destination) ?? throw ChangedHandoffLocation();
        using var parentLease = new WindowsPhysicalDirectoryLease(parent);
        var parentDirectory = WorkspaceSourceDirectory.FromIdentity(parent, parentLease.PhysicalPath, parentLease.Identity);
        var intent = new HistoryHandoffNewLocationIntent(1, Guid.NewGuid(), receipt, review.Target, review.Candidate.ReceiptSha256,
            review.Candidate.HistorySha256, load.Value ?? new HistoryWorkspace(runtime.ConfigId, 0, []), load.Value is null,
            parentDirectory, destination, Path.GetFullPath(folder.Path), config.ConfigRevision, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        RequireVacantHandoffPath(config, intent);
        HistoryHandoffNewLocationState.Create(intent);
        return await ApplyNewHandoffInsideOperationAsync(config, runtime, fresh.Candidate, intent, remote, operation, token).ConfigureAwait(false);
    }

    internal static async Task<HandoffApplyResult> ResumeHandoffNewLocationAsync(BackupConfig config, bool revert, CancellationToken token)
    {
        NativeHostMutationContext.ThrowIfNestedMutation();
        var intent = HistoryHandoffNewLocationState.Read(config.Id) ?? throw ChangedHandoffLocation();
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        await using (var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token).ConfigureAwait(false))
        {
            var terminal = await SettleNewHandoffLocationAsync(config, runtime, intent, operation, revert, token).ConfigureAwait(false);
            if (terminal is not null) return terminal;
        }

        using var remote = await CloudSyncService.OpenHandoffReaderAsync(config, intent.Target, token).ConfigureAwait(false);
        var observed = await remote.ReadHandoffAsync(intent.Receipt, token).ConfigureAwait(false);
        RequireRecordedHandoff(intent, observed.Candidate);
        var folder = config.SourceFolders.Single(item => Source(item) == intent.Receipt.SourceId);
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        var review = new HandoffReceiveReview(intent.Target, observed.Candidate, NativeHistoryConfigLease.Signature(config), binding,
            (await runtime.WorkspaceStore.LoadAsync(token).ConfigureAwait(false)).Value, HandoffReceiveReadiness.LocalIdentityUnproven);
        using var prepared = await DownloadHandoffAsync(config, review, null, token).ConfigureAwait(false);
        if (prepared.Status != HistoryOfflineStatus.Ready)
            return new(HandoffApplyStatus.RecoveryRequired, I18n.GetString("HistoryOffline_Status" + prepared.Status));
        await using var resumed = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token).ConfigureAwait(false);
        return await ApplyNewHandoffInsideOperationAsync(config, runtime, observed.Candidate, intent, remote, resumed, token).ConfigureAwait(false);
    }

    private static async Task<HandoffApplyResult> ApplyNewHandoffInsideOperationAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffCandidate candidate, HistoryHandoffNewLocationIntent intent, CloudSyncService.HandoffReadSession remote,
        NativeHistoryConfigurationOperationGate.Lease operation, CancellationToken token)
    {
        var terminal = await SettleNewHandoffLocationAsync(config, runtime, intent, operation, revert: false, token).ConfigureAwait(false);
        if (terminal is not null) return terminal;
        using var parentLease = new WindowsPhysicalDirectoryLease(intent.Parent.LogicalPath);
        RequireVacantHandoffPath(config, intent);
        var receipt = intent.Receipt;
        if (!HistoryStoppedSourceProtection.IsAvailable(PluginV3RuntimeService.Runtime, PluginV3ModelMapper.ToKind(config)))
            return new(HandoffApplyStatus.RecoveryRequired, I18n.GetString("OperationDiagnostic_StoppedSourceProtectionUnavailable"));
        if (config.ConfigRevision == intent.OldRevision)
            config = await CommitHandoffLocationAsync(config, intent, operation, revert: false, token).ConfigureAwait(false);

        var workspace = (await runtime.WorkspaceStore.LoadAsync(token).ConfigureAwait(false)).Value;
        if (workspace is null && intent.InitializeWorkspace)
        {
            await using var mutation = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
            await runtime.WorkspaceStore.SaveAsync(intent.ExpectedWorkspace, HistoryWorkspaceStore.MissingRevision, token).ConfigureAwait(false);
            workspace = intent.ExpectedWorkspace;
        }
        if (workspace is null || !HistoryWorkspace.StateEquals(workspace, intent.ExpectedWorkspace)) throw ChangedHandoffLocation();

        var signature = NativeHistoryConfigLease.Signature(config);
        var folder = config.SourceFolders.Single(item => Source(item) == receipt.SourceId);
        if (!WorkspaceSourceDirectory.SamePath(intent.NewPath, folder.Path)) throw ChangedHandoffLocation();
        // The provider cannot classify a world at a vacant path. Use the already verified original binding and receipt's boundary
        // during staging, then verify the provider's boundary on the actual published world before ordinary writes become available.
        var binding = new HistoryRestoreSourceBinding(receipt.SourceId, intent.NewPath, candidate.Checkpoint.EffectiveSourceBoundary);

        async Task RequireBeforeWrite(CancellationToken ct)
        {
            RequireHandoffConfig(config, signature, intent.Target);
            var confirmed = await remote.ReadFreshHandoffAsync(candidate, requireSameTips: true, ct).ConfigureAwait(false);
            RequireRecordedHandoff(intent, confirmed.Candidate);
            RequireVacantHandoffPath(config, intent);
        }
        var restore = CreateRestoreService(config, runtime, expectedSignature: signature, targetVolumeRestore: true,
            publishNewSourceDirectory: true, confirmedRepresentation: (receipt.VersionId, receipt.RepresentationId),
            validateNewTargetBeforeWrite: RequireBeforeWrite);
        restore.ExistingOperation = operation;
        var checkout = new HistoryCheckoutService(runtime, restore);
        var result = await checkout.CheckoutAsync(receipt.BranchUpdateId, [binding], workspace,
            HistoryCheckoutProtectionMode.DiscardCurrentChanges, token).ConfigureAwait(false);
        if (!result.Succeeded) return new(HandoffApplyStatus.RecoveryRequired, result.Diagnostic);
        var updated = await RequireWorkspaceAsync(runtime, CancellationToken.None).ConfigureAwait(false);
        if (!HasCommittedNewLocation(config, intent, updated) || !await CommittedBoundaryMatchesAsync(config, folder, intent, token).ConfigureAwait(false))
            return new(HandoffApplyStatus.RecoveryRequired, I18n.GetString("HistoryHandoff_NewBindingPending"));
        HistoryHandoffNewLocationState.Complete(intent);
        result = await FinishRestoreMaintenanceAsync(config, runtime, result, operation, signature, CancellationToken.None).ConfigureAwait(false);
        return new(HandoffApplyStatus.Applied, result.PostActionDiagnostic);
    }

    private static async Task<HandoffApplyResult?> SettleNewHandoffLocationAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryHandoffNewLocationIntent intent, NativeHistoryConfigurationOperationGate.Lease operation, bool revert, CancellationToken token)
    {
        if (HistoryHandoffNewLocationState.Read(config.Id)?.IntentId != intent.IntentId) throw ChangedHandoffLocation();
        var current = ConfigService.CurrentConfig.BackupConfigs.Single(item => intent.Receipt.ConfigId.Matches(item.Id));
        if (NativeHistoryConfigLease.Signature(current) != NativeHistoryConfigLease.Signature(config)) throw ChangedHandoffLocation();
        var folder = current.SourceFolders.Single(item => Source(item) == intent.Receipt.SourceId);
        var old = current.ConfigRevision == intent.OldRevision && WorkspaceSourceDirectory.SamePath(intent.OldPath, folder.Path);
        var bound = current.ConfigRevision == intent.NewRevision && WorkspaceSourceDirectory.SamePath(intent.NewPath, folder.Path);
        var reverted = current.ConfigRevision == intent.RevertRevision && WorkspaceSourceDirectory.SamePath(intent.OldPath, folder.Path);
        if (!old && !bound && !reverted) throw ChangedHandoffLocation();

        var recovery = CreateRestoreService(current, runtime, targetVolumeRestore: true);
        await recovery.RecoverInsideConfigurationAsync(operation, token).ConfigureAwait(false);
        var load = await runtime.WorkspaceStore.LoadAsync(token).ConfigureAwait(false);
        if (bound && load.Value is { } applied && HasCommittedNewLocation(current, intent, applied))
        {
            if (!await CommittedBoundaryMatchesAsync(current, folder, intent, token).ConfigureAwait(false))
                return new(HandoffApplyStatus.RecoveryRequired, I18n.GetString("HistoryHandoff_BoundaryChanged"));
            HistoryHandoffNewLocationState.Complete(intent);
            return new(HandoffApplyStatus.Applied);
        }
        if (load.Status is not (DeviceLocalStateStatus.Valid or DeviceLocalStateStatus.Missing)
            || !(load.Value is null && intent.InitializeWorkspace || SameWorkspace(load.Value, intent.ExpectedWorkspace)))
            throw ChangedHandoffLocation();
        if (!revert && !reverted) return null;
        if (bound) _ = await CommitHandoffLocationAsync(current, intent, operation, revert: true, token).ConfigureAwait(false);
        HistoryHandoffNewLocationState.Complete(intent);
        return new(HandoffApplyStatus.BindingReverted);
    }

    private static Task<BackupConfig> CommitHandoffLocationAsync(BackupConfig config, HistoryHandoffNewLocationIntent intent,
        NativeHistoryConfigurationOperationGate.Lease operation, bool revert, CancellationToken token)
        => UiDispatcherService.RunOnUiAsync(async () =>
        {
            void Verify()
            {
                if (HistoryHandoffNewLocationState.Read(config.Id)?.IntentId != intent.IntentId) throw ChangedHandoffLocation();
                if (!revert) RequireVacantHandoffPath(config, intent);
            }
            var permit = new ConfirmedHandoffSourceBinding(intent, revert, Verify);
            var draft = new ConfigSettingsDraftService(config);
            draft.Draft.SourceFolders.Single(folder => Source(folder) == intent.Receipt.SourceId).Path = permit.Path;
            var saved = await draft.CommitHandoffSourceAsync(permit, operation, token);
            if (!saved.Success) throw ChangedHandoffLocation();
            var committed = ConfigService.CurrentConfig.BackupConfigs.Single(item => intent.Receipt.ConfigId.Matches(item.Id));
            if (committed.ConfigRevision != permit.Revision || committed.SourceFolders.Count(permit.IsSource) != 1) throw ChangedHandoffLocation();
            return committed;
        });

    private static void RequireVacantHandoffPath(BackupConfig config, HistoryHandoffNewLocationIntent intent)
    {
        if (WorkspaceSourceDirectory.SamePath(intent.OldPath, intent.NewPath)
            || intent.ExpectedWorkspace.GetSourceState(intent.Receipt.SourceId).ExactDirectory is { } baseline
                && WorkspaceSourceDirectory.SamePath(baseline.LogicalPath, intent.NewPath)
            || !intent.Parent.Matches(WorkspaceSourceDirectory.TryRead(intent.Parent.LogicalPath))) throw ChangedHandoffLocation();
        var protectedRoots = ConfigService.CurrentConfig.BackupConfigs.SelectMany(project => project.SourceFolders
            .Where(folder => project.Id != config.Id || !Guid.TryParse(folder.Id, out var id) || id != intent.Receipt.SourceId.Value
                || !WorkspaceSourceDirectory.SamePath(folder.Path, intent.NewPath))
            .Select(folder => folder.Path).Append(project.DestinationPath)).Where(Path.IsPathFullyQualified)
            .Append(intent.OldPath).Append(ConfigService.ConfigDirectory).Append(AppRuntimeInfo.ApplicationBaseDirectory).ToArray();
        HistoryVersionExportService.RequireDestination(intent.NewPath, protectedRoots);
        try { _ = File.GetAttributes(intent.NewPath); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (intent.Parent.Matches(WorkspaceSourceDirectory.TryRead(intent.Parent.LogicalPath))) return;
        }
        throw ChangedHandoffLocation();
    }

    private static bool HasCommittedNewLocation(BackupConfig config, HistoryHandoffNewLocationIntent intent, HistoryWorkspace workspace)
    {
        var receipt = intent.Receipt;
        var source = workspace.GetSourceState(receipt.SourceId);
        return config.ConfigRevision == intent.NewRevision && workspace.StateRevision == intent.ExpectedWorkspace.StateRevision + 1
            && source.Relation == WorkspaceBaselineRelation.Exact && source.ActiveBranchId == receipt.BranchId
            && source.ActiveBranchUpdateId == receipt.BranchUpdateId && source.CheckpointAncestryAnchorId == receipt.CheckpointId
            && source.BaseVersionId == receipt.VersionId && source.ExactDirectory?.Matches(WorkspaceSourceDirectory.TryRead(intent.NewPath)) == true;
    }

    private static bool SameWorkspace(HistoryWorkspace? left, HistoryWorkspace? right)
        => left is null ? right is null : right is not null && HistoryWorkspace.StateEquals(left, right);

    private static async Task<bool> CommittedBoundaryMatchesAsync(BackupConfig config, ManagedFolder folder,
        HistoryHandoffNewLocationIntent intent, CancellationToken token)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        var checkpoint = await runtime.Query.GetCheckpointAsync(intent.Receipt.CheckpointId, token).ConfigureAwait(false);
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        return checkpoint is not null && binding.Boundary.Fingerprint == checkpoint.EffectiveSourceBoundaryFingerprint;
    }

    private static void RequireRecordedHandoff(HistoryHandoffNewLocationIntent intent, HistoryHandoffCandidate candidate)
    {
        if (!candidate.IsCurrent || intent.ReceiptSha256 != candidate.ReceiptSha256 || intent.HistorySha256 != candidate.HistorySha256)
            throw ChangedHandoffLocation();
    }

    private static bool HasComparableWorldEvidence(HistoryHandoffReceipt receipt)
        => receipt.Observations.TryGetValue("minecraft.loader", out var loader) && loader == "vanilla"
            && receipt.Observations.TryGetValue("minecraft.modpack", out var modpack) && modpack == "none"
            && receipt.Observations.TryGetValue("minecraft.dataPacks", out var packs) && packs == "vanilla"
            && receipt.Observations.TryGetValue("minecraft.dataVersion", out var version) && int.TryParse(version, out var dataVersion) && dataVersion > 0
            && receipt.Observations.TryGetValue("minecraft.layout", out var layout) && layout is ("legacy" or "namespaced");

    private static InvalidOperationException ChangedHandoffLocation() => new(I18n.GetString("HistoryHandoff_Changed"));
}
