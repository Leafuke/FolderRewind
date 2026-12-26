using FolderRewind.Controls;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class PluginStorePage : Page
{
    public PluginStorePageViewModel ViewModel { get; } = new();
    private PluginCenterNavigation _state = new();
    private CancellationTokenSource? _images;
    private bool _syncing;

    public PluginStorePage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _state = e.Parameter as PluginCenterNavigation ?? new();
        _images = new();
        SyncFilters();
        TaskObserver.Observe(ViewModel.ActivateAsync(_state), nameof(PluginStorePage));
        var settings = I18n.GetString("SettingsPage_Title.Text");
        var center = I18n.GetString("PluginStorePage_Title.Text");
        Crumbs.ItemsSource = _state.DetailId == null ? new[] { settings, center }
            : new[] { settings, center, ViewModel.Items.FirstOrDefault()?.Name ?? _state.DetailId };
        if (_state.Offset > 0) Scroller.Loaded += RestoreOffset;
    }

    private void RestoreOffset(object sender, RoutedEventArgs e)
    {
        Scroller.Loaded -= RestoreOffset;
        DispatcherQueue.TryEnqueue(() => Scroller.ChangeView(null, _state.Offset, null, true));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _state.Offset = Scroller.VerticalOffset;
        _images?.Cancel();
        _images?.Dispose();
        _images = null;
        ViewModel.Deactivate();
        base.OnNavigatedFrom(e);
    }

    private void SyncFilters()
    {
        _syncing = true;
        Tabs.SelectedItem = Tabs.Items[_state.Tab];
        Search.Text = _state.Search;
        _syncing = false;
    }

    private void OnCrumb(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0)
        {
            if (_state.DetailId != null && Frame.BackStack.LastOrDefault()?.SourcePageType == typeof(PluginStorePage))
                Frame.BackStack.RemoveAt(Frame.BackStack.Count - 1);
            if (Frame.BackStack.LastOrDefault()?.SourcePageType != typeof(SettingsPage))
            {
                NavigationService.NavigateTo("Settings");
                return;
            }
        }
        if (Frame.CanGoBack) Frame.GoBack();
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncing || _images == null || sender.SelectedItem == null) return;
        ViewModel.Filter(sender.Items.IndexOf(sender.SelectedItem), Search.Text);
        Scroller.ChangeView(null, 0, null);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing || _images == null) return;
        ViewModel.Filter(_state.Tab, Search.Text);
        Scroller.ChangeView(null, 0, null);
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
        => TaskObserver.Observe(ViewModel.RefreshAsync(), nameof(PluginStorePage));

    private async void OnManual(object sender, RoutedEventArgs e)
    {
        await ViewModel.RunAsync(ct => ViewModel.InstallAsync(null, ct, async result =>
        {
            var dialog = new AppDialogRequest
            {
                Title = I18n.GetString(!result.Success ? "Common_Failed" : result.RequiresRestart ? "Notification_Warning_Title" : "Common_Done"),
                Content = result.Message,
                PrimaryButtonText = I18n.GetString(result.CanEnableNow ? "Plugins_EnableNowButton" : "Common_Ok"),
                CloseButtonText = result.CanEnableNow ? I18n.GetString("Plugins_EnableLaterButton") : ""
            };
            return await AppDialogService.Default.ShowRequestAsync(dialog, XamlRoot, ct) == ContentDialogResult.Primary;
        }));
        if (_images != null)
        {
            SyncFilters();
            Scroller.ChangeView(null, 0, null);
        }
    }

    private void OnAutoCheck(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { IsLoaded: true } control && _images != null)
            TaskObserver.Observe(ViewModel.SetAutoCheckAsync(control.IsOn), nameof(PluginStorePage));
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { IsLoaded: true, DataContext: PluginCenterItem item } toggle
            && toggle.IsOn != item.Enabled && item.ShowSwitch && ViewModel.Items.Contains(item))
            TaskObserver.Observe(ViewModel.SetEnabledAsync(item, toggle.IsOn), nameof(PluginStorePage));
    }

    private void OnDetails(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PluginCenterItem item } && item.IsList)
            NavigationService.NavigateTo("PluginCenter", new PluginCenterNavigation { DetailId = item.Id, Catalog = _state.Catalog });
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCenterItem item } button) return;
        var menu = new MenuFlyout();
        void Add(string key, RoutedEventHandler handler)
        {
            var option = new MenuFlyoutItem { Text = I18n.GetString(key), Tag = item };
            option.Click += handler;
            menu.Items.Add(option);
        }
        if (item.IsList) Add("Center_Details", OnDetails);
        if (item.Installed)
        {
            Add("SettingsPage_PluginSettings.Content", OnSettings);
            if (item.CanReinstall) Add("PluginStore_Reinstall", OnReinstall);
            Add("SettingsPage_PluginUninstall.Content", OnUninstall);
        }
        menu.ShowAt(button);
    }

    private async void OnPrimary(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCenterItem item }) return;
        if (item.Restart)
        {
            await ViewModel.RunAsync(async ct =>
            {
                if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("Center_Restart"),
                    I18n.GetString("Center_RestartPrompt"), I18n.GetString("Center_Restart"), XamlRoot, cancellationToken: ct)) return;
                Program.RestartOnExit = true;
                try { await App.ExitApplicationAsync(); }
                catch { Program.RestartOnExit = false; throw; }
            });
        }
        else if (item.Installed && !item.HasUpdate) await ViewModel.SetEnabledAsync(item, true);
        else await InstallAsync(item);
    }

    private void OnRepair(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PluginCenterItem item })
            TaskObserver.Observe(ViewModel.RunAsync(ct => ViewModel.RepairAsync(item, ct)), nameof(PluginStorePage));
    }

    private void OnRollback(object sender, RoutedEventArgs e) => ConfirmRecovery(sender, unlock: false);
    private void OnUnlock(object sender, RoutedEventArgs e) => ConfirmRecovery(sender, unlock: true);

    private void ConfirmRecovery(object sender, bool unlock)
    {
        if (sender is not Button { Tag: PluginCenterItem { Local: { } local } item }) return;
        TaskObserver.Observe(ViewModel.RunAsync(async ct =>
        {
            var verb = I18n.GetString(unlock ? "PluginRecovery_Unlock.Content" : "PluginRecovery_Rollback.Content");
            var dialog = new ContentDialog
            {
                Title = verb,
                Content = unlock ? I18n.Format("PluginRecovery_UnlockPrompt", item.Name, local.Version)
                    : I18n.Format("PluginRecovery_RollbackPrompt", item.Name, local.Version, local.RollbackVersion!),
                PrimaryButtonText = verb,
                CloseButtonText = I18n.GetString("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "PluginRecoveryConfirm");
            if (await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot, ct) == ContentDialogResult.Primary)
                await ViewModel.RecoverAsync(item, unlock, ct);
        }), nameof(PluginStorePage));
    }

    private void OnReinstall(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PluginCenterItem { CanReinstall: true } item })
            TaskObserver.Observe(InstallAsync(item), nameof(PluginStorePage));
    }

    private Task InstallAsync(PluginCenterItem item) => ViewModel.RunAsync(async ct =>
    {
        if (item.Local != null)
        {
            var prompt = item.HasUpdate
                ? I18n.Format("Plugins_UpdateConfirm", item.Name, item.Local.Version, item.Catalog!.Version)
                : I18n.Format("Center_ReinstallPrompt", item.Name, item.Local.Version);
            var verb = I18n.GetString(item.HasUpdate ? "PluginStore_Update" : "PluginStore_Reinstall");
            if (!await AppDialogService.Default.ConfirmAsync(verb, prompt, verb, XamlRoot, cancellationToken: ct)) return;
        }
        await ViewModel.InstallAsync(item, ct);
    });

    private void OnSettings(object sender, RoutedEventArgs e)
        => Manage(sender, (dialog, item) => dialog.PluginSettingsAsync(item.Local!));
    private void OnUninstall(object sender, RoutedEventArgs e)
        => Manage(sender, (dialog, item) => dialog.PluginUninstallAsync(item.Local!));
    private void OnDeleteData(object sender, RoutedEventArgs e)
        => Manage(sender, (dialog, item) => dialog.PluginDeleteDataAsync(item.Local!));

    private async void Manage(object sender, Func<PluginManagementDialogs, PluginCenterItem, Task> action)
    {
        if (sender is not FrameworkElement { Tag: PluginCenterItem { Installed: true } item }) return;
        await ViewModel.RunAsync(ct => action(new PluginManagementDialogs(XamlRoot, ct), item));
        if (_images != null && !ViewModel.IsList && !PluginService.InstalledPlugins.Any(p => p.Id == item.Id) && Frame.CanGoBack)
            Frame.GoBack();
    }

    private void OnIconChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not AsyncFileImage image) return;
        image.SourcePath = null;
        if (image.IsLoaded) LoadIcon(image);
    }

    private void OnIconLoaded(object sender, RoutedEventArgs e) => LoadIcon((AsyncFileImage)sender);

    private async void LoadIcon(AsyncFileImage image)
    {
        if (_images == null || image.DataContext is not PluginCenterItem { Catalog.IconHash: not null, Manual: false } item) return;
        var ct = _images.Token;
        var path = await PluginIconCache.ResolveAsync(item.Catalog, ct);
        if (!ct.IsCancellationRequested && ReferenceEquals(image.DataContext, item)) image.SourcePath = path;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 700;
        StackBelow(Actions, narrow);
        StackBelow(Search, narrow);
        Search.Width = narrow ? double.NaN : 236;
    }

    private static void StackBelow(FrameworkElement element, bool below)
    {
        Grid.SetRow(element, below ? 1 : 0);
        Grid.SetColumn(element, below ? 0 : 1);
        Grid.SetColumnSpan(element, below ? 2 : 1);
    }

    private void OnCardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid || grid.Children[1] is not StackPanel actions) return;
        var narrow = e.NewSize.Width < 540 || actions.DesiredSize.Width > e.NewSize.Width * .42;
        StackBelow(actions, narrow);
        actions.Margin = narrow ? new Thickness(0, 8, 4, 0) : new Thickness(0);
    }
}
