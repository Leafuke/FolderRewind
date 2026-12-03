namespace FolderRewind.Views;

internal readonly record struct LogToolbarLayout(bool SecondRow, bool ShowLabels)
{
    internal static LogToolbarLayout Fit(double width, double filterAndGaps, double labeledCommands, double iconCommands)
    {
        const double minimumSearchWidth = 160;
        var commandSpace = width - filterAndGaps - minimumSearchWidth;
        if (commandSpace >= labeledCommands) return new(false, true);
        if (commandSpace >= iconCommands) return new(false, false);
        return new(true, width >= labeledCommands);
    }
}
