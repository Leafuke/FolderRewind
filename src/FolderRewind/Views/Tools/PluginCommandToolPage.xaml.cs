using FolderRewind.Plugin.Runtime.Operations;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class PluginCommandToolPage : Page
{
    private PluginToolCommand? _tool;
    private CancellationTokenSource? _execution;

    public PluginCommandToolPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _tool = e.Parameter as PluginToolCommand;
        if (_tool is { } tool)
        {
            Title.Text = PluginV3RuntimeService.Resolve(tool.Presentation.Name);
            Description.Text = PluginV3RuntimeService.Resolve(tool.Presentation.Description);
            Owner.Text = PluginV3RuntimeService.FindManifest(tool.Id.PluginId) is { } manifest
                ? PluginV3RuntimeService.Resolve(manifest.Name) : tool.Id.PluginId.Value;
        }
        PluginV3RuntimeService.CapabilitiesChanged += OnChanged;
        UpdateAvailability();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        PluginV3RuntimeService.CapabilitiesChanged -= OnChanged;
        _execution?.Cancel();
        _tool = null;
        base.OnNavigatedFrom(e);
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(UpdateAvailability);

    private void UpdateAvailability()
    {
        var available = _tool is { } tool && PluginV3RuntimeService.Runtime.GetActiveManifest(tool.Id.PluginId)?.Version == tool.Version;
        Run.IsEnabled = available && _execution is null;
        if (!available) Result.Text = I18n.GetString("Tools_Unavailable");
    }

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        if (_execution is not null || _tool is not { } tool) return;
        using var request = new CancellationTokenSource();
        _execution = request;
        Run.IsEnabled = false;
        Progress.IsActive = true;
        Cancel.Visibility = Progress.Visibility = Visibility.Visible;
        Result.Text = "";
        try
        {
            var dispatcher = new PluginToolCommands(PluginV3RuntimeService.Runtime);
            var result = await Task.Run(async () => await dispatcher.TryRunAsync(tool, request.Token), request.Token);
            if (_tool is null) return;
            if (result is null) { Result.Text = I18n.GetString("Tools_Unavailable"); return; }
            var lines = result.Diagnostics.Select(OperationDiagnosticFormatter.Describe)
                .Concat(result.Values.Select(v => $"{v.Key}  {v.Value}"));
            Result.Text = string.Join(Environment.NewLine, lines.Prepend(I18n.GetString("Tools_Outcome" + result.Outcome)));
        }
        catch (OperationCanceledException) { if (_tool is not null) Result.Text = I18n.GetString("Tools_OutcomeCanceled"); }
        catch (Exception error)
        {
            if (_tool is not null) Result.Text = I18n.Format("Tools_RunFailed", error.Message);
            LogService.LogWarning(error.ToString(), nameof(PluginCommandToolPage));
        }
        finally
        {
            _execution = null;
            Progress.IsActive = false;
            Cancel.Visibility = Progress.Visibility = Visibility.Collapsed;
            if (_tool is not null) UpdateAvailability();
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _execution?.Cancel();
    private void OnReturnTools(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Tools");
}
