using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel
{
    private Task ManageOfflineVersionCommandAsync(NativeHistoryVersionViewItem? item, CancellationToken token)
        => item is null ? Task.CompletedTask
            : ExecuteOperationAsync("offline version", ct => PrepareOfflineVersionCoreAsync(item, keep: true, ct), token);

    private async Task PrepareOfflineVersionCoreAsync(NativeHistoryVersionViewItem item, bool keep, CancellationToken token)
    {
        if (_currentConfig is not { } config) return;
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token);
        var service = CloudSyncService.CreateOfflineCopyService(config, runtime);
        var existing = runtime.Offline.Read().Pins.SingleOrDefault(pin => pin.VersionId == item.VersionId);
        var title = I18n.GetString(keep ? "HistoryOffline_VersionTitle" : "HistoryOffline_DownloadTitle");
        var plan = await service.PreviewAsync(item.VersionId, token);
        var preview = plan is null ? I18n.GetString("HistoryOffline_Unavailable")
            : I18n.Format("HistoryOffline_Preview", item.AutomationIdentity, plan.Closure.Length, plan.Missing.Length,
                plan.EstimatedBytes is { } bytes ? OfflineBytes(bytes) : I18n.GetString("HistoryOffline_UnknownSize"));
        if (keep && existing is { Explicit: true })
        {
            var message = I18n.Format("HistoryOffline_StopVersionPrompt", OfflineStatusText(existing.Status)) + "\n\n" + preview;
            var decision = await _interactions.ChooseAsync(new(title, message, [],
                plan is null ? I18n.GetString("HistoryOffline_StopVersion") : I18n.GetString("HistoryOffline_Download"),
                plan is null ? null : I18n.GetString("HistoryOffline_StopVersion")), token);
            if (decision.Outcome == HistoryInteractionOutcome.Secondary
                || decision.Outcome == HistoryInteractionOutcome.Primary && plan is null)
            {
                await runtime.Offline.UnpinAsync(item.VersionId, token);
                await RefreshCurrentHistoryAsync(token);
                return;
            }
            if (decision.Outcome != HistoryInteractionOutcome.Primary) return;
        }
        else if (plan is null)
        {
            _interactions.Notify(HistoryNotificationKind.Warning, preview);
            return;
        }
        else if (!await _interactions.ConfirmAsync(title,
            keep ? preview + "\n\n" + I18n.GetString("HistoryOffline_LocalPolicy") : preview,
            I18n.GetString(keep ? "HistoryOffline_Keep" : "HistoryOffline_Download"), cancellationToken: token)) return;

        HistoryOfflineStatus status;
        try { status = await CloudSyncService.PrepareOfflineVersionAsync(config, runtime, plan!, keep ? true : null, token); }
        catch (IOException error) when (error.Message.Contains("Insufficient temporary space", StringComparison.OrdinalIgnoreCase))
        {
            _interactions.Notify(HistoryNotificationKind.Warning, I18n.GetString("HistoryOffline_InsufficientSpace"));
            return;
        }
        _interactions.Notify(status == HistoryOfflineStatus.Ready ? HistoryNotificationKind.Success : HistoryNotificationKind.Warning,
            OfflineStatusText(status));
        await RefreshCurrentHistoryAsync(token);
    }

    private Task SetOfflineSourceCommandAsync(CancellationToken token)
        => ExecuteOperationAsync("offline source", async ct =>
        {
            if (_currentConfig is not { } config || _currentFolder is not { } folder || !Guid.TryParse(folder.Id, out var id)) return;
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, ct);
            var source = new SourceId(id);
            var enabled = runtime.Offline.Read().Sources.Contains(source);
            if (!await _interactions.ConfirmAsync(I18n.GetString("HistoryOffline_SourceTitle"),
                I18n.Format(enabled ? "HistoryOffline_SourceOff" : "HistoryOffline_SourceOn", folder.DisplayName),
                I18n.GetString(enabled ? "HistoryOffline_SourceStop" : "HistoryOffline_SourceStart"), cancellationToken: ct)) return;
            await runtime.Offline.SetSourceAsync(source, !enabled, ct);
            if (!enabled) CloudSyncService.ResumeOfflineCopies(config);
            await RefreshCurrentHistoryAsync(ct);
        }, token);

    private Task ReleaseOfflineCacheCommandAsync(CancellationToken token)
        => ExecuteOperationAsync("offline cache release", async ct =>
        {
            if (_currentConfig is not { } config || !await _interactions.ConfirmAsync(I18n.GetString("HistoryOffline_ReleaseTitle"),
                I18n.GetString("HistoryOffline_ReleasePrompt"), I18n.GetString("HistoryOffline_Release"), cancellationToken: ct)) return;
            var result = await CloudSyncService.ReleaseOfflineCacheAsync(config, ct);
            _interactions.Notify(HistoryNotificationKind.Info,
                I18n.Format("HistoryOffline_ReleaseResult", result.Removed, OfflineBytes(result.Bytes), result.Retained));
            await RefreshCurrentHistoryAsync(ct);
        }, token);

    internal static string OfflineStatusText(HistoryOfflineStatus status) => I18n.GetString("HistoryOffline_Status" + status);
    private static string OfflineBytes(long bytes) => UserDisplayFormatter.Number(bytes / (1024d * 1024d), 2) + " MiB";
}
