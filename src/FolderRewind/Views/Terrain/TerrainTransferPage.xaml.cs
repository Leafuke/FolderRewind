using FolderRewind.Controls;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class TerrainTransferPage : Page
{
    private SpatialTransferSelectionSet _area = new();
    private readonly SpatialTransferSelectionSet _decisions = new();
    private readonly Dictionary<SpatialPreviewCanvas, PluginV3SpatialPreview> _sessions = [];
    private SpatialPreviewCanvas SourceMap => MapWorkspace.LeftMap;
    private SpatialPreviewCanvas TargetMap => MapWorkspace.RightMap;
    private (double X, double Y, double Scale)? _originalCamera;
    private bool _refreshPending;
    private int _page;
    private TerrainProvider? _requestedProvider;
    private bool _rightOnly;
    private sealed record CellRow(SpatialTransferCell Cell, string Label) { public override string ToString() => Label; }
    private readonly Guid _operation = Guid.NewGuid();
    private TerrainProvider? _provider;
    private TerrainPreview? _preview;
    private TerrainPreview? _review;
    private IReadOnlyList<SpatialOverlayRegion> _overlays = [];
    private string _beforeResultStatus = "";
    private bool _beforeResultRightOnly;
    private string? _publishedPath;
    private CancellationTokenSource? _work;
    private bool _syncing, _loading, _left;
    private (Guid? Source, Guid? Target) _mappedInputs;
    private TerrainInput? Source => (SourceWorlds.SelectedItem as ComboBoxItem)?.Tag as TerrainInput;
    private TerrainInput? Target => (TargetWorlds.SelectedItem as ComboBoxItem)?.Tag as TerrainInput;

    public TerrainTransferPage()
    {
        InitializeComponent();
        SourceMap.SelectSingleCell = TargetMap.SelectSingleCell = true;
        MapWorkspace.LeftEmpty.Text = MapWorkspace.RightEmpty.Text = I18n.GetString("Terrain_PickOne");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(SourceMap, "TerrainSourceMap");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(TargetMap, "TerrainTargetMap");
        CellFilter.Items.Add(I18n.GetString("Terrain_AllCells"));
        foreach (var kind in Enum.GetValues<SpatialTransferCellKind>())
            CellFilter.Items.Add(I18n.GetString("Terrain_Cell" + kind));
        CellFilter.SelectedIndex = 0;
        SourceMap.ScaleChanged += (units, pixels) => { ScaleLine.Width = Math.Min(120, pixels); ScaleLabel.Text = I18n.Format("Terrain_Scale", units); };
        SourceMap.DetailsChanged += ShowDetails; TargetMap.DetailsChanged += ShowDetails;
        SourceMap.CursorChanged += ShowPosition; TargetMap.CursorChanged += ShowPosition;
        SourceMap.CameraChanged += (x, z, scale) => Sync(TargetMap, x, z, scale);
        TargetMap.CameraChanged += (x, z, scale) => Sync(SourceMap, x, z, scale);
        SourceMap.SelectionRequested += OnMapArea;
        TargetMap.SelectionRequested += OnMapArea;
        SourceMap.StatusChanged += text => ShowMapStatus(MapWorkspace.LeftEmpty, text);
        TargetMap.StatusChanged += text => ShowMapStatus(MapWorkspace.RightEmpty, text);
        Loaded += async (_, _) =>
        {
            _left = false;
            PluginV3RuntimeService.CapabilitiesChanged -= OnCapabilitiesChanged;
            PluginV3RuntimeService.CapabilitiesChanged += OnCapabilitiesChanged;
            await CheckProviderAsync();
        };
        SizeChanged += (_, _) => ResizeWorkspace();
    }
    private void ResizeWorkspace()
    {
        bool narrow = ActualWidth < 760;
        var mode = ActualWidth < 1200 ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        if (Workspace.DisplayMode != mode) { Workspace.DisplayMode = mode; Workspace.IsPaneOpen = mode == SplitViewDisplayMode.Inline; }
        MapWorkspace.ShowSides(!narrow || !_rightOnly, !narrow || _rightOnly);
        SwitchSide.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        SwitchSide.Content = I18n.GetString(_rightOnly ? "SpatialWorkspace_ShowA" : "SpatialWorkspace_ShowB");
    }
    private void OnSwitchSide(object sender, RoutedEventArgs e)
    {
        _rightOnly = !_rightOnly;
        ResizeWorkspace();
    }

    private static void ShowMapStatus(TextBlock pane, string text)
    {
        ToolTipService.SetToolTip(pane, text);
        if (text == I18n.GetString("Preview_ReadOnly") || text == I18n.GetString("Preview_Overview") || text == I18n.GetString("Preview_Partial")) text = "";
        pane.Text = text;
        pane.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCapabilitiesChanged() => DispatcherQueue.TryEnqueue(async () =>
    {
        if (_left) return;
        if (_work is not null) { _refreshPending = true; return; }
        await CheckProviderAsync();
    });

    private Task CheckProviderAsync() => RunAsync(async token =>
    {
        PluginService.Initialize();
        await PluginService.Initialization.WaitAsync(token);
        var providers = await Task.Run(TerrainTransferService.FindProviders, token);
        token.ThrowIfCancellationRequested();
        bool wasUnavailable = _provider is null;
        _provider = providers.FirstOrDefault(p => p == _requestedProvider);
        if (_provider is null)
        {
            CloseMap(SourceMap); CloseMap(TargetMap);
            ResetChoices();
            InputsPanel.Visibility = Workspace.Visibility = Visibility.Collapsed;
            ResultSummary.Text = I18n.GetString("Tools_Unavailable");
        }
        else if (wasUnavailable)
        {
            _loading = true;
            try { SourceWorlds.ItemsSource = TargetWorlds.ItemsSource = null; } finally { _loading = false; }
            InputsPanel.Visibility = Workspace.Visibility = Visibility.Visible;
            ResultSummary.Text = "";
        }
    });

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _requestedProvider = e.Parameter as TerrainProvider;
    }
    private void OnReturnTools(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Tools");
    private void ShowPosition(double x, double y) => Position.Text = $"X {Math.Floor(x):N0}  Z {Math.Floor(y):N0}";
    private void ShowDetails(string text) => MapDetails.Text = text;
    private void OnToggleList(object sender, RoutedEventArgs e) => Workspace.IsPaneOpen = !Workspace.IsPaneOpen;
    private void OnBrush(object sender, RoutedEventArgs e) => SourceMap.SelectionTool = TargetMap.SelectionTool = Brush.IsChecked == true;
    private void OnInputs(object sender, RoutedEventArgs e)
    { if (_provider is not null) InputsPanel.Visibility = InputsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible; }
    private void OnFit(object sender, RoutedEventArgs e)
    {
        if (Source is not { } s || Target is not { } t) return;
        var a = s.World.Bounds; var b = t.World.Bounds;
        SourceMap.FitBounds(new(Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY)));
    }
    private async void OnLocatePlayer(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (!await LocatePlayerAsync(token)) ResultSummary.Text = I18n.GetString("Preview_NoTargets");
    });
    private async Task<bool> LocatePlayerAsync(CancellationToken token)
    {
        if (!_sessions.TryGetValue(SourceMap, out var session)) return false;
        var nav = await session.GetNavigationTargetsAsync(token);
        var targets = nav.Targets.Where(t => t.LayerId == Source?.World.LayerId);
        var point = targets.FirstOrDefault(t => t.Id == nav.QuickTargetId) ?? targets.FirstOrDefault(t => t.Id == nav.DefaultTargetId) ?? targets.FirstOrDefault();
        return point is not null && SourceMap.Locate(point.X, point.Y);
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _left = true;
        PluginV3RuntimeService.CapabilitiesChanged -= OnCapabilitiesChanged;
        _work?.Cancel(); CloseMap(SourceMap); CloseMap(TargetMap);
        base.OnNavigatedFrom(e);
    }
    private void Sync(SpatialPreviewCanvas other, double x, double z, double scale)
    {
        if (_syncing || _loading || Source is null || Target is null || other.Camera == (x, z, scale)) return;
        _syncing = true;
        try { other.RestoreCamera(x, z, scale); }
        finally { _syncing = false; }
    }
    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_work is not null || _left) return;
        using var cancellation = new CancellationTokenSource();
        _work = cancellation; RenderButtons();
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { ResultSummary.Text = I18n.GetString("Terrain_Canceled"); }
        catch (Exception ex)
        {
            ResultSummary.Text = I18n.Format("Terrain_Failed", ex.Message);
            LogService.LogWarning(ex.ToString(), nameof(TerrainTransferPage));
        }
        finally
        {
            _work = null;
            if (!_left) RenderButtons();
            if (_refreshPending && !_left) { _refreshPending = false; await CheckProviderAsync(); }
        }
    }
    private void RenderButtons()
    {
        bool busy = _work is not null;
        Workspace.IsEnabled = _provider is not null && !busy;
        InputsPanel.IsEnabled = _provider is not null && !busy && _originalCamera is null;
        Toolbar.IsHitTestVisible = !busy;
        SourceWorlds.IsEnabled = TargetWorlds.IsEnabled = Cells.IsEnabled = Brush.IsEnabled = _originalCamera is null;
        SourceMap.SelectionTool = TargetMap.SelectionTool = _originalCamera is null && Brush.IsChecked == true;
        ResultHeader.Visibility = _originalCamera is null ? Visibility.Collapsed : Visibility.Visible;
        OriginalTargetHeader.Visibility = _originalCamera is null ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = Cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Preview.IsEnabled = !busy && Source is not null && Target is not null && Compatible && _originalCamera is null && (_area.Count > 0 || _decisions.Count > 0);
        Generate.IsEnabled = !busy && _originalCamera is null && _preview?.Plan.Groups.Any(g => g.Cells.Any(c => c.UseSource)) == true;
        OpenResult.IsEnabled = !busy && _publishedPath is not null;
        PreviewResult.IsEnabled = !busy && _publishedPath is not null && _provider is not null;
    }
    private void OnCancel(object sender, RoutedEventArgs e) => _work?.Cancel();
    // TextChanging is synchronous. A programmatic path/selection update therefore finishes before
    // subsequent user edits can invalidate the installed world, including when previewing a result.
    private void OnSourcePathChanging(TextBox sender, TextBoxTextChangingEventArgs e) => Forget(SourceWorlds, MapWorkspace?.LeftMap);
    private void OnTargetPathChanging(TextBox sender, TextBoxTextChangingEventArgs e) => Forget(TargetWorlds, MapWorkspace?.RightMap);
    private void Forget(ComboBox? choices, SpatialPreviewCanvas? map)
    {
        if (_loading || choices is null || map is null || Generate is null) return;
        _loading = true;
        try { choices.ItemsSource = null; } finally { _loading = false; }
        CloseMap(map); ResetChoices(); Changed();
    }
    private async void OnBrowseSource(object sender, RoutedEventArgs e) => await BrowseAsync(SourcePath);
    private async void OnBrowseTarget(object sender, RoutedEventArgs e) => await BrowseAsync(TargetPath);
    private async Task BrowseAsync(TextBox box)
    {
        await RunAsync(async token =>
        {
            var path = await MainWindowService.PickFolderPathAsync("FolderRewind.Terrain", MainWindowService.SuggestedPickerLocation.ComputerFolder);
            token.ThrowIfCancellationRequested();
            if (path is not null) box.Text = path;
        });
    }
    private async void OnLoad(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (_provider is null) return;
        ResetChoices();
        ResultSummary.Text = I18n.GetString("Terrain_Loading");
        var paths = new[] { SourcePath.Text.Trim(), TargetPath.Text.Trim() };
        var inputs = await Task.WhenAll(paths.Select(p => TerrainTransferService.InspectAsync(_provider, p, token)));
        token.ThrowIfCancellationRequested();
        _loading = true;
        try
        {
            for (int i = 0; i < inputs.Length; i++)
            {
                var box = i == 0 ? SourceWorlds : TargetWorlds;
                box.ItemsSource = inputs[i].Select(WorldItem).ToArray();
                box.SelectedIndex = inputs[i].Count == 1 ? 0 : -1;
            }
        }
        finally { _loading = false; }
        await ConfigureMapsAsync(token);
        ResultSummary.Text = inputs.Any(rows => rows.Count == 0) ? I18n.GetString("Terrain_NoWorld") :
            Source is null || Target is null ? I18n.GetString("Terrain_PickOne") : CompatibilityNote();
    });
    private async void OnWorldChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Generate is null || _mappedInputs == (Source?.Id, Target?.Id)) return;
        await RunAsync(async token => { await ConfigureMapsAsync(token); ResultSummary.Text = CompatibilityNote(); });
    }
    private static ComboBoxItem WorldItem(TerrainInput world) => new() { Tag = world,
        Content = $"{Path.GetFileName(world.Path)} · {world.World.DisplayName} · {world.World.Version}" };
    private bool Compatible => Source is { } s && Target is { } t && s.Directory != t.Directory
        && s.World.Compatibility.Length != 0 && s.World.Compatibility == t.World.Compatibility;
    private string CompatibilityNote()
    {
        if (Source is null || Target is null) return "";
        if (Source.Directory == Target.Directory) return I18n.GetString("Terrain_DistinctInputs");
        if (Source.World.Compatibility.Length == 0 || Target.World.Compatibility.Length == 0)
            return I18n.Format("Terrain_UnsupportedWorld", string.Join(", ", new[] { Source, Target }
                .Where(w => w.World.Compatibility.Length == 0).Select(w => $"{Path.GetFileName(w.Path)} ({w.World.Version})")));
        if (Source.World.Compatibility != Target.World.Compatibility)
            return I18n.GetString("Terrain_Incompatible");
        return Source.World.Seed != Target.World.Seed ? I18n.GetString("Terrain_Seeds") : "";
    }
    private void ResetChoices()
    {
        _area.Clear(); _decisions.Clear(); _review = _preview = null; Draw([]); _publishedPath = null; _originalCamera = null;
        PublishedResult.Visibility = Visibility.Collapsed;
        PreviewResult.Content = I18n.GetString("Terrain_PreviewResult.Content");
        Cells.ItemsSource = null; Pagination.Visibility = Visibility.Collapsed; _page = 0; MapDetails.Text = "";
    }
    private async Task ConfigureMapsAsync(CancellationToken token)
    {
        _loading = true;
        try
        {
            _mappedInputs = (Source?.Id, Target?.Id);
            ResetChoices();
            await Task.WhenAll(InstallMapAsync(SourceMap, Source, token), InstallMapAsync(TargetMap, Target, token));
            token.ThrowIfCancellationRequested();
            Changed();
            if (Source is not null && Target is not null) InputsPanel.Visibility = Visibility.Collapsed;
        }
        finally { _loading = false; }
        if (!await LocatePlayerAsync(token)) OnFit(this, new());
    }

    private void CloseMap(SpatialPreviewCanvas map)
    {
        map.Clear();
        if (_sessions.Remove(map, out var session)) TaskObserver.Observe(session.CloseAsync(), nameof(TerrainTransferPage));
    }
    private async Task InstallMapAsync(SpatialPreviewCanvas map, TerrainInput? input, CancellationToken token)
    {
        CloseMap(map);
        var pane = ReferenceEquals(map, SourceMap) ? MapWorkspace.LeftEmpty : MapWorkspace.RightEmpty;
        ShowMapStatus(pane, I18n.GetString(input is null ? "Terrain_PickOne" : "Terrain_Loading"));
        if (input is null || _provider is not { } provider) return;
        var session = await Task.Run(() => TerrainTransferService.OpenMap(provider, input), token);
        try
        {
            var description = await session.DescribeAsync(token);
            token.ThrowIfCancellationRequested();
            var layer = description.Layers.FirstOrDefault(l => l.Id == input.World.LayerId);
            if (layer is null) { ShowMapStatus(pane, I18n.GetString("Terrain_NoWorld")); return; }
            map.SetSource(session, layer, layer.Height?.DefaultValue, true, layer.DefaultViewModeId);
            _sessions.Add(map, session);
            ShowMapStatus(pane, "");
        }
        finally { if (!_sessions.ContainsValue(session)) await session.CloseAsync(); }
    }

    private void OnMapArea(SpatialPreviewBounds bounds, bool additive, bool subtract)
    {
        if (_work is not null || _originalCamera is not null || !Edit(bounds, subtract, !additive && !subtract)) return;
        var (x,z,right,bottom) = SpatialTransferSelectionSet.Grid(bounds);
        LeftX.Text = (x * 16).ToString(); TopZ.Text = (z * 16).ToString();
        RightX.Text = (right * 16).ToString(); BottomZ.Text = (bottom * 16).ToString();
    }
    private bool Edit(SpatialPreviewBounds bounds, bool subtract, bool reset = false)
    {
        try
        {
            if (_originalCamera is not null) return false;
            var next = new SpatialTransferSelectionSet();
            if (!reset) next.Apply(_area, false);
            next.Edit(bounds, subtract, false);
            var coverage = next.WithDecisions(_decisions);
            _area = next;
            Changed(coverage); return true;
        }
        catch (ArgumentOutOfRangeException) { ResultSummary.Text = I18n.GetString("Terrain_InvalidRange"); return false; }
    }
    private void OnAdd(object sender, RoutedEventArgs e) => EditRange(false);
    private void OnRemove(object sender, RoutedEventArgs e) => EditRange(true);
    private void EditRange(bool subtract)
    {
        var coordinates = new[] { LeftX, TopZ, RightX, BottomZ }.Select(box =>
            int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int n) ? (int?)n : null).ToArray();
        if (coordinates.Any(n => !n.HasValue) || coordinates[0] >= coordinates[2] || coordinates[1] >= coordinates[3])
        { ResultSummary.Text = I18n.GetString("Terrain_InvalidRange"); return; }
        Edit(new(coordinates[0]!.Value, coordinates[1]!.Value, coordinates[2]!.Value, coordinates[3]!.Value), subtract);
    }
    private void OnClear(object sender, RoutedEventArgs e) { if (_originalCamera is null) { _area.Clear(); Changed(); } }
    private void OnReset(object sender, RoutedEventArgs e)
    {
        if (_originalCamera is not null) return;
        _area.Clear(); _decisions.Clear(); Changed();
    }
    private void OnKeep(object sender, RoutedEventArgs e) => Decide(false);
    private void OnReplace(object sender, RoutedEventArgs e) => Decide(true);
    private void Decide(bool source)
    {
        if (_originalCamera is not null) return;
        if (_area.Count == 0) return;
        try { _decisions.Apply(_area, source); Changed(keepReview: true); }
        catch (ArgumentOutOfRangeException) { ResultSummary.Text = I18n.GetString("Terrain_InvalidRange"); }
    }
    private SpatialTransferSelection[] Coverage()
    {
        if (_review is null) return _area.WithDecisions(_decisions);
        var reviewed = new SpatialTransferSelectionSet();
        foreach (var rect in _review.Selections) reviewed.Edit(rect.Bounds, false, false);
        return reviewed.WithDecisions(_decisions);
    }
    private void UpdateCounts() => SelectionStatus.Text = I18n.Format("Terrain_Selected", _area.Count, _decisions.Count,
        _review?.Plan.Groups.Sum(g => g.Cells.Count) ?? 0);

    private void Changed(SpatialTransferSelection[]? coverage = null, bool keepReview = false)
    {
        _preview = null;
        if (!keepReview)
        {
            _review = null; Cells.ItemsSource = null; Pagination.Visibility = Visibility.Collapsed; _page = 0;
        }
        var rectangles = coverage ?? Coverage();
        Draw(rectangles.Select(r => new SpatialOverlayRegion(r.Bounds, r.UseSourceForOverlap ? "Modified" : "Selected")).ToArray());
        UpdateCounts();
        ResultSummary.Text = _review is null ? CompatibilityNote() : I18n.GetString("Terrain_ChoicesChanged"); RenderButtons();
    }
    private void Draw(IReadOnlyList<SpatialOverlayRegion> regions)
    { _overlays = regions; SourceMap.SetOverlays(regions); TargetMap.SetOverlays(regions); }
    private void ShowPreview(TerrainPreview preview, bool changed)
    {
        _review = _preview = preview; UpdateCounts();
        var cells = preview.Plan.Groups.SelectMany(g => g.Cells).ToArray();
        var overlays = new List<SpatialOverlayRegion>();
        foreach (var group in preview.Plan.Groups.Where(g => g.Cells.Count != 0))
        {
            if (cells.Length <= 1024)
                overlays.AddRange(group.Cells.Select(c => new SpatialOverlayRegion(new(c.X*16,c.Y*16,(c.X+1)*16,(c.Y+1)*16),
                    c.Kind switch { SpatialTransferCellKind.Fill => "Added", SpatialTransferCellKind.Locked => "Locked",
                        SpatialTransferCellKind.Different => c.UseSource ? "Modified" : "Unresolved", _ => "Automatic" })));
            else
                overlays.Add(new(new(group.Cells.Min(c=>c.X)*16,group.Cells.Min(c=>c.Y)*16,
                    (group.Cells.Max(c=>c.X)+1)*16,(group.Cells.Max(c=>c.Y)+1)*16), "Mixed", group.Cells.Count) { Aggregate = true });
        }
        Draw(overlays);
        _page = 0; UpdateCellList();
        var summary = I18n.Format("Terrain_Plan", cells.Count(c => c.Kind == SpatialTransferCellKind.Fill),
            cells.Count(c => c.Kind == SpatialTransferCellKind.Different && c.UseSource),
            cells.Count(c => c.Kind == SpatialTransferCellKind.Different && !c.UseSource),
            cells.Count(c => c.Kind == SpatialTransferCellKind.Locked), cells.Count(c => c.Kind == SpatialTransferCellKind.Equal),
            cells.Count(c => c.Kind == SpatialTransferCellKind.SourceAbsent), cells.Count(c => c.Kind == SpatialTransferCellKind.StorageOnly));
        ResultSummary.Text = (changed ? I18n.GetString("Terrain_Recheck") + Environment.NewLine : "") + summary +
            (!cells.Any(c => c.UseSource) ? Environment.NewLine + I18n.GetString("Terrain_NoChanges") : "");
    }
    private async void OnPreview(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (_provider is null || Source is not { } source || Target is not { } target) return;
        ResultSummary.Text = I18n.GetString("Terrain_Protecting");
        var preview = await TerrainTransferService.PreviewAsync(_operation, _provider, source, target, Coverage(), token);
        token.ThrowIfCancellationRequested(); ShowPreview(preview, false);
    });
    private async void OnGenerate(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (_preview is not { } preview) return;
        var pathBox = new TextBox { Header = I18n.GetString("Terrain_Output.Header"), Text = Path.Combine(
            Path.GetDirectoryName(preview.Target.Path)!, I18n.Format("Terrain_DefaultName", Path.GetFileName(preview.Target.Path))) };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(pathBox);
        var browse = new Button { Content = I18n.GetString("Terrain_ChooseOutputParent") };
        browse.Click += async (_, _) =>
        {
            var parent = await MainWindowService.PickFolderPathAsync("FolderRewind.Terrain.Output", MainWindowService.SuggestedPickerLocation.ComputerFolder);
            if (parent is not null) pathBox.Text = Path.Combine(parent, Path.GetFileName(Path.TrimEndingDirectorySeparator(pathBox.Text)));
        };
        content.Children.Add(browse);
        content.Children.Add(new TextBlock { Text = I18n.GetString("Terrain_OutputHelp.Text"), TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = I18n.GetString("Terrain_Generate.Content"), Content = content,
            PrimaryButtonText = I18n.GetString("Terrain_Generate.Content"), CloseButtonText = I18n.GetString("Terrain_Cancel.Content") };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        token.ThrowIfCancellationRequested();
        var output = pathBox.Text.Trim();
        var progress = new Progress<string>(key => { if (_work is not null && !_left) ResultSummary.Text = I18n.GetString(key); });
        var result = await TerrainTransferService.PublishAsync(preview, output, progress, token);
        if (!result.Published) { ShowPreview(result.Preview, true); return; }
        _publishedPath = output;
        PublishedResult.Visibility = Visibility.Visible;
        PublishedResultPath.Text = output;
        string message = I18n.Format("Terrain_Published", output);
        if (result.CleanupDiagnostic is { } diagnostic)
        {
            var warning = I18n.Format("Terrain_CleanupPending", diagnostic);
            ResultSummary.Text = warning;
            NotificationService.ShowWarning(message + Environment.NewLine + warning);
        }
        else
        {
            ResultSummary.Text = I18n.GetString("Terrain_ResultReady");
            NotificationService.ShowSuccess(message);
        }
    });
    private void OnOpenResult(object sender, RoutedEventArgs e)
    {
        if (_publishedPath is not null && !ShellPathService.TryOpenPath(_publishedPath, out var error))
            NotificationService.ShowError(I18n.Format("Terrain_OpenResultFailed", error ?? _publishedPath));
    }
    private async void OnPreviewResult(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (_provider is null || _publishedPath is not { } path) return;
        _loading = true;
        try
        {
            if (_originalCamera is { } camera)
            {
                await InstallMapAsync(TargetMap, Target, token);
                SourceMap.RestoreCamera(camera.X, camera.Y, camera.Scale);
                TargetMap.RestoreCamera(camera.X, camera.Y, camera.Scale);
                _originalCamera = null;
                PreviewResult.Content = I18n.GetString("Terrain_PreviewResult.Content");
                _rightOnly = _beforeResultRightOnly; ResizeWorkspace();
                TargetMap.SetOverlays(_overlays);
                ResultSummary.Text = _beforeResultStatus;
                return;
            }
            var worlds = await TerrainTransferService.InspectAsync(_provider, path, token);
            var result = worlds.Single(w => w.World.RelativeRoot == ".");
            var previous = SourceMap.Camera;
            await InstallMapAsync(TargetMap, result, token);
            TargetMap.RestoreCamera(previous.X, previous.Y, previous.Scale);
            _beforeResultStatus = ResultSummary.Text; _beforeResultRightOnly = _rightOnly;
            _originalCamera = previous;
            ResultTitle.Text = I18n.Format("Terrain_NewWorldName", Path.GetFileName(path));
            if (ActualWidth < 760) { _rightOnly = true; ResizeWorkspace(); }
            TargetMap.SetOverlays([]);
            PreviewResult.Content = I18n.GetString("Terrain_ReturnInputs");
            ResultSummary.Text = I18n.GetString("Terrain_ResultPreviewing");
        }
        finally { _loading = false; }
    });

    private void OnPrevious(object sender, RoutedEventArgs e) { if (_page > 0) _page--; UpdateCellList(); }
    private void OnNext(object sender, RoutedEventArgs e) { _page++; UpdateCellList(); }
    private void OnFilter(object sender, TextChangedEventArgs e) { _page = 0; UpdateCellList(); }
    private void OnFilterChanged(object sender, SelectionChangedEventArgs e) { _page = 0; UpdateCellList(); }
    private void UpdateCellList()
    {
        if (_review is null || Cells is null) return;
        string term = Search.Text.Trim();
        var kind = CellFilter.SelectedIndex - 1;
        var labels = Enum.GetValues<SpatialTransferCellKind>().ToDictionary(k => k, k => I18n.GetString("Terrain_Cell" + k));
        const int pageSize = 100;
        var page = _review.Plan.Groups.SelectMany(g => g.Cells)
            .Where(c => kind < 0 || (int)c.Kind == kind)
            .Where(c => term.Length == 0 || labels[c.Kind].Contains(term, StringComparison.CurrentCultureIgnoreCase)
                || $"({c.X}, {c.Y})".Contains(term, StringComparison.Ordinal))
            .Skip(_page * pageSize).Take(pageSize + 1).ToArray();
        Previous.IsEnabled = _page > 0;
        Next.IsEnabled = page.Length > pageSize;
        Pagination.Visibility = Previous.IsEnabled || Next.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        Cells.ItemsSource = page.Take(pageSize).Select(c => new CellRow(c, $"({c.X}, {c.Y}) · {labels[c.Kind]}")).ToArray();
    }
    private void OnLocateCell(object sender, SelectionChangedEventArgs e)
    {
        if (_originalCamera is null && Cells.SelectedItem is CellRow row)
        {
            _area.Clear();
            _area.Edit(new(row.Cell.X * 16, row.Cell.Y * 16, row.Cell.X * 16, row.Cell.Y * 16), false, false);
            SourceMap.Locate(row.Cell.X * 16 + 8, row.Cell.Y * 16 + 8);
            MapDetails.Text = row.Label;
            UpdateCounts();
        }
    }
}
