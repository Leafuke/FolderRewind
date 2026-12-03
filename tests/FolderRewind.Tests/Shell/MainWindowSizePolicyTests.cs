using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class MainWindowSizePolicyTests
{
    [TestMethod]
    [DataRow(1d, 640, 480)]
    [DataRow(1.25d, 800, 600)]
    [DataRow(1.5d, 960, 720)]
    [DataRow(2d, 1280, 960)]
    public void PhysicalPixelPreferencesRespectTheDipMinimum(double scale, int width, int height)
    {
        var limits = MainWindowSizePolicy.GetLimits(scale, 3840, 2160);
        var actual = MainWindowSizePolicy.Normalize(400, 300, scale, limits);
        Assert.AreEqual(new WindowPixelSize(width, height), actual);
        Assert.AreEqual(new WindowPixelSize(Math.Max(width, 1000), Math.Max(height, 600)),
            MainWindowSizePolicy.Normalize(1000, 600, scale, limits));
        var valid = MainWindowSizePolicy.Normalize(2600, 1600, scale, limits);
        Assert.AreEqual(new WindowPixelSize(2600, 1600), valid);
    }

    [TestMethod]
    public void AWorkAreaSmallerThanTheDipMinimumStillContainsTheWholeWindow()
    {
        var limits = MainWindowSizePolicy.GetLimits(2, 1100, 800);
        Assert.AreEqual(new WindowSizeLimits(1100, 800, 1100, 800), limits);
        Assert.AreEqual(new WindowPixelSize(1100, 800), MainWindowSizePolicy.Normalize(3840, 2160, 2, limits));
    }

    [TestMethod]
    public void NonFiniteAndInvalidLegacyValuesBecomeUsableSizes()
    {
        var limits = MainWindowSizePolicy.GetLimits(1.5, 2560, 1440);
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0, -1 })
            Assert.AreEqual(new WindowPixelSize(1950, 1350), MainWindowSizePolicy.Normalize(value, value, 1.5, limits));
        Assert.AreEqual(new WindowSizeLimits(640, 480, 3840, 2160), MainWindowSizePolicy.GetLimits(double.NaN, 0, 0));
    }
}
