using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace FolderRewind.Views;

public sealed partial class HistoryComparisonPage : Page
{
    public HistoryComparisonPageViewModel ViewModel { get; } = new();
    private bool _compact, _reading, _sync;
    private ScrollViewer? _leftScroll, _rightScroll;

    public HistoryComparisonPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is HistoryComparisonNavigation navigation) await ViewModel.InitializeAsync(navigation);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        TaskObserver.Observe(ViewModel.DisposeAsync().AsTask(), "Close history comparison");
        base.OnNavigatedFrom(e);
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else NavigationService.NavigateTo("History");
    }
    private async void OnStart(object sender, RoutedEventArgs e) => await ViewModel.StartAsync();
    private void OnMoreVersions(object sender, RoutedEventArgs e) => ViewModel.LoadVersions();
    private void OnMoreFiles(object sender, RoutedEventArgs e) => ViewModel.LoadFiles();
    private async void OnExportLeft(object sender, RoutedEventArgs e) => await ViewModel.ExportAsync(true);
    private async void OnExportRight(object sender, RoutedEventArgs e) => await ViewModel.ExportAsync(false);
    private async void OnFileSelected(object sender, SelectionChangedEventArgs e)
    {
        var choice = FilesList.SelectedItem as ComparisonPathItem;
        _reading = choice is not null;
        UpdatePanels();
        await ViewModel.OpenFileAsync(choice);
    }
    private void OnFileClick(object sender, ItemClickEventArgs e)
    {
        _reading = true;
        UpdatePanels();
    }
    private async void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (((ComboBox)sender).SelectedItem is ComparisonProviderChoice choice) await ViewModel.SelectProviderAsync(choice);
    }
    private void OnBackToFiles(object sender, RoutedEventArgs e)
    {
        _reading = false; UpdatePanels(); FilesList.Focus(FocusState.Keyboard);
    }
    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _compact = e.NewSize.Width < 760;
        UpdatePanels();
    }
    private void UpdatePanels()
    {
        if (FilesPanel is null) return;
        FilesColumn.Width = _compact ? new GridLength(0) : new GridLength(268);
        Grid.SetColumn(FilesPanel, _compact ? 1 : 0);
        FilesPanel.Visibility = _compact && _reading ? Visibility.Collapsed : Visibility.Visible;
        Detail.Visibility = _compact && !_reading ? Visibility.Collapsed : Visibility.Visible;
        BackToFiles.Visibility = _compact ? Visibility.Visible : Visibility.Collapsed;
    }
    private void OnDetailSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (RightPane is null) return;
        bool stacked = e.NewSize.Width < 530;
        RightColumn.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        RightRow.Height = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(RightPane, stacked ? 0 : 1); Grid.SetRow(RightPane, stacked ? 1 : 0);
    }
    private void OnContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var (id, name) = args.InRecycleQueue ? ("", "") : args.Item switch
        {
            ComparisonVersionChoice v => (v.AutomationId, v.AccessibleName),
            ComparisonPathItem f => (f.AutomationId, f.AccessibleName),
            MergeDiffLine line => ("", line.AccessibleName),
            _ => ("", "")
        };
        AutomationProperties.SetAutomationId(args.ItemContainer, id);
        AutomationProperties.SetName(args.ItemContainer, name);
    }
    private void OnLinesLoaded(object sender, RoutedEventArgs e)
    {
        var scroll = FindScroll((DependencyObject)sender);
        if (scroll is null || scroll == _leftScroll || scroll == _rightScroll) return;
        if (ReferenceEquals(sender, LeftLines)) _leftScroll = scroll; else _rightScroll = scroll;
        scroll.ViewChanged += (_, _) =>
        {
            if (_sync || RightColumn.Width.Value == 0) return;
            _sync = true;
            (scroll == _leftScroll ? _rightScroll : _leftScroll)?.ChangeView(null, scroll.VerticalOffset, null, true);
            _sync = false;
        };
    }
    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }
}
