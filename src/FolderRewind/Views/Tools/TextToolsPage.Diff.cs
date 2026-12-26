using FolderRewind.History.Merge;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class TextToolsPage
{
    private readonly BatchObservableCollection<MergeDiffLine> _left = [], _right = [];
    private ComparisonRows Rows => _expanded ? _diff!.Layout.Expanded : _diff!.Layout.Compact;

    private async Task ShowDiffAsync(ToolDiff diff, CancellationToken token)
    {
        _diff = diff;
        _change = 0;
        _expanded = false;
        LeftInfo.Text = diff.Left;
        RightInfo.Text = diff.Right;
        Summary.Text = diff.Summary;
        Fields.Text = diff.Fields;
        Fields.Visibility = Show(diff.Fields.Length > 0);
        Context.Visibility = Show(diff.Layout.CanExpand);
        LeftRows.ItemsSource = _left;
        RightRows.ItemsSource = _right;
        await DisplayRowsAsync(false, token);
        DiffResults.Visibility = Visibility.Visible;
    }

    private async Task DisplayRowsAsync(bool expanded, CancellationToken token)
    {
        var rows = expanded ? _diff!.Layout.Expanded : _diff!.Layout.Compact;
        var (left, right) = await Task.Run(() => (FileDifferencePresentation.Lines(rows, true, token),
            FileDifferencePresentation.Lines(rows, false, token)), token);
        token.ThrowIfCancellationRequested();
        _expanded = expanded;
        Context.Content = I18n.GetString(expanded ? "FileCompare_Collapse" : "FileCompare_Expand");
        _left.ReplaceAll(left);
        _right.ReplaceAll(right);
        ShowPosition();
    }

    private void Mark(bool active)
    {
        if (Rows.Changes.Count == 0) return;
        int i = Rows.Changes[_change];
        _left[i] = _left[i] with { IsCurrentHunk = active };
        _right[i] = _right[i] with { IsCurrentHunk = active };
    }

    private void ShowPosition()
    {
        int count = Rows.Changes.Count;
        Previous.IsEnabled = _change > 0;
        Next.IsEnabled = _change + 1 < count;
        Position.Text = count == 0 ? Label("NoChanges") : I18n.Format("FileCompare_Position", _change + 1, count);
        Mark(true);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_diff is null || Rows.Changes.Count == 0 || _lifetime is null) return;
            int i = Math.Max(0, Rows.Changes[_change] - 3);
            LeftRows.ScrollIntoView(_left[i], ScrollIntoViewAlignment.Leading);
            RightRows.ScrollIntoView(_right[i], ScrollIntoViewAlignment.Leading);
        });
    }
    private void Move(object sender, RoutedEventArgs args)
    {
        if (_diff is null || Rows.Changes.Count == 0) return;
        Mark(false);
        _change = Math.Clamp(_change + (ReferenceEquals(sender, Previous) ? -1 : 1), 0, Rows.Changes.Count - 1);
        ShowPosition();
    }
    private async void ToggleContext(object sender, RoutedEventArgs args) => await ExecuteAsync(token => DisplayRowsAsync(!_expanded, token));
}
