using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Linq;

namespace FolderRewind.Views;

public sealed partial class ConfigSettingsPage
{
    private void OnOpenCopySource(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConfigCopySourceRow row } && ViewModel.CanUseSavedCopies)
            TaskObserver.Observe(ViewModel.OpenCopyAsync(row.SourceId), nameof(ConfigSettingsPage));
    }

    private void OnVerifyCopySource(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConfigCopySourceRow row } && ViewModel.VerifyCopyCommand.CanExecute(row))
            TaskObserver.Observe(ViewModel.VerifyCopyCommand.ExecuteAsync(row), nameof(ConfigSettingsPage));
    }

    private void OnCancelCopyVerification(object sender, RoutedEventArgs e) => ViewModel.VerifyCopyCommand.Cancel();
    private void OnOpenCopyTasks(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Tasks");

    private void OnCreateOtherStorageMode(object sender, RoutedEventArgs e)
    {
        var project = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value => value.Id == Config.Id);
        if (project is null || project.ConfigRevision != Config.ConfigRevision)
        {
            NotificationService.ShowError(I18n.GetString("SettingsProject_Stale"));
            return;
        }
        NavigationService.NavigateTo("BackupSetup", new BackupSetupNavigationParameter(
            FolderCopyPresentation.NewProjectWithSameSources(project), PreserveInputRules: true));
    }

    private void NavigateToLockedCopyFile(FolderCopyLockedFile? file)
    {
        var rule = ViewModel.PrepareLockedCopyFile(file);
        if (file is null) return;
        if (!ViewModel.HasLockedFile)
        {
            NotificationService.ShowError(I18n.GetString("SettingsProject_Stale"));
            return;
        }
        if (rule is not null && BlacklistBox is not null)
        {
            BlacklistTarget.SelectedIndex = (int)rule.Target;
            BlacklistBox.Text = rule.Pattern;
        }
        var input = ViewModel.IsBackupWhitelistMode ? BackupWhitelistBox : BlacklistBox;
        DispatcherQueue.TryEnqueue(() =>
        {
            input?.StartBringIntoView();
            input?.Focus(FocusState.Programmatic);
        });
    }

    private bool IsSettingsGroupVisible(string? group)
        => group is not ("Resource" or "Restore" or "Cloud") || ViewModel.IsVersionHistory;
}
