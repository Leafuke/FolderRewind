using FolderRewind.History.Cloud;
using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class BackupTasksPage
{
    private void OnCancelFolderTransfer(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BackupTask task } && Guid.TryParse(task.JobId, out var id))
            ManagedFolderTransferRun.Find(id)?.Cancel();
    }

    private async void OnCloudJob(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BackupTask { JobId: { } id, ConfigId: { } projectId } task }) return;
        try
        {
            if (Guid.TryParse(id, out var guid) && (ManagedFolderTransferRun.Find(guid)?.Job ?? ManagedFolderCloudTransfer.Find(guid)) is { } ordinary)
            {
                var active = BackupService.ActiveTasks.Any(t => t.JobId == id && !t.IsCompleted);
                var repeat = !active && ordinary.State != "done";
                var path = CloudRemotePath.Append(ordinary.Location.Root, ordinary.Location.Directory);
                var description = ordinary.Source + "\n" + path + "\n" + ordinary.Destination + "\n" + task.Status;
                var dialog = new ContentDialog { Title = task.FolderName, Content = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = repeat ? I18n.GetString("CloudTask_ReviewAgain") : "", CloseButtonText = I18n.GetString("Common_Close") };
                if (await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot) == ContentDialogResult.Primary && repeat)
                    NavigationService.NavigateTo("ManagedCloudFolder", ordinary.Request with { Job = guid });
                return;
            }
            var config = ConfigService.CurrentConfig.BackupConfigs.Single(c => new FolderRewind.History.Domain.HistoryConfigId(c.Id).Matches(projectId));
            var job = (await Task.Run(() => CloudTaskHistory.ForProject(config.Id))).Single(j => j.JobId == id);
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = job.Target.RemoteRoot + "\n" + CloudSetupViewModel.JobPhase(job) + "\n" + CloudSetupViewModel.JobExplanation(job), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new Expander { Header = I18n.GetString("CloudTask_Debug"), Content = new TextBlock { Text = job.JobId + "\n" + CloudCommandSecurity.Redact(job.Diagnostic), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } });
            var retry = CloudSyncService.CanRetryTask(job);
            var canStop = !job.IsHandoff && job.Protection == CloudProtectionDisposition.Held;
            var review = new ContentDialog { Title = config.Name, Content = panel, PrimaryButtonText = retry ? I18n.GetString("CloudTask_Retry") : "",
                SecondaryButtonText = canStop ? I18n.GetString(retry ? "CloudTask_Abandon" : "CloudTask_Cancel") : "", CloseButtonText = I18n.GetString("Common_Close") };
            var choice = await AppDialogService.Default.ShowCustomAsync(review, XamlRoot);
            if (choice == ContentDialogResult.Primary && retry)
            {
                var current = CloudSyncService.RequirePublicationTarget(config);
                if (!current.SameLocation(job.Target)) throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
                if (await CloudSyncService.NeedsPublicationInitializationAsync(current, default))
                {
                    if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("ProjectCloud_InitTitle"),
                        I18n.Format("CloudPublication_InitializeConfirm", current.RemoteRoot), I18n.GetString("Common_Confirm"), XamlRoot)) return;
                    await CloudSyncService.PreparePublicationTargetAsync(current, true, default, resumeBlockedJobs: false);
                }
                await CloudSyncService.RetryCloudJobAsync(config, id, default);
            }
            if (choice == ContentDialogResult.Secondary && canStop && (!retry || await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudJob_AbandonTitle"), I18n.GetString("CloudJob_AbandonDescription"), I18n.GetString("Common_Confirm"), XamlRoot)))
                await CloudSyncService.CancelCloudJobAsync(config.Id, id, retry);
            await ViewModel.RefreshCloudTasksAsync();
        }
        catch (Exception error) { NotificationService.ShowError(CloudCommandSecurity.Redact(error.Message)); }
    }
}
