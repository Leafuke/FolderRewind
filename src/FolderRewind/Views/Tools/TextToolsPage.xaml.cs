using FolderRewind.Controls;
using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class TextToolsPage : Page
{
    private TextToolsViewModel? _model;
    private CancellationTokenSource? _lifetime, _operation, _filter;
    private ToolDiff? _diff;
    private int _change;
    private bool _expanded, _insidePair;
    private TextToolMode Mode => _model!.Mode;
    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private static string Label(string key) => I18n.GetString("TextTools_" + key);

    public TextToolsPage()
    {
        InitializeComponent();
        _ = new DiffScrollPair(LeftRows, RightRows);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not TextToolTarget target) return;
        _lifetime = new();
        _model = new(target);
        Title.Text = target.Title;
        Description.Text = target.Help;
        Run.Content = Label("Run" + Mode);
        Save.Content = Label(Mode == TextToolMode.Folders ? "Report" : "Save");
        BaseInput.Configure(Label("Base"), "TextToolBase", _lifetime.Token);
        LeftInput.Configure(Label(Mode switch { TextToolMode.Merge => "Ours", TextToolMode.Format => "Source", _ => "Left" }), "TextToolLeft", _lifetime.Token);
        RightInput.Configure(Label(Mode == TextToolMode.Merge ? "Theirs" : "Right"), "TextToolRight", _lifetime.Token);
        foreach (var input in new[] { BaseInput, LeftInput, RightInput })
        {
            input.Changed += InputChanged;
            input.Error += Error;
        }
        BaseInput.Visibility = Show(Mode == TextToolMode.Merge);
        RightInput.Visibility = Show(Mode != TextToolMode.Format);
        Inputs.Visibility = Show(Mode != TextToolMode.Folders);
        Folders.Visibility = Show(Mode == TextToolMode.Folders);
        Swap.Visibility = Show(Mode is TextToolMode.Compare or TextToolMode.Folders);
        CompareOptions.Visibility = Show(Mode == TextToolMode.Compare);
        FormatOptions.Visibility = Show(Mode == TextToolMode.Format);
        PluginV3RuntimeService.CapabilitiesChanged += AvailabilityChanged;
        Arrange(Surface.ActualWidth);
        UpdateActions();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        PluginV3RuntimeService.CapabilitiesChanged -= AvailabilityChanged;
        foreach (var input in new[] { BaseInput, LeftInput, RightInput })
        {
            input.Changed -= InputChanged;
            input.Error -= Error;
        }
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        base.OnNavigatedFrom(e);
    }

    private void OnResize(object sender, SizeChangedEventArgs e) => Arrange(e.NewSize.Width);
    private void Arrange(double width)
    {
        if (_model is null) return;
        static void Place(Grid grid, bool stacked, params FrameworkElement[] children)
        {
            int columns = stacked ? 1 : children.Length;
            for (int i = 0; i < grid.ColumnDefinitions.Count; i++)
                grid.ColumnDefinitions[i].Width = i < columns ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            for (int i = 0; i < children.Length; i++)
            {
                Grid.SetRow(children[i], stacked ? i : 0);
                Grid.SetColumn(children[i], stacked ? 0 : i);
            }
        }
        if (Mode == TextToolMode.Merge) Place(Inputs, width < 830, BaseInput, LeftInput, RightInput);
        else if (Mode == TextToolMode.Format) Place(Inputs, false, LeftInput);
        else Place(Inputs, width < 550, LeftInput, RightInput);
        Place(Values, width < 690, BasePane, OursPane, TheirsPane);
        Place(DiffGrid, width < 550, (FrameworkElement)DiffGrid.Children[0], RightPane);
    }

    private void AvailabilityChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_lifetime is null) return;
        if (_model?.Available != true) { _operation?.Cancel(); Error(I18n.GetString("Tools_Unavailable")); }
        UpdateActions();
    });

    private void Error(string message)
    {
        Feedback.Severity = InfoBarSeverity.Error;
        Feedback.Message = message;
        Feedback.IsOpen = true;
    }

    private void UpdateActions()
    {
        bool busy = _operation is not null;
        MainScroll.IsEnabled = !busy;
        Run.IsEnabled = Save.IsEnabled = !busy && _model!.Available;
        Working.Visibility = Show(busy);
        Spinner.IsActive = busy;
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> body)
    {
        if (_lifetime is null || _operation is not null || _model is null) return;
        if (!_model.Available) { Error(I18n.GetString("Tools_Unavailable")); return; }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operation = operation;
        Feedback.IsOpen = false;
        UpdateActions();
        try { await body(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_lifetime is not null)
                Error(ex is InvalidDataException or System.Text.DecoderFallbackException ? Label("Unsupported") : ex.Message);
        }
        finally
        {
            _operation = null;
            if (_lifetime is not null) UpdateActions();
        }
    }

    private void Back(object sender, RoutedEventArgs e)
    {
        if (_insidePair)
        {
            _insidePair = false;
            _diff = null;
            DiffResults.Visibility = Visibility.Collapsed;
            Folders.Visibility = FolderResults.Visibility = Actions.Visibility = SaveBar.Visibility = Visibility.Visible;
            Feedback.IsOpen = false;
            return;
        }
        NavigationService.NavigateTo("Tools");
    }
    private void Cancel(object sender, RoutedEventArgs e) => _operation?.Cancel();

    private void InputChanged(object? sender, EventArgs e) => Reset();
    private void Invalidate(object sender, RoutedEventArgs e) => Reset();
    private void Reset()
    {
        if (_model is null || _lifetime is null) return;
        _filter?.Cancel();
        _model.Reset();
        _diff = null;
        MergeResults.Visibility = DiffResults.Visibility = FolderResults.Visibility = FormatResults.Visibility = SaveBar.Visibility = Visibility.Collapsed;
        Feedback.IsOpen = false;
        if (Mode == TextToolMode.Format) Inputs.Visibility = Show(string.IsNullOrWhiteSpace(BatchPath.Text));
    }

    private async void PickFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var target = ((Button)sender).Tag as string;
            var path = await MainWindowService.PickFolderPathAsync("TextTools" + target);
            if (path is not null && _lifetime is not null)
                (target == "Batch" ? BatchPath : target == "Left" ? LeftFolder : RightFolder).Text = path;
        }
        catch (Exception ex) { Error(ex.Message); }
    }
    private void Single(object sender, RoutedEventArgs e) => BatchPath.Text = "";
    private void SwapInputs(object sender, RoutedEventArgs e)
    {
        if (Mode == TextToolMode.Folders) (LeftFolder.Text, RightFolder.Text) = (RightFolder.Text, LeftFolder.Text);
        else LeftInput.Swap(RightInput);
    }

    private async void RunTool(object sender, RoutedEventArgs e)
    {
        Reset();
        await ExecuteAsync(async token =>
        {
            var model = _model!;
            if (Mode == TextToolMode.Folders)
            {
                string left = LeftFolder.Text.Trim(), right = RightFolder.Text.Trim();
                bool exact = Exact.IsChecked == true;
                await Task.Run(() => model.ScanAsync(left, right, exact, token), token);
                token.ThrowIfCancellationRequested();
                FolderResults.Visibility = Visibility.Visible;
                await ApplyFilterAsync(token);
            }
            else if (Mode == TextToolMode.Merge)
            {
                if (LeftInput.Empty && RightInput.Empty && BaseInput.Empty) throw new InvalidOperationException(Label("NeedInput"));
                await ResolveAsync(null, default, token);
            }
            else if (Mode == TextToolMode.Format)
            {
                string? folder = string.IsNullOrWhiteSpace(BatchPath.Text) ? null : BatchPath.Text.Trim();
                if (folder is null && LeftInput.Empty) throw new InvalidOperationException(Label("NeedInput"));
                var file = folder is null ? LeftInput.Snapshot() : null;
                var options = new TextConversion((TextOutputEncoding)EncodingPicker.SelectedIndex,
                    (TextOutputEnding)EndingPicker.SelectedIndex, Trim.IsChecked == true,
                    FinalPicker.SelectedIndex switch { 1 => true, 2 => false, _ => null });
                await Task.Run(() => model.ConvertAsync(file, folder, options, token), token);
                token.ThrowIfCancellationRequested();
                var preview = model.Conversion!;
                Files.ItemsSource = preview.Items.Select(i => i.Relative).ToArray();
                Files.SelectedIndex = 0;
                BatchStatus.Text = I18n.Format("TextTools_BatchStatus", preview.Items.Count, preview.Skipped);
                FormatResults.Visibility = Visibility.Visible;
                RenderFormat();
            }
            else
            {
                if (LeftInput.Empty && RightInput.Empty) throw new InvalidOperationException(Label("NeedInput"));
                var a = LeftInput.Snapshot();
                var b = RightInput.Snapshot();
                var options = new TextCompareOptions(Spaces.IsChecked == true, Case.IsChecked == true, Blank.IsChecked == true);
                var diff = await Task.Run(() => model.Compare(a, b, options, token), token);
                token.ThrowIfCancellationRequested();
                await ShowDiffAsync(diff, token);
            }
            SaveBar.Visibility = Show(model.CanExport);
            OutputName.Text = model.OutputName;
        });
    }

    private async void SaveCopy(object sender, RoutedEventArgs e) => await ExecuteAsync(async token =>
    {
        var name = OutputName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.'))
            throw new InvalidOperationException(Label("InvalidName"));
        var folder = await MainWindowService.PickFolderPathAsync("TextToolsSave");
        if (folder is null) return;
        token.ThrowIfCancellationRequested();
        var target = await Task.Run(() => _model!.ExportAsync(folder, name, token), token);
        Feedback.Message = I18n.Format("TextTools_Saved", target);
        Feedback.Severity = InfoBarSeverity.Success;
        Feedback.IsOpen = true;
    });

    private async void Filter(object sender, RoutedEventArgs e)
    {
        if (_lifetime is not null) await ApplyFilterAsync(_lifetime.Token, ReferenceEquals(sender, Search));
    }
    private async Task ApplyFilterAsync(CancellationToken token, bool delay = false)
    {
        if (_model is null || FolderResults.Visibility != Visibility.Visible) return;
        _filter?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        _filter = request;
        try
        {
            if (delay) await Task.Delay(150, request.Token);
            var rows = await _model.FilterAsync(Search.Text, OnlyChanges.IsChecked == true, Tree.IsChecked == true, request.Token);
            request.Token.ThrowIfCancellationRequested();
            FolderRows.ItemsSource = rows;
            FolderStatus.Text = I18n.Format("TextTools_FolderCount", rows.Count, _model.Pairs.Count,
                _model.Pairs.Count(p => p.Status == FolderDifference.Skipped));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!request.IsCancellationRequested) Error(ex.Message); }
        finally { if (_filter == request) _filter = null; }
    }
    private async void OpenPair(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FolderToolRow row || _model is null) return;
        var pair = row.Pair;
        if (pair.IsDirectory && Tree.IsChecked == true)
        {
            if (!_model.Folded.Add(pair.Relative)) _model.Folded.Remove(pair.Relative);
            if (_lifetime is not null) await ApplyFilterAsync(_lifetime.Token);
            return;
        }
        if (!pair.Comparable) { Error(Label("NoPair")); return; }
        await ExecuteAsync(async token =>
        {
            var diff = await Task.Run(() => _model.OpenPairAsync(pair, token), token);
            token.ThrowIfCancellationRequested();
            await ShowDiffAsync(diff, token);
            _insidePair = true;
            Folders.Visibility = FolderResults.Visibility = Actions.Visibility = SaveBar.Visibility = Visibility.Collapsed;
            MainScroll.ChangeView(null, 0, null);
        });
    }

    private async Task ResolveAsync(string? id, MergeDecisionKind decision, CancellationToken token)
    {
        var b = BaseInput.Snapshot();
        var o = LeftInput.Snapshot();
        var t = RightInput.Snapshot();
        await Task.Run(() => _model!.Resolve(b, o, t, id, decision, token), token);
        token.ThrowIfCancellationRequested();
        var result = _model!.Merge!;
        var choices = _model.Choices();
        int index = Array.FindIndex(choices, c => !_model.Decisions.ContainsKey(c.Unit.Id));
        if (index < 0) index = Math.Max(0, Choices.SelectedIndex);
        Choices.ItemsSource = choices.Select(c => c.Caption).ToArray();
        Choices.SelectedIndex = choices.Length == 0 ? -1 : Math.Min(index, choices.Length - 1);
        Choices.Visibility = Values.Visibility = Show(choices.Length > 0);
        MergeStatus.Text = result.Candidate is null ? I18n.Format("TextTools_Remaining", choices.Length - _model.Decisions.Count)
            : Label(choices.Length == 0 ? "Automatic" : "Ready");
        Candidate.Visibility = SaveBar.Visibility = Show(result.Candidate is not null);
        Candidate.Text = result.Candidate is null ? "" : TextToolsViewModel.Excerpt(StandaloneTextTools.Decode(result.Candidate));
        MergeResults.Visibility = Visibility.Visible;
    }
    private void OnChoice(object sender, SelectionChangedEventArgs e)
    {
        int i = Choices.SelectedIndex;
        if (_model?.Merge is not { } merge || i < 0 || i >= merge.Conflicts.Count) return;
        var unit = merge.Conflicts[i];
        BaseValue.Text = unit.Base ?? Label("Absent");
        OursValue.Text = unit.Ours ?? Label("Absent");
        TheirsValue.Text = unit.Theirs ?? Label("Absent");
    }
    private async void Choose(object sender, RoutedEventArgs e)
    {
        if (_model?.Merge is not { } merge || Choices.SelectedIndex < 0) return;
        var id = merge.Conflicts[Choices.SelectedIndex].Id;
        var choice = Enum.Parse<MergeDecisionKind>((string)((Button)sender).Tag);
        await ExecuteAsync(token => ResolveAsync(id, choice, token));
    }

    private void ShowFormat(object sender, SelectionChangedEventArgs e) => RenderFormat();
    private void RenderFormat()
    {
        if (_model?.Conversion is not { } preview || Files.SelectedIndex < 0 || Files.SelectedIndex >= preview.Items.Count) return;
        var item = preview.Items[Files.SelectedIndex];
        Stats.Text = TextToolsViewModel.Stats(item.Source);
        static string Visible(string value) => value.Replace("\t", "⇥").Replace(" ", "·")
            .Replace("\n", "␊\n").Replace("\r", "␍\n").Replace("␍\n␊", "␍␊");
        Before.Text = Visible(item.Before);
        After.Text = Visible(item.After);
    }
}
