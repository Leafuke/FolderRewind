using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    private sealed record StoppedCheckout(HistoryStoppedRestoreRequirement Requirement,
        NativeHistoryConfigurationOperationGate.Lease Operation, VersionId Version, RepresentationId Representation,
        Func<CancellationToken, Task> ValidateBeforeWrite, Func<CancellationToken, Task> RequireBorrowedOwner);

    internal static HistoryRestoreService CreateStoppedCheckoutService(BackupConfig config, HistoryRuntime runtime,
        NativeHistoryConfigurationOperationGate.Lease operation, HistoryRestoreSourceBinding binding,
        HistoryStoppedSourceProtection owner, VersionId version, RepresentationId representation,
        Func<CancellationToken, Task> revalidateReceipt)
    {
        operation.Require(runtime.ConfigId);
        ArgumentNullException.ThrowIfNull(revalidateReceipt);
        var frozen = PluginV3ModelMapper.ToSnapshot(config);
        var requirement = new HistoryStoppedRestoreRequirement(binding.SourceId, config.Kind.OwnerId, config.Kind.KindId,
            binding.Boundary.Fingerprint, binding.ComparisonRoot, owner.DirectoryIdentity);
        async Task RequireOwner(CancellationToken token) => _ = await owner.RequireAsync(frozen, binding, token).ConfigureAwait(false);
        async Task BeforeWrite(CancellationToken token)
        {
            await revalidateReceipt(token).ConfigureAwait(false);
            await RequireOwner(token).ConfigureAwait(false);
        }
        return CreateRestoreService(config, runtime, targetVolumeRestore: true,
            stopped: new(requirement, operation, version, representation, BeforeWrite, RequireOwner));
    }

    private static async Task<IAsyncDisposable> AcquireStoppedReplayAsync(BackupConfig config,
        HistoryStoppedRestoreRequirement required, StoppedCheckout? checkout, CancellationToken token)
    {
        // Immediate rollback still owns the live lease. A network failure after mutation must
        // not prevent restoring the original files under the same physical protection.
        if (checkout?.Requirement == required)
        {
            await checkout.RequireBorrowedOwner(token).ConfigureAwait(false);
            return BorrowedStoppedLease.Instance;
        }
        var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(item => new HistoryConfigId(config.Id).Matches(item.Id));
        if (current is null || current.Kind.OwnerId != required.KindOwner || current.Kind.KindId != required.Kind)
            throw new IOException("The original stopped-source provider is required to recover this checkout.");
        var folder = current.SourceFolders.SingleOrDefault(item => Source(item) == required.SourceId)
            ?? throw new IOException("The original checkout source is no longer bound.");
        var binding = await BindingAsync(current, folder, token).ConfigureAwait(false);
        if (binding.Boundary.Fingerprint != required.BoundaryFingerprint ||
            !StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(binding.ComparisonRoot)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(required.LogicalPath))))
            throw new IOException("The checkout source binding changed before recovery.");
        return await HistoryStoppedSourceProtection.AcquireAsync(PluginV3RuntimeService.Runtime, Guid.NewGuid(),
            PluginV3ModelMapper.ToSnapshot(current), binding, StoppedSourceOperation.Replay, token, required.Identity).ConfigureAwait(false);
    }

    private sealed class BorrowedStoppedLease : IAsyncDisposable
    {
        internal static BorrowedStoppedLease Instance { get; } = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
