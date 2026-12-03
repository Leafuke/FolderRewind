using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Globalization;
using Windows.Foundation;

namespace FolderRewind.Controls;

/// <summary>Fits a source path to the allocated column, keeping its root and the longest useful tail.</summary>
public sealed partial class FolderPathLabel : Grid
{
    public static readonly DependencyProperty PathProperty = DependencyProperty.Register(
        nameof(Path), typeof(string), typeof(FolderPathLabel),
        new PropertyMetadata(string.Empty, (owner, _) => ((FolderPathLabel)owner).Fit()));

    private readonly TextBlock _measure = new();
    public string Path { get => (string)GetValue(PathProperty); set => SetValue(PathProperty, value); }

    public FolderPathLabel()
    {
        SizeChanged += (_, _) => Fit();
        Loaded += (_, _) => Fit();
    }

    private bool Fits(string text)
    {
        _measure.Text = text;
        _measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _measure.DesiredSize.Width <= ActualWidth;
    }

    private void Fit()
    {
        var path = Path ?? string.Empty;
        ToolTipService.SetToolTip(this, path);
        if (Children.Count == 0 || Children[0] is not TextBlock label) return;
        _measure.FontSize = label.FontSize;
        _measure.FontWeight = label.FontWeight;
        _measure.FontFamily = label.FontFamily;
        if (ActualWidth <= 0 || Fits(path)) { label.Text = path; return; }
        var root = System.IO.Path.GetPathRoot(path) ?? string.Empty;
        var tail = path[root.Length..];
        var separator = System.IO.Path.DirectorySeparatorChar;
        var rootWithSeparator = root.Length == 0 || System.IO.Path.EndsInDirectorySeparator(root) ? root : root + separator;
        var prefix = rootWithSeparator + "…" + separator;
        for (var i = 0; i < tail.Length; i++)
        {
            if (tail[i] is not ('\\' or '/') || i + 1 == tail.Length) continue;
            var candidate = prefix + tail[(i + 1)..];
            if (Fits(candidate)) { label.Text = candidate; return; }
        }
        var leaf = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(tail));
        var indices = StringInfo.ParseCombiningCharacters(leaf);
        var lo = 0;
        var hi = indices.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Fits(prefix + leaf[indices[mid]..])) hi = mid;
            else lo = mid + 1;
        }
        label.Text = lo < indices.Length ? prefix + leaf[indices[lo]..] : root + "…";
    }
}
