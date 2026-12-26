using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FolderRewind.Controls;

public sealed partial class SpatialWorkspaceMaps : UserControl
{
    public static readonly DependencyProperty LeftHeaderProperty = DependencyProperty.Register(
        nameof(LeftHeader), typeof(UIElement), typeof(SpatialWorkspaceMaps), new PropertyMetadata(null));
    public UIElement? LeftHeader { get => (UIElement?)GetValue(LeftHeaderProperty); set => SetValue(LeftHeaderProperty, value); }

    public static readonly DependencyProperty RightHeaderProperty = DependencyProperty.Register(
        nameof(RightHeader), typeof(UIElement), typeof(SpatialWorkspaceMaps), new PropertyMetadata(null));
    public UIElement? RightHeader { get => (UIElement?)GetValue(RightHeaderProperty); set => SetValue(RightHeaderProperty, value); }

    public static readonly DependencyProperty NavigationToolsProperty = DependencyProperty.Register(
        nameof(NavigationTools), typeof(UIElement), typeof(SpatialWorkspaceMaps), new PropertyMetadata(null));
    public UIElement? NavigationTools { get => (UIElement?)GetValue(NavigationToolsProperty); set => SetValue(NavigationToolsProperty, value); }

    internal SpatialPreviewCanvas LeftMap => LeftCanvas;
    internal SpatialPreviewCanvas RightMap => RightCanvas;
    internal TextBlock LeftEmpty => LeftMessage;
    internal TextBlock RightEmpty => RightMessage;
    public event RoutedEventHandler? FitRequested;

    public SpatialWorkspaceMaps()
    {
        InitializeComponent();
        LeftMap.UseRoundedClip = RightMap.UseRoundedClip = true;
        LeftMap.MaximumCachedTiles = RightMap.MaximumCachedTiles = 128;
        LeftMap.MaximumConcurrentRequests = RightMap.MaximumConcurrentRequests = 2;
    }

    internal void ShowSides(bool left, bool right)
    {
        LeftPane.Visibility = left ? Visibility.Visible : Visibility.Collapsed;
        RightPane.Visibility = right ? Visibility.Visible : Visibility.Collapsed;
        LeftColumn.Width = left ? new(1, GridUnitType.Star) : new(0);
        RightColumn.Width = right ? new(1, GridUnitType.Star) : new(0);
    }

    private SpatialPreviewCanvas VisibleMap => LeftPane.Visibility == Visibility.Visible ? LeftMap : RightMap;
    private void OnZoomIn(object sender, RoutedEventArgs e) => VisibleMap.Zoom(2);
    private void OnZoomOut(object sender, RoutedEventArgs e) => VisibleMap.Zoom(.5);
    private void OnFit(object sender, RoutedEventArgs e) => FitRequested?.Invoke(this, e);
}
