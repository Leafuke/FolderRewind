using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;

namespace FolderRewind.Controls;

/// <summary>Synchronize two virtualized views of the same aligned rows.</summary>
internal sealed class DiffScrollPair
{
    private readonly ListView _left, _right;
    private ScrollViewer? _a, _b;
    private Panel? _leftPanel, _rightPanel;
    private int _firstLeft = -1, _firstRight = -1;
    private bool _changing;

    internal DiffScrollPair(ListView left, ListView right)
    {
        _left = left;
        _right = right;
        left.Loaded += (_, _) => left.LayoutUpdated += OnLayout;
        left.Unloaded += (_, _) =>
        {
            left.LayoutUpdated -= OnLayout;
            Detach();
        };
    }

    private static ScrollViewer? Owner(Panel panel)
    {
        for (DependencyObject? node = panel; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer viewer) return viewer;
        return null;
    }

    private void Detach()
    {
        if (_a is not null) _a.ViewChanged -= OnScroll;
        if (_b is not null) _b.ViewChanged -= OnScroll;
        _leftPanel = _rightPanel = null;
        _a = _b = null;
        _firstLeft = _firstRight = -1;
    }

    private void OnLayout(object? sender, object args)
    {
        // The list templates can materialize after Loaded, or be replaced after
        // switching files. Always bind the current items panels' scroll owners.
        if (_left.ItemsPanelRoot is not ItemsStackPanel left || _right.ItemsPanelRoot is not ItemsStackPanel right) return;
        if (left != _leftPanel || right != _rightPanel)
        {
            Detach();
            if (Owner(left) is not { } a || Owner(right) is not { } b || a == b) return;
            _leftPanel = left; _rightPanel = right;
            _a = a; _b = b;
            a.ViewChanged += OnScroll;
            b.ViewChanged += OnScroll;
        }
        int x = left.FirstVisibleIndex, y = right.FirstVisibleIndex;
        bool movedLeft = x != _firstLeft, movedRight = y != _firstRight;
        _firstLeft = x; _firstRight = y;
        if (_changing || x < 0 || y < 0 || movedLeft == movedRight || Math.Abs(x - y) <= 1 ||
            _left.Items.Count != _right.Items.Count) return;
        // A large jump (including UI Automation's ScrollPattern) can realize a
        // different range without a matching incremental scroll notification.
        var target = movedLeft ? _right : _left;
        int first = movedLeft ? x : y;
        if (first >= target.Items.Count) return;
        _changing = true;
        try { target.ScrollIntoView(target.Items[first], ScrollIntoViewAlignment.Leading); }
        finally { _changing = false; }
    }

    private void OnScroll(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_changing || sender is not ScrollViewer source) return;
        var target = source == _a ? _b : _a;
        if (target is null || Math.Abs(target.VerticalOffset - source.VerticalOffset) < 0.5) return;
        _changing = true;
        try { target.ChangeView(null, source.VerticalOffset, null, true); }
        finally { _changing = false; }
    }
}
