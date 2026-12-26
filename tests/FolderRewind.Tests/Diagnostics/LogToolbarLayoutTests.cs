using FolderRewind.Views;

namespace FolderRewind.Tests;

[TestClass]
public sealed class LogToolbarLayoutTests
{
    [TestMethod]
    [DataRow(860, false, true)]
    [DataRow(540, false, true)]
    [DataRow(539, false, false)]
    [DataRow(444, false, false)]
    [DataRow(443, true, true)]
    [DataRow(200, true, false)]
    public void ShrinksSearchThenHidesLabelsBeforeMovingCommands(int width, bool secondRow, bool showLabels)
    {
        var layout = LogToolbarLayout.Fit(width, filterAndGaps: 140, labeledCommands: 240, iconCommands: 144);
        Assert.AreEqual(new LogToolbarLayout(secondRow, showLabels), layout);
    }

    [TestMethod]
    public void LargerLocalizedControlsChangeTheBreakpointAtTheSameViewport()
    {
        Assert.AreEqual(new LogToolbarLayout(false, true), LogToolbarLayout.Fit(600, 140, 240, 144));
        Assert.AreEqual(new LogToolbarLayout(false, false), LogToolbarLayout.Fit(600, 180, 280, 144));
    }
}
