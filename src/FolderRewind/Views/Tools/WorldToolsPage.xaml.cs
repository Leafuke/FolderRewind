using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.System;

namespace FolderRewind.Views;

public sealed partial class WorldToolsPage : Page
{
    private WorldToolsViewModel? _model;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _operation;
    private bool _busy => _operation is not null;
    private bool _hasScanned;

    public WorldToolsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not WorldToolTarget target) return;
        _lifetime = new();
        _model = new(target);
        _model.SelectionChanged += UpdateActions;
        Title.Text = target.Title;
        Help.Text = target.Description;
        Finder.Visibility = Show(target.Mode == WorldToolMode.Find);
        Inputs.Visibility = Show(target.Mode != WorldToolMode.Find);
        MapCard.Visibility = Show(target.Mode == WorldToolMode.Browse);
        Comparison.Visibility = Show(target.Mode == WorldToolMode.Compare);
        PluginV3RuntimeService.CapabilitiesChanged += OnChanged;
        UpdateActions();
        if (target.Mode == WorldToolMode.Find) TaskObserver.Observe(RunAsync(token => ScanAsync(null, token)), nameof(WorldToolsPage));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        PluginV3RuntimeService.CapabilitiesChanged -= OnChanged;
        if (_model is not null) _model.SelectionChanged -= UpdateActions;
        _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime = null;
        base.OnNavigatedFrom(e);
    }

    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 760;
        var stackCards = e.NewSize.Width < 900;
        RightColumn.Width = stackCards ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(RightCard, stackCards ? 0 : 1);
        Grid.SetRow(RightCard, stackCards ? 1 : 0);
        PairCards.RowSpacing = stackCards ? 8 : 0;
        DetailsColumn.Width = new GridLength(narrow ? 0 : 300);
        Grid.SetColumn(DetailsPane, narrow ? 0 : 1);
        Grid.SetRow(DetailsPane, narrow ? 1 : 0);
        Explorer.RowSpacing = narrow ? 6 : 0;
        DetailScroll.MaxHeight = narrow ? Math.Clamp(e.NewSize.Height * .23, 68, 152) : Math.Max(100, e.NewSize.Height - 300);
        Grid.SetRow(ScanActions, narrow ? 1 : 0);
        Grid.SetColumn(ScanActions, narrow ? 0 : 1);
        Grid.SetColumnSpan(Search, narrow ? 2 : 1);
        FinderBar.RowSpacing = narrow ? 8 : 0;
    }

    private void OnChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_lifetime is null) return;
        if (_model?.Available != true) ShowError(I18n.GetString("Tools_Unavailable"));
        UpdateActions();
    });

    private void UpdateActions()
    {
        if (_model is null) return;
        var enabled = !_busy && _model.Available;
        Inputs.IsHitTestVisible = enabled;
        ScanKnown.IsEnabled = ChooseRoot.IsEnabled = Worlds.IsEnabled = enabled;
        CancelScan.Visibility = Show(_busy && _model.Mode == WorldToolMode.Find);
        Create.IsEnabled = enabled && _model.SelectedCount > 0;
        SelectionCount.Text = I18n.Format("MergeWorkspace_SelectedCount", _model.SelectedCount);
        Compare.IsEnabled = enabled && _model.Left is { } left && _model.Right is { } right && left.Identity != right.Identity;
        Busy.Visibility = Show(_busy);
    }

    private void ShowError(string text) { Feedback.Message = text; Feedback.IsOpen = true; }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy || _lifetime is null || _model is null) return;
        if (!_model.Available) { ShowError(I18n.GetString("Tools_Unavailable")); return; }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = operation.Token;
        Feedback.IsOpen = false; _operation = operation; UpdateActions();
        try { await action(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (_lifetime is not null && _model.Mode == WorldToolMode.Find) ScanStatus.Text = I18n.GetString("GameDiscovery_Status_Cancelled");
        }
        catch (Exception error) { if (!token.IsCancellationRequested) ShowError(error.Message); }
        finally { _operation = null; if (_lifetime is not null) UpdateActions(); }
    }

    private async Task ScanAsync(string? root, CancellationToken token)
    {
        await _model!.ScanAsync(root, token);
        token.ThrowIfCancellationRequested();
        _hasScanned = true;
        DiagnosticDetails.Text = _model.ScanDetails;
        DetailsButton.Visibility = Show(_model.ScanDetails.Length > 0);
        FilterResults();
    }

    private void OnCancelScan(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private async void OnScan(object sender, RoutedEventArgs e) => await RunAsync(token => ScanAsync(null, token));
    private async void OnPickRoot(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        var root = await PickFolder("FolderRewind.WorldTools.Scan");
        token.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(root)) await ScanAsync(root, token);
    });

    private static Task<string?> PickFolder(string key) =>
        MainWindowService.PickFolderPathAsync(key, MainWindowService.SuggestedPickerLocation.ComputerFolder);

    private void OnFilter(object sender, TextChangedEventArgs e) => FilterResults();
    private void FilterResults()
    {
        if (!_hasScanned || _model is null) return;
        var query = Search.Text.Trim();
        var rows = _model.Rows.Where(row => row.Matches(query)).ToArray();
        var current = Worlds.SelectedItem as DiscoveredWorldRow;
        Worlds.ItemsSource = rows;
        Worlds.SelectedItem = rows.FirstOrDefault(row => row.Path.Equals(current?.Path, StringComparison.OrdinalIgnoreCase)) ?? rows.FirstOrDefault();
        EmptyList.Visibility = Show(rows.Length == 0);
        EmptyList.Text = I18n.GetString(query.Length == 0 ? "WorldTools_NoResults" : "WorldTools_FilterEmpty");
        var summary = query.Length == 0 ? I18n.Format("WorldTools_Found", rows.Length)
            : I18n.Format("WorldTools_Filtered", rows.Length, _model.Rows.Count);
        ScanStatus.Text = _model.HasScanProblems ? I18n.Format("WorldTools_WithWarnings", summary) : summary;
    }

    private void OnRowSelected(object sender, SelectionChangedEventArgs e)
    {
        var row = Worlds.SelectedItem as DiscoveredWorldRow;
        DetailsPane.Visibility = Show(row is not null);
        if (row is null) return;
        DetailName.Text = row.Name;
        DetailInstance.Text = row.Heading;
        DetailPath.Text = row.Path;
        DetailStatus.Text = row.Status;
        OpenMap.Visibility = Show(row.CanBrowse);
    }

    private async void OnRowFolder(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (Worlds.SelectedItem is not DiscoveredWorldRow row) return;
        var directory = await StorageFolder.GetFolderFromPathAsync(row.Path);
        token.ThrowIfCancellationRequested();
        await Launcher.LaunchFolderAsync(directory);
    });

    private async void OnRowMap(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (Worlds.SelectedItem is not DiscoveredWorldRow { CanBrowse: true } row) return;
        var world = await Task.Run(row.Select, token);
        token.ThrowIfCancellationRequested();
        NavigateToMap(world);
    });

    private async void OnPickWorld(object sender, RoutedEventArgs e) => await SelectWorldAsync(sender, fromList: false);
    private async void OnKnownWorld(object sender, RoutedEventArgs e) => await SelectWorldAsync(sender, fromList: true);

    private Task SelectWorldAsync(object sender, bool fromList) => RunAsync(async token =>
    {
        string? side = (sender as FrameworkElement)?.Tag as string;
        string? root = null;
        if (!fromList)
        {
            root = await PickFolder("FolderRewind.WorldTools." + (side ?? "Map"));
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root)) return;
        }
        var choices = await _model!.GetWorldChoicesAsync(root, token);
        token.ThrowIfCancellationRequested();
        var choice = !fromList && choices.Count == 1 ? choices[0] : await ChooseWorldAsync(choices, token);
        if (choice is null) return;
        var world = await Task.Run(choice.Select, token);
        token.ThrowIfCancellationRequested();
        if (!_model.Available) throw new InvalidOperationException(I18n.GetString("Tools_Unavailable"));
        if (_model.Mode == WorldToolMode.Browse) { NavigateToMap(world); return; }
        var isLeft = side == "Left";
        if (world.Identity == (isLeft ? _model.Right : _model.Left)?.Identity)
        {
            ShowError(I18n.GetString("Terrain_DistinctInputs"));
            return;
        }
        if (isLeft) _model.Left = world; else _model.Right = world;
        var name = isLeft ? LeftName : RightName;
        var path = isLeft ? LeftPath : RightPath;
        name.Text = world.Name; path.Text = world.Path;
        ToolTipService.SetToolTip(path, world.Path);
    });

    private async Task<DiscoveredWorldRow?> ChooseWorldAsync(IReadOnlyList<DiscoveredWorldRow> choices, CancellationToken token)
    {
        var search = new TextBox { PlaceholderText = I18n.GetString("WorldTools_Search.PlaceholderText") };
        var list = new ListView { ItemsSource = choices, ItemTemplate = (DataTemplate)Resources["WorldChoice"],
            ItemContainerStyle = (Style)Resources["WorldRow"], MaxHeight = Math.Clamp(XamlRoot.Size.Height * .48, 100, 400),
            SelectionMode = ListViewSelectionMode.Single };
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(search); body.Children.Add(list);
        var dialog = new ContentDialog { Title = I18n.GetString("WorldTools_ChooseWorld"),
            Content = body, PrimaryButtonText = I18n.GetString("Common_Confirm"), CloseButtonText = I18n.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false };
        var empty = new TextBlock { Text = I18n.GetString("WorldTools_FilterEmpty"), TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed };
        body.Children.Add(empty);
        search.TextChanged += (_, _) =>
        {
            var filtered = choices.Where(r => r.Matches(search.Text.Trim())).ToArray();
            list.ItemsSource = filtered;
            empty.Visibility = Show(filtered.Length == 0);
        };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is DiscoveredWorldRow;
        var answer = await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot, token);
        return answer == ContentDialogResult.Primary ? list.SelectedItem as DiscoveredWorldRow : null;
    }

    private static void NavigateToMap(LocalWorld world) => NavigationService.NavigateTo("SpatialPreview",
        new SpatialPreviewNavigationParameter("", world.Id) { Standalone = world });

    private void OnCompare(object sender, RoutedEventArgs e)
    {
        if (_model is { Available: true, Left: { } left, Right: { } right })
            NavigationService.NavigateTo("SpatialWorkspace", new LocalWorldPair(left, right));
    }
    private async void OnCreate(object sender, RoutedEventArgs e) => await RunAsync(_ =>
    {
        NavigationService.NavigateTo("BackupSetup", _model!.CreateSelection());
        return Task.CompletedTask;
    });
    private void OnReturn(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Tools");
}
