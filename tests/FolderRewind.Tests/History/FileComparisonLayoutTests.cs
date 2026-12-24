using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Tests;

[TestClass]
public sealed class FileComparisonLayoutTests
{
    private static FileDiffLine Same(int n) => new(n, $"line{n}", n, $"line{n}", FileDiffKind.Unchanged);

    [TestMethod]
    public void FoldingPreservesPairedChangesAndThreeLinesOnBothSides()
    {
        var rows = Enumerable.Range(1, 50).Select(Same).ToArray();
        foreach (int n in new[] { 10, 11, 40 })
            rows[n - 1] = Same(n) with { RightText = "edited", Kind = FileDiffKind.Modified };
        var view = FileComparisonLayout.Create(rows, default);
        Assert.IsTrue(view.CanExpand);
        CollectionAssert.AreEqual(new[] { 6, 22, 7 }, view.Compact.Rows.Where(r => r.Hidden != 0).Select(r => r.Hidden).ToArray());
        foreach (var mode in new[] { view.Compact, view.Expanded })
            CollectionAssert.AreEqual(new int?[] { 10, 40 }, mode.Changes.Select(i => mode.Rows[i].Line!.LeftNumber).ToArray());
        CollectionAssert.AreEqual(rows, view.Expanded.Rows.Select(r => r.Line!).ToArray());
    }

    [TestMethod]
    public void SparseContextRequiresEqualVerifiedContentAndSupportsOffsetLineNumbers()
    {
        FileDiffLine[] rows = [new(null, null, 1, "header", FileDiffKind.Added),
            new(5900, "old", 5901, "new", FileDiffKind.Modified)];
        var lines = string.Join('\r', Enumerable.Range(1, 5899)) + "\r";
        Assert.IsTrue(FileComparisonLayout.HasGaps(rows));
        var layout = FileComparisonLayout.Create(rows, default, lines + "old", "header\n" + lines + "new");
        Assert.AreEqual(5901, layout.Expanded.Rows.Count);
        Assert.AreEqual("5899", layout.Expanded.Rows[^2].Line!.LeftText);
        Assert.AreEqual(5900, layout.Expanded.Rows[^2].Line!.RightNumber);
        Assert.AreEqual(2, layout.Compact.Changes.Count);
        var unknown = FileComparisonLayout.Create(rows, default, lines + "old", "header\n!" + lines + "new");
        Assert.IsFalse(unknown.CanExpand);
        Assert.AreEqual(new ComparisonRow(null), unknown.Compact.Rows[1]);
        Assert.AreEqual(2, unknown.Compact.Changes.Count);
    }

    [TestMethod]
    public void PlaceholdersDoNotBreakConsecutiveChangesOrCreateFalseGaps()
    {
        FileDiffLine[] lines = [Same(1), new(2, "drop", null, null, FileDiffKind.Deleted),
            new(null, null, 2, "add", FileDiffKind.Added), Same(3)];
        Assert.IsFalse(FileComparisonLayout.HasGaps(lines));
        var layout = FileComparisonLayout.Create(lines, default);
        Assert.AreEqual(1, layout.Compact.Changes.Single());
        Assert.IsFalse(layout.CanExpand);
        Assert.IsFalse(FileComparisonLayout.Create(Enumerable.Range(1, 100).Select(Same).ToArray(), default).CanExpand);
    }

    [TestMethod]
    public void BadCoordinatesDoNotAllocateOrRepeatUnboundedContext()
    {
        var view = FileComparisonLayout.Create([Same(int.MaxValue), Same(1), Same(3)], default, "a\nb\nc", "a\nb\nc");
        Assert.IsFalse(view.CanExpand);
        Assert.IsFalse(view.Expanded.Rows.Any(r => r.Line?.LeftText == "b"));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => FileComparisonLayout.Create([Same(2)], canceled.Token));
    }

    [TestMethod]
    [DataRow("key=abc", "key=axc", "b")]
    [DataRow("a😀b", "a😃b", "😀")]
    [DataRow("xA\u0301y", "xA\u0300y", "A\u0301")]
    [DataRow("abc", "ac", "b")]
    [DataRow("ac", "abc", "")]
    public void HighlightKeepsCompleteTextElements(string text, string other, string expected)
    {
        var span = FileComparisonLayout.Highlight(text, other);
        Assert.AreEqual(expected, text.Substring(span.Start, span.Length));
    }
}
