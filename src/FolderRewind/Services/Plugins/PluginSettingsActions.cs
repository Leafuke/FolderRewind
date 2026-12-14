using FolderRewind.Models;
using FolderRewind.Services.Plugins;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ResourceLoader = FolderRewind.Services.AppResourceLoader;

namespace FolderRewind.Services;

internal sealed class PluginSettingsActions(SettingsPageViewModel viewModel, Func<XamlRoot?> rootProvider) : IPluginSettingsActions
{
    private SettingsPageViewModel ViewModel => viewModel;
    private XamlRoot? XamlRoot => rootProvider();
    private CancellationToken _token;
    public async Task ExecuteAsync(PluginSettingsRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _token = token;
        switch (request.Action)
        {
            case PluginSettingsAction.OpenPluginFolder: await OpenPluginFolderAsync(); break;
            case PluginSettingsAction.RestartSafeMode: await RestartSafeModeAsync(); break;
            case PluginSettingsAction.KnotLinkRestart: await KnotLinkRestartAsync(); break;
            case PluginSettingsAction.KnotLinkTest: await KnotLinkTestAsync(); break;
            case PluginSettingsAction.MinecraftInteropStatus: await MinecraftInteropStatusAsync(); break;
            case PluginSettingsAction.KnotLinkSendCustom: await KnotLinkSendCustomAsync(); break;
            case PluginSettingsAction.KnotLinkStartServer: await KnotLinkStartServerAsync(); break;
            case PluginSettingsAction.KnotLinkCheckServerUpdate: await KnotLinkCheckServerUpdateAsync(); break;
            case PluginSettingsAction.KnotLinkUpdateServer: await KnotLinkUpdateServerAsync(); break;
            case PluginSettingsAction.ToggleKnotLink: await ViewModel.SetKnotLinkEnabledAsync((bool)request.Parameter!, token); break;
        }
    }
    private async Task OpenPluginFolderAsync()
    {
        PluginService.OpenPluginFolder();
        await Task.CompletedTask;
    }

    private async Task RestartSafeModeAsync()
    {
        var rl = ResourceLoader.GetForViewIndependentUse();
        if (!await AppDialogService.Default.ConfirmAsync(
                rl.GetString("Plugins_RestartSafeModeTitle"),
                rl.GetString("Plugins_RestartSafeModeConfirm"),
                rl.GetString("Plugins_RestartSafeModeButton"),
                XamlRoot,
                isDestructive: true, cancellationToken: _token)) return;

        try
        {
            await PluginRuntimeModeService.RestartSafeModeAsync();
            return;
        }
        catch (Exception error)
        {
            await ShowMessageAsync(rl.GetString("Common_Failed"), string.Format(rl.GetString("Plugins_RestartSafeModeFailed"), error.Message));
        }
    }

    private async Task KnotLinkRestartAsync()
    {
        var initialized = await ViewModel.RestartKnotLinkServiceAsync(_token);

        await ShowMessageAsync(
            I18n.GetString("SettingsPage_KnotLink_Title"),
            initialized
                ? I18n.GetString("SettingsPage_KnotLink_RestartSuccess")
                : I18n.GetString("SettingsPage_KnotLink_RestartFailed"));
    }

    private async Task MinecraftInteropStatusAsync()
    {
        string title = I18n.GetString("Interop_StatusTitle");
        var prefix = await AppDialogService.Default.RequestTextAsync(title, I18n.GetString("Interop_StatusInput"),
            placeholderText: I18n.GetString("Interop_StatusPlaceholder"), primaryButtonText: I18n.GetString("Common_Confirm"),
            xamlRoot: XamlRoot, cancellationToken: _token);
        if (prefix is null) return;
        try
        {
            var status = KnotLink.MinecraftInteropService.EndpointStatusKey;
            var text = await Task.Run(() =>
            {
                var rows = FolderRewind.Interop.MinecraftReceiptQuery.Read(
                    System.IO.Path.Combine(ConfigService.ConfigDirectory, "minecraft-interop-v3"), prefix);
                var lines = new List<string>
                {
                    I18n.GetString(status)
                };
                if (rows.Count == 0) lines.Add(I18n.GetString("Interop_NoReceipt"));
                foreach (var row in rows)
                {
                    var id = row["operationId"]?.GetValue<string>() ?? "";
                    var kind = (string?)row["kind"];
                    string key;
                    if ((string?)row["state"] == "unresolved" || (bool?)row["recoveryPending"] == true)
                        key = kind == "restore" ? "Interop_TargetRecoveryBlocked" : "Interop_ResultUnknown";
                    else if ((string?)row["state"] == "queued") key = "Interop_Queued";
                    else if ((string?)row["state"] == "running") key = "Interop_Running";
                    else if ((string?)row["followUp"] == "scriptStarted") key = "Interop_ScriptStarted";
                    else if ((string?)row["disk"] == "committed" && (string?)row["followUp"] is "openFailed" or "unconfirmed")
                        key = "Interop_RestoredRejoinUnknown";
                    else if ((string?)row["disk"] == "rolledBack") key = "Interop_RolledBack";
                    else key = (string?)row["result"]?["outcome"] switch
                    {
                        "succeeded" => "Interop_Succeeded", "failed" => "Interop_Failed",
                        "cancelled" => "Interop_Cancelled", _ => "Interop_ResultUnknown"
                    };
                    var label = I18n.GetString(kind switch
                    {
                        "backup" or "backupAll" => "Interop_KindBackup",
                        "restore" => "Interop_KindRestore", _ => "Interop_KindOperation"
                    });
                    lines.Add($"{label} · {id[..Math.Min(8, id.Length)]} — {I18n.GetString(key)}");
                }
                return string.Join(Environment.NewLine + Environment.NewLine, lines);
            }, _token);
            await ShowMessageAsync(title, text);
        }
        catch (ArgumentException) { await ShowMessageAsync(title, I18n.GetString("Interop_InvalidOperationId")); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { await ShowMessageAsync(title, I18n.GetString("Interop_StatusUnavailable")); }
    }

    private async Task KnotLinkTestAsync()
    {
        if (!KnotLinkService.IsInitialized)
        {
            await ShowMessageAsync(
                I18n.GetString("SettingsPage_KnotLinkTest_Title"),
                I18n.GetString("SettingsPage_KnotLinkTest_NotInitialized"));
            return;
        }

        KnotLinkService.BroadcastEvent(null, "test", new Dictionary<string, string?>
        {
            ["message"] = "Hello from FolderRewind!"
        });

        await ShowMessageAsync(
            I18n.GetString("SettingsPage_KnotLinkTest_Title"),
            I18n.GetString("SettingsPage_KnotLinkTest_Broadcasted"));
    }

    private async Task KnotLinkSendCustomAsync()
    {
        if (!KnotLinkService.IsInitialized)
        {
            await ShowMessageAsync(
                I18n.GetString("SettingsPage_KnotLinkSendCustom_Title"),
                I18n.GetString("SettingsPage_KnotLinkTest_NotInitialized"));
            return;
        }

        var message = await AppDialogService.Default.RequestTextAsync(
            I18n.GetString("SettingsPage_KnotLinkSendCustom_Title"),
            I18n.GetString("SettingsPage_KnotLinkSendCustom_Placeholder"),
            placeholderText: I18n.GetString("SettingsPage_KnotLinkSendCustom_Placeholder"),
            primaryButtonText: I18n.GetString("Common_Confirm"),
            acceptsReturn: true,
            xamlRoot: XamlRoot, cancellationToken: _token);
        if (message is null) return;

        if (string.IsNullOrWhiteSpace(message))
        {
            await ShowMessageAsync(
                I18n.GetString("SettingsPage_KnotLinkSendCustom_Title"),
                I18n.GetString("SettingsPage_KnotLinkSendCustom_Empty"));
            return;
        }

        try
        {
            var response = await KnotLinkService.QueryAsync(message, 5000).WaitAsync(_token);

            await ShowMessageAsync(I18n.GetString("SettingsPage_KnotLinkSendCustom_ResultTitle"), response);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await ShowMessageAsync(I18n.GetString("Common_Failed"), ex.Message);
        }
    }

    private async Task KnotLinkStartServerAsync()
    {
        var started = await ViewModel.StartKnotLinkServerAsync(_token);
        await ShowMessageAsync(
            I18n.GetString("SettingsPage_KnotLink_Title"),
            started
                ? I18n.GetString("SettingsPage_KnotLinkServer_StartSuccess")
                : I18n.GetString("SettingsPage_KnotLinkServer_StartFailed"));
    }

    private async Task KnotLinkCheckServerUpdateAsync()
    {
        try
        {
            var info = await ViewModel.CheckKnotLinkServerUpdateAsync();
            await ShowMessageAsync(
                I18n.GetString("SettingsPage_KnotLinkCheckUpdate"),
                info?.HasUpdate == true
                    ? I18n.Format("SettingsPage_KnotLinkUpdateAvailable", info.LatestVersion)
                    : I18n.GetString("SettingsPage_KnotLinkUpToDate"));
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await ShowMessageAsync(
                I18n.GetString("SettingsPage_KnotLinkCheckUpdate"),
                I18n.Format("SettingsPage_KnotLinkUpdateServerError", ex.Message));
        }
    }

    private async Task KnotLinkUpdateServerAsync()
    {
        try
        {
            await ViewModel.DownloadAndRunKnotLinkInstallerAsync();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await ShowMessageAsync(I18n.GetString("Common_Failed"), ex.Message);
        }
    }

    private Task ShowMessageAsync(string title, string content)
        => AppDialogService.Default.ShowMessageAsync(title, content, XamlRoot, cancellationToken: _token);
}
