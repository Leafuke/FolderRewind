using FolderRewind.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace FolderRewind.Controls;

public sealed partial class FileDifferenceLine : UserControl
{
    public FileDifferenceLine()
    {
        InitializeComponent();
        DataContextChanged += (_, args) =>
        {
            // ListView reuses this control for unrelated rows.
            EditHighlight.Ranges.Clear();
            var line = args.NewValue as MergeDiffLine;
            Body.Text = line?.Text ?? "";
            if (line is { HighlightLength: > 0 })
                EditHighlight.Ranges.Add(new TextRange { StartIndex = line.HighlightStart, Length = line.HighlightLength });
        };
    }
}
