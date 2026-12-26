using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class PluginToolsPage : Page
{
    private CancellationTokenSource? _load;

    private void OnFolderDelivery(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) => NavigationService.NavigateTo("FolderTransfer");
    public PluginToolsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        PluginV3RuntimeService.CapabilitiesChanged += OnChanged;
        TaskObserver.Observe(RefreshAsync(), nameof(PluginToolsPage));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        PluginV3RuntimeService.CapabilitiesChanged -= OnChanged;
        _load?.Cancel();
        _load = null;
        base.OnNavigatedFrom(e);
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (ReferenceEquals(Frame?.Content, this)) TaskObserver.Observe(RefreshAsync(), nameof(PluginToolsPage));
    });

    private async Task RefreshAsync()
    {
        _load?.Cancel();
        using var request = new CancellationTokenSource();
        _load = request;
        try
        {
            PluginService.Initialize();
            await PluginService.Initialization.WaitAsync(request.Token);
            var groups = await Task.Run(PluginToolsCatalog.Read, request.Token);
            request.Token.ThrowIfCancellationRequested();
            Groups.ItemsSource = groups;
            DirectoryView.Visibility = groups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Status.Text = I18n.GetString("Tools_Empty");
            Status.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (!request.IsCancellationRequested)
        {
            DirectoryView.Visibility = Visibility.Collapsed;
            Status.Text = I18n.GetString("Tools_LoadFailed");
            Status.Visibility = Visibility.Visible;
            LogService.LogWarning(error.ToString(), nameof(PluginToolsPage));
        }
        finally
        {
            if (ReferenceEquals(_load, request))
            {
                _load = null;
                LoadIndicator.IsActive = false;
                LoadIndicator.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PluginToolEntry tool }) NavigationService.NavigateTo(tool.Route, tool.Target);
    }

    private void OnManage(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Settings", NavigationService.SettingsPluginsTarget);
}
