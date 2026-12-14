using FolderRewind.Models;
using FolderRewind.Services.Plugins;
using FolderRewind.Views.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ResourceLoader = FolderRewind.Services.AppResourceLoader;

namespace FolderRewind.Services;

internal sealed class PluginManagementDialogs(XamlRoot? root, CancellationToken token)
{
    internal async Task PluginUninstallAsync(InstalledPluginInfo plugin)
    {

        var rl = ResourceLoader.GetForViewIndependentUse();
        FolderRewind.Services.Plugins.V3.PluginUninstallPreview preview;
        try
        {
            preview = await FolderRewind.Services.Plugins.V3.PluginV3PackageService.PreviewUninstallAsync(
                new FolderRewind.Plugin.Abstractions.PluginId(plugin.Id));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            NotificationService.ShowError(ex.Message);
            return;
        }

        var confirmText = string.Format(rl.GetString("Plugins_UninstallConfirm"), plugin.Name, plugin.Id);
        if (preview.AffectedArtifactIds.Count > 0)
        {
            confirmText += Environment.NewLine + Environment.NewLine + I18n.Format(
                "Plugins_UninstallHistoryWarning",
                preview.AffectedArtifactIds.Count);
        }

        if (!await AppDialogService.Default.ConfirmAsync(
                rl.GetString("Plugins_UninstallTitle"),
                confirmText,
                rl.GetString("Plugins_UninstallButton"),
                root,
                isDestructive: true, cancellationToken: token)) return;

        (bool Success, string Message) result;
        var warning = false;
        try
        {
            var v3Id = new FolderRewind.Plugin.Abstractions.PluginId(plugin.Id);
            var uninstall = await FolderRewind.Services.Plugins.V3.PluginV3PackageService.UninstallAsync(
                v3Id,
                deleteData: false,
                confirmation: null);
            result = (
                uninstall.Outcome is FolderRewind.Plugin.Abstractions.OperationOutcome.Success
                    or FolderRewind.Plugin.Abstractions.OperationOutcome.SuccessWithWarnings,
                uninstall.Outcome == FolderRewind.Plugin.Abstractions.OperationOutcome.Success
                    ? I18n.Format(
                        "Plugins_UninstallPreservedResult",
                        preview.SettingsCount,
                        preview.ProviderStateLocationCount,
                        preview.DataPath)
                    : uninstall.Diagnostic);
            warning = uninstall.Outcome == FolderRewind.Plugin.Abstractions.OperationOutcome.SuccessWithWarnings;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            LogService.LogError(ex.Message, "PluginV3Uninstall", ex);
            result = (false, ex.Message);
        }

        await ShowMessageAsync(
            !result.Success
                ? rl.GetString("Common_Failed")
                : warning
                    ? rl.GetString("Notification_Warning_Title")
                    : rl.GetString("Common_Done"),
            result.Message);

        if (warning)
        {
            NotificationService.ShowWarning(result.Message);
        }

        await PluginService.RefreshInstalledListAsync();
    }

    internal async Task PluginDeleteDataAsync(InstalledPluginInfo plugin)
    {
        var pluginId = new FolderRewind.Plugin.Abstractions.PluginId(plugin.Id);
        if (!await FolderRewind.Services.Plugins.V3.PluginV3PackageService.IsInstalledAsync(pluginId))
        {
            NotificationService.ShowWarning(I18n.GetString("Plugins_DeleteDataV3Only"));
            return;
        }

        var preview = await FolderRewind.Services.Plugins.V3.PluginV3PackageService.PreviewUninstallAsync(pluginId);
        var confirmation = new TextBox
        {
            Header = I18n.Format("Plugins_DeleteDataConfirmationHeader", preview.RequiredConfirmation),
            PlaceholderText = preview.RequiredConfirmation
        };
        AutomationProperties.SetAutomationId(confirmation, "PluginDeleteDataConfirmation");
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = I18n.Format(
                "Plugins_DeleteDataPreview",
                preview.SettingsCount,
                preview.ProviderStateLocationCount,
                preview.DataPath),
            TextWrapping = TextWrapping.Wrap
        });
        if (preview.AffectedArtifactIds.Count > 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = I18n.Format("Plugins_UninstallHistoryWarning", preview.AffectedArtifactIds.Count),
                TextWrapping = TextWrapping.Wrap
            });
        }
        content.Children.Add(confirmation);
        var dialog = new ContentDialog
        {
            Title = I18n.GetString("Plugins_DeleteDataTitle"),
            Content = content,
            PrimaryButtonText = I18n.GetString("Plugins_DeleteDataButton"),
            CloseButtonText = I18n.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root
        };
        ThemeService.ApplyThemeToDialog(dialog);
        if (await AppDialogService.Default.ShowCustomAsync(dialog, root, token) != ContentDialogResult.Primary) return;
        token.ThrowIfCancellationRequested();
        try
        {
            var result = await FolderRewind.Services.Plugins.V3.PluginV3PackageService.UninstallAsync(
                pluginId,
                deleteData: true,
                confirmation: confirmation.Text);
            var status = PluginSettingsOutcomePolicy.GetStatus(result.Outcome);
            if (status == SemanticStatus.Warning)
                NotificationService.ShowWarning(result.Diagnostic);
            else if (status == SemanticStatus.Success)
                NotificationService.ShowSuccess(I18n.GetString("Plugins_DeleteDataSuccess"));
            else
                NotificationService.ShowError(result.Diagnostic);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            NotificationService.ShowError(ex.Message);
        }
        await PluginService.RefreshInstalledListAsync();
    }

    internal async Task PluginSettingsAsync(InstalledPluginInfo plugin)
    {

        var pluginId = new FolderRewind.Plugin.Abstractions.PluginId(plugin.Id);
        if (!await FolderRewind.Services.Plugins.V3.PluginV3PackageService.IsInstalledAsync(pluginId))
        {
            await ShowMessageAsync(
                I18n.GetString("Common_Failed"),
                I18n.GetString("Plugins_NotInstalled"));
            return;
        }

        await ShowPluginV3SettingsAsync(plugin, pluginId);
    }

    private async Task ShowPluginV3SettingsAsync(
        InstalledPluginInfo plugin,
        FolderRewind.Plugin.Abstractions.PluginId pluginId)
    {
        try
        {
            var data = await FolderRewind.Services.Plugins.V3.PluginV3PackageService
                .GetSettingsEditorDataAsync(pluginId);
            if (data == null || data.Schema.Settings.Count == 0)
            {
                await ShowMessageAsync(
                    I18n.GetString("Plugins_SettingsTitle"),
                    I18n.GetString("Plugins_NoSettings"));
                return;
            }

            var dialog = new PluginV3SettingsDialog(plugin.Name, data,
                root ?? throw new InvalidOperationException("The settings view is no longer attached."));
            if (await AppDialogService.Default.ShowCustomAsync(dialog, root, token) != ContentDialogResult.Primary
                || dialog.ResultSettings is null)
            {
                return;
            }

            var apply = await FolderRewind.Services.Plugins.V3.PluginV3PackageService.ApplySettingsAsync(
                pluginId,
                dialog.ResultSettings);
            if (!apply.Success)
            {
                var diagnostics = apply.Validation.Issues.Select(issue => issue.Code).ToList();
                if (apply.Transition is not null)
                {
                    diagnostics.Add(
                        FolderRewind.Services.Plugins.V3.PluginV3PackageService.FormatRuntimeDiagnostics(
                            apply.Transition.Diagnostics));
                }
                await ShowMessageAsync(
                    I18n.GetString("Common_Failed"),
                    I18n.Format("Plugins_SettingsSaveFailed", string.Join(", ", diagnostics)));
                return;
            }

            if (apply.Transition?.RequiresRestart == true)
                NotificationService.ShowWarning(I18n.GetString("Plugins_SettingsApplyRequiresRestart"));
            else
                NotificationService.ShowSuccess(I18n.GetString("Plugins_SettingsSaved"));
            await PluginService.RefreshInstalledListAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await ShowMessageAsync(
                I18n.GetString("Common_Failed"),
                I18n.Format("Plugins_SettingsLoadFailed", ex.Message));
        }
    }

    private Task ShowMessageAsync(string title, string content)
        => AppDialogService.Default.ShowMessageAsync(title, content, root, cancellationToken: token);
}
