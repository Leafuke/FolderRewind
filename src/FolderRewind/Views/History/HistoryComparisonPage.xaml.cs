using FolderRewind.Controls;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace FolderRewind.Views;

public sealed partial class HistoryComparisonPage : Page
{
    public HistoryComparisonPageViewModel ViewModel { get; } = new();
    private bool _compact, _reading;

    public HistoryComparisonPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
        _ = new DiffScrollPair(LeftLines, RightLines);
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
        ScrollToChange();
    }
    private void OnFileClick(object sender, ItemClickEventArgs e)
    {
        _reading = true;
        UpdatePanels();
    }
    private async void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (((ComboBox)sender).SelectedItem is ComparisonProviderChoice choice)
        {
            await ViewModel.SelectProviderAsync(choice);
            ScrollToChange();
        }
    }
    private void OnPrevious(object sender, RoutedEventArgs e) { ViewModel.MoveChange(-1); ScrollToChange(); }
    private void OnNext(object sender, RoutedEventArgs e) { ViewModel.MoveChange(1); ScrollToChange(); }
    private async void OnToggleContext(object sender, RoutedEventArgs e) { await ViewModel.ToggleContextAsync(); ScrollToChange(); }
    private void ScrollToChange()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            int index = ViewModel.ChangeRow;
            if (index < 0 || index >= LeftLines.Items.Count || index >= RightLines.Items.Count) return;
            int start = LeftLines.ActualHeight >= 120 && RightLines.ActualHeight >= 120 ? System.Math.Max(0, index - 3) : index;
            LeftLines.ScrollIntoView(LeftLines.Items[start], ScrollIntoViewAlignment.Leading);
            RightLines.ScrollIntoView(RightLines.Items[start], ScrollIntoViewAlignment.Leading);
        });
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
}
