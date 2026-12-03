using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel
{
    internal Task RunCloudHistoryAsync(string action)
    {
        if (_currentConfig is not { } project || !CanExecuteOperation()) return Task.CompletedTask;
        return ExecuteOperationAsync("cloud history", async token =>
        {
            CloudSyncService.RequireMigrationCloudPermission(project);
            if (action == "backfill") { await PublishSelectedAsync(project, null, token); return; }
            if (action == "pull")
            {
                var result = await CloudSyncService.DownloadConfigurationHistoryAsync(project);
                _interactions.Notify(result.Success ? HistoryNotificationKind.Success : HistoryNotificationKind.Error, result.Message);
            }
            else
            {
                var target = CloudSyncService.RequirePublicationTarget(project);
                var create = await CloudSyncService.NeedsPublicationInitializationAsync(target, token);
                var detail = I18n.Format(action == "catalog" ? "CloudPublication_CatalogConfirm" : "HistoryCloud_TwoWayConfirm", target.RemoteRoot);
                if (create) detail += "\n" + I18n.GetString("CloudPublication_CreateNotice");
                if (!await _interactions.ConfirmAsync(I18n.GetString("HistoryCloud_Menu.Text"), detail, I18n.GetString("Common_Confirm"), cancellationToken: token)) return;
                await CloudSyncService.PreparePublicationTargetAsync(target, create, token);
                if (action == "catalog")
                {
                    var id = await CloudSyncService.QueueCatalogPublicationAsync(target, token);
                    _interactions.Notify(HistoryNotificationKind.Success, I18n.Format("CloudWizard_JobRegistered", id));
                }
                else
                {
                    if (CloudSyncService.RequirePublicationTarget(project) != target) throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
                    var result = await CloudSyncService.UploadConfigurationHistoryAsync(project, showNotifications: false);
                    _interactions.Notify(result.Success ? HistoryNotificationKind.Success : HistoryNotificationKind.Error, result.Message);
                }
            }
            await RefreshCurrentHistoryAsync(token);
        }, default);
    }

    private async Task<bool> PublishSelectedAsync(BackupConfig project, VersionId? version, CancellationToken token)
    {
        var plan = await CloudSyncService.PreviewBackupPublicationAsync(project, version, token);
        if (plan.Versions.Count == 0) throw new InvalidOperationException(I18n.GetString("CloudPublication_NothingToPublish"));
        var create = await CloudSyncService.NeedsPublicationInitializationAsync(plan.Target, token);
        var summary = CloudSetupViewModel.DescribeBackupPublication(plan, plan.Target.RemoteRoot);
        if (create) summary += "\n" + I18n.GetString("CloudPublication_CreateNotice");
        if (!await _interactions.ConfirmAsync(I18n.GetString("HistoryCloud_UploadTitle"), summary,
            I18n.GetString(create ? "CloudPublication_CreateUpload" : "CloudSetup_Upload.Content"), cancellationToken: token)) return false;
        await CloudSyncService.PreparePublicationTargetAsync(plan.Target, create, token);
        var jobs = await CloudSyncService.QueueBackupPublicationAsync(plan, token);
        _interactions.Notify(HistoryNotificationKind.Success, I18n.Format("HistoryCloud_Queued", jobs.Count));
        return true;
    }
}
