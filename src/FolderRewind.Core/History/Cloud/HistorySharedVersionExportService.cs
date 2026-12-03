using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Cloud;

internal sealed class HistorySharedVersionVerificationException(HistoryOfflineStatus status) : InvalidOperationException(status.ToString())
{
    internal HistoryOfflineStatus Status { get; } = status;
}

internal sealed class HistorySharedVersionExportService(HistoryRuntime runtime, RepresentationRuntime representations,
    Func<CancellationToken, Task<IRepresentationEnvironment>> environment, HistoryOfflineCopyService copies, HistoryManagedOfflineCache cache)
{
    internal async Task ExportAsync(VersionId version, RepresentationId? confirmed, string destination,
        IReadOnlyList<string> protectedRoots, CancellationToken token, Action<RepresentationId, bool>? progress = null)
    {
        HistoryVersionExportService.RequireDestination(destination, protectedRoots);
        var plan = await copies.PreviewAsync(version, token, confirmed).ConfigureAwait(false)
            ?? throw new IOException("[cloud.offline-payload-unavailable] The selected version's closure cannot be retrieved.");
        using var held = await runtime.Offline.HoldAsync(plan.Selected.RepresentationId, token).ConfigureAwait(false);
        var status = await copies.PrepareAsync(plan, persistPin: null, async (source, representation, cancellation) =>
        {
            progress?.Invoke(representation.RepresentationId, false);
            await cache.DownloadAsync(source, representation, cancellation).ConfigureAwait(false);
            progress?.Invoke(representation.RepresentationId, true);
        }, token).ConfigureAwait(false);
        if (status != HistoryOfflineStatus.Ready) throw new HistorySharedVersionVerificationException(status);
        await new HistoryVersionExportService(representations).ExportAsync(version, plan.Closure,
            await environment(token).ConfigureAwait(false), destination, protectedRoots, token,
            HistoryRecoveryPreview.FidelityFor(plan.Version)).ConfigureAwait(false);
    }
}
