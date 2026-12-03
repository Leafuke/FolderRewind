using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

internal static class MinecraftGameBackupDialog
{
    public static async Task<bool> ConfirmAsync(XamlRoot xamlRoot, CancellationToken token)
    {
        var download = new HyperlinkButton
        {
            Content = I18n.GetString("MinecraftGameBackup_DownloadMod"),
            NavigateUri = new Uri("https://github.com/Leafuke/MineBackup-Mod/releases")
        };
        AutomationProperties.SetAutomationId(download, "MinecraftGameBackupDownloadMod");

        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = I18n.GetString("MinecraftGameBackup_Explanation"),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(download);

        var dialog = new ContentDialog
        {
            Title = I18n.GetString("MinecraftGameBackup_Title"),
            Content = content,
            PrimaryButtonText = I18n.GetString("MinecraftGameBackup_Configure"),
            CloseButtonText = I18n.GetString("MinecraftGameBackup_Later"),
            DefaultButton = ContentDialogButton.Close
        };
        AutomationProperties.SetAutomationId(dialog, "MinecraftGameBackupConsent");
        return await AppDialogService.Default.ShowCustomAsync(dialog, xamlRoot, token) == ContentDialogResult.Primary;
    }
}
