using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using Windows.Foundation;

namespace FolderRewind.Views;

/// <summary>The first child describes the task. Actions share its row when they fit, or wrap underneath.</summary>
public sealed partial class TaskCardPanel : Panel
{
    private const double ActionGap = 8;
    private const double ColumnGap = 16;
    private const double MinimumSummaryWidth = 220;
    private Size _measuredActions;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return new Size();

        var width = availableSize.Width;
        double actionsWidth = 0, actionsHeight = 0;
        for (var i = 1; i < Children.Count; i++)
        {
            var action = Children[i];
            if (action.Visibility == Visibility.Collapsed) continue;
            action.Measure(new Size(width, double.PositiveInfinity));
            if (actionsWidth > 0) actionsWidth += ActionGap;
            actionsWidth += action.DesiredSize.Width;
            actionsHeight = Math.Max(actionsHeight, action.DesiredSize.Height);
        }

        _measuredActions = new Size(actionsWidth, actionsHeight);
        var summaryWidth = FitsInline(width) ? width - ColumnGap - actionsWidth : width;
        Children[0].Measure(new Size(summaryWidth, double.PositiveInfinity));
        return LayoutMeasuredChildren(width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count > 0) LayoutMeasuredChildren(finalSize.Width, arrange: true);
        return finalSize;
    }

    private bool FitsInline(double width) =>
        _measuredActions.Width > 0 && width >= MinimumSummaryWidth + ColumnGap + _measuredActions.Width;

    // Both phases use the same geometry. Remeasuring a child during Arrange can restart WinUI layout.
    private Size LayoutMeasuredChildren(double width, bool arrange)
    {
        var actionsWidth = _measuredActions.Width;
        var inline = FitsInline(width);
        var summaryWidth = inline ? width - actionsWidth - ColumnGap : width;
        var summary = Children[0];
        var summaryHeight = summary.DesiredSize.Height;
        var height = inline ? Math.Max(summaryHeight, _measuredActions.Height) : summaryHeight;
        if (arrange)
            summary.Arrange(new Rect(0, (height - summaryHeight) / 2, summaryWidth, summaryHeight));

        if (actionsWidth == 0) return summary.DesiredSize;
        double x = inline ? summaryWidth + ColumnGap : 0;
        double y = inline ? 0 : height + ActionGap;
        double rowHeight = 0;
        for (var i = 1; i < Children.Count; i++)
        {
            var action = Children[i];
            if (action.Visibility == Visibility.Collapsed) continue;
            var size = action.DesiredSize;
            if (!inline && x > 0 && x + size.Width > width)
            {
                x = 0;
                y += rowHeight + ActionGap;
                rowHeight = 0;
            }
            if (arrange)
                action.Arrange(new Rect(x, inline ? (height - size.Height) / 2 : y, size.Width, size.Height));
            x += size.Width + ActionGap;
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return inline
            ? new Size(Math.Max(MinimumSummaryWidth, summary.DesiredSize.Width) + ColumnGap + actionsWidth, height)
            : new Size(Math.Max(summary.DesiredSize.Width, Math.Min(width, actionsWidth)), y + rowHeight);
    }
}
