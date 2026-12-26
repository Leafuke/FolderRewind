using FolderRewind.Models;
using FolderRewind.Services.Discovery;
using FolderRewind.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal interface IHomeInteractionService
{
    Task ShowMessageAsync(string title, string message, CancellationToken cancellationToken = default);

    Task<bool> ConfirmConfigDeletionAsync(
        string configName,
        CancellationToken cancellationToken = default);

    Task<string?> RequestEncryptionPasswordAsync(CancellationToken cancellationToken = default);

    Task<string?> PickPluginBatchRootAsync(CancellationToken cancellationToken = default);

    void NavigateToManager(string configId);

    void NavigateToGameDiscovery(GameDiscoveryNavigationParameter? parameter = null);

    void NotifyError(string message);
}

internal sealed class HomeInteractionService(Func<XamlRoot?> xamlRootProvider) : IHomeInteractionService
{
    public Task ShowMessageAsync(string title, string message, CancellationToken cancellationToken = default)
        => AppDialogService.Default.ShowMessageAsync(
            title,
            message,
            GetXamlRoot(),
            cancellationToken: cancellationToken);

    public Task<bool> ConfirmConfigDeletionAsync(
        string configName,
        CancellationToken cancellationToken = default)
    {
        var resources = AppResourceLoader.GetForViewIndependentUse();
        return AppDialogService.Default.ConfirmAsync(
            resources.GetString("HomePage_ContextMenu_DeleteConfirm_Title"),
            string.Format(
                CultureInfo.CurrentCulture,
                resources.GetString("HomePage_ContextMenu_DeleteConfirm_Content"),
                configName),
            resources.GetString("HomePage_ContextMenu_DeleteConfirm_Delete"),
            GetXamlRoot(),
            isDestructive: true,
            cancellationToken);
    }

    public async Task<string?> RequestEncryptionPasswordAsync(CancellationToken cancellationToken = default)
    {
        var resources = AppResourceLoader.GetForViewIndependentUse();
        cancellationToken.ThrowIfCancellationRequested();
        var passwordBox = new PasswordBox
        {
            PlaceholderText = resources.GetString("Encryption_SetPasswordPlaceholder")
        };
        var confirmBox = new PasswordBox
        {
            PlaceholderText = resources.GetString("Encryption_ConfirmPasswordPlaceholder")
        };
        AutomationProperties.SetAutomationId(passwordBox, "NewConfigPassword");
        AutomationProperties.SetAutomationId(confirmBox, "NewConfigPasswordConfirm");
        AutomationProperties.SetName(passwordBox, resources.GetString("Encryption_SetPasswordPlaceholder"));
        AutomationProperties.SetName(confirmBox, resources.GetString("Encryption_ConfirmPasswordPlaceholder"));

        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(new TextBlock
        {
            Text = resources.GetString("Encryption_SetPasswordDesc"),
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(passwordBox);
        stack.Children.Add(confirmBox);
        stack.Children.Add(new InfoBar
        {
            Message = resources.GetString("Encryption_PasswordWarning"),
            Severity = InfoBarSeverity.Warning,
            IsOpen = true,
            IsClosable = false
        });

        var dialog = new ContentDialog
        {
            Title = resources.GetString("Encryption_SetPasswordTitle"),
            Content = stack,
            PrimaryButtonText = resources.GetString("Common_Ok"),
            CloseButtonText = resources.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        var validation = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsClosable = false
        };
        AutomationProperties.SetAutomationId(validation, "NewConfigPasswordValidation");
        stack.Children.Add(validation);
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var empty = string.IsNullOrEmpty(passwordBox.Password);
            var mismatch = !string.Equals(passwordBox.Password, confirmBox.Password, StringComparison.Ordinal);
            if (!empty && !mismatch) return;

            args.Cancel = true;
            validation.Message = resources.GetString(empty ? "Encryption_PasswordEmpty" : "Encryption_PasswordMismatch");
            validation.IsOpen = true;
            (empty ? passwordBox : confirmBox).Focus(FocusState.Programmatic);
        };

        return await AppDialogService.Default.ShowCustomAsync(dialog, GetXamlRoot(), cancellationToken)
            == ContentDialogResult.Primary ? passwordBox.Password : null;
    }

    public async Task<string?> PickPluginBatchRootAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = await MainWindowService.PickFolderPathAsync(
            "FolderRewind.HomePage.PluginBatch.Root",
            MainWindowService.SuggestedPickerLocation.ComputerFolder);
        cancellationToken.ThrowIfCancellationRequested();
        return path;
    }

    public void NavigateToManager(string configId)
        => _ = NavigationService.NavigateTo("Manager", ManagerNavigationParameter.ForConfig(configId));

    public void NavigateToGameDiscovery(GameDiscoveryNavigationParameter? parameter = null)
        => _ = NavigationService.NavigateTo("GameDiscovery", parameter);

    public void NotifyError(string message) => NotificationService.ShowError(message);

    private XamlRoot? GetXamlRoot() => xamlRootProvider() ?? MainWindowService.GetXamlRoot();
}
