using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    internal sealed record WorkingStatePreservationReview(string ConfigSignature, HistoryWorkingStatePreservationPlan History);
    internal sealed record WorkingStatePreservationCapture(string ConfigSignature, HistoryWorkingStatePreservation Intent);

    internal static async Task<WorkingStatePreservationReview?> PlanWorkingStatePreservationAsync(
        BackupConfig config, SourceId source, CancellationToken token)
    {
        var signature = NativeHistoryConfigLease.Signature(config);
        var folder = config.SourceFolders.Single(item => Source(item) == source);
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        var plan = await runtime.Branches.PlanWorkingStatePreservationAsync(new(source,
            new SourceDescriptorSnapshot(folder.DisplayName, binding.ComparisonRoot), binding.Boundary), token).ConfigureAwait(false);
        if (NativeHistoryConfigLease.Signature(config) != signature)
            throw new HistoryCommitConflictException("Configuration changed during preservation review.");
        return plan is null ? null : new(signature, plan);
    }

    internal static Task<HistoryCommitBatch> PreserveWorkingStateAsync(BackupConfig config,
        WorkingStatePreservationReview review, string branchName, CancellationToken token)
        => PreserveWorkingStateCoreAsync(config, review, branchName, null, null, token);

    /// <summary>Borrow the caller's stopped Source and configuration leases through the preservation commit.</summary>
    internal static Task<HistoryCommitBatch> PreserveWorkingStateInsideOperationAsync(BackupConfig config,
        WorkingStatePreservationReview review, string branchName, NativeHistoryConfigurationOperationGate.Lease operation,
        HistoryStoppedSourceProtection stoppedProtection, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(stoppedProtection);
        return PreserveWorkingStateCoreAsync(config, review, branchName, operation, stoppedProtection, token);
    }

    private static async Task<HistoryCommitBatch> PreserveWorkingStateCoreAsync(BackupConfig config,
        WorkingStatePreservationReview review, string branchName, NativeHistoryConfigurationOperationGate.Lease? operation,
        HistoryStoppedSourceProtection? stoppedProtection, CancellationToken token)
    {
        NativeHostMutationContext.ThrowIfNestedMutation();
        if (!review.History.Workspace.ConfigId.Matches(config.Id) || NativeHistoryConfigLease.Signature(config) != review.ConfigSignature)
            throw new HistoryCommitConflictException("Configuration changed after preservation was reviewed.");
        var folder = config.SourceFolders.Single(item => Source(item) == review.History.SourceId);
        var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
        var intent = HistoryBranchService.CreateWorkingStatePreservation(review.History, branchName,
            stoppedProtection is null ? null : async ct =>
            {
                await stoppedProtection.RequireAsync(PluginV3ModelMapper.ToSnapshot(config), binding, ct).ConfigureAwait(false);
            });
        var options = new BackupInvocationOptions
        {
            Source = BackupInvocationSource.Manual,
            PreferApplicationConsistentSnapshot = stoppedProtection is null,
            ForceFullCapture = true
        };
        var result = await BackupService.ExecuteBackupTransactionAsync(config, [folder], options,
            cancellationToken: token, existingOperation: operation, preservation: new(review.ConfigSignature, intent)).ConfigureAwait(false);
        return result.CommittedBatch ?? throw new HistoryCommitConflictException(result.RecoveryMessage ?? result.Diagnostic
            ?? "Working state preservation did not commit an Exact backup.");
    }
}
