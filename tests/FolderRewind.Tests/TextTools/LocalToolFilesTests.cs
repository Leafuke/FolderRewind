using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class LocalToolFilesTests
{
    private string _root = "";
    private string Left => Path.Combine(_root, "left");
    private string Right => Path.Combine(_root, "right");

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("fr-text-").FullName;
        Directory.CreateDirectory(Left);
        Directory.CreateDirectory(Right);
    }

    [TestCleanup]
    public void Clean() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task ExactComparisonCatchesSameSizeAndTimeAndPairsRenamedContent()
    {
        var a = Path.Combine(Left, "config.json");
        var b = Path.Combine(Right, "config.json");
        await File.WriteAllTextAsync(a, "{\"n\":1}");
        await File.WriteAllTextAsync(b, "{\"n\":2}");
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(a));
        await File.WriteAllTextAsync(Path.Combine(Left, "old.txt"), "moved");
        await File.WriteAllTextAsync(Path.Combine(Right, "new.txt"), "moved");
        Directory.CreateDirectory(Path.Combine(Left, "empty"));
        await File.WriteAllTextAsync(Path.Combine(Right, "empty"), "");
        var fast = (await LocalToolFiles.CompareAsync(Left, Right, false, default)).ToDictionary(p => p.Relative);
        Assert.AreEqual(FolderDifference.LikelySame, fast["config.json"].Status);
        Assert.IsNull(fast["old.txt"].Match);
        var rows = (await LocalToolFiles.CompareAsync(Left, Right, true, default)).ToDictionary(p => p.Relative);
        Assert.AreEqual(FolderDifference.Modified, rows["config.json"].Status);
        Assert.AreEqual(FolderDifference.TypeChanged, rows["empty"].Status);
        Assert.AreEqual("new.txt", rows["old.txt"].Match);
        Assert.AreEqual("old.txt", rows["new.txt"].Match);
        var original = rows["config.json"].Left!;
        Assert.AreEqual("config.json", (await LocalToolFiles.OpenEntryAsync(Left, original, default)).Name);
        await File.WriteAllTextAsync(a, "{\"n\":3}");
        await Assert.ThrowsExactlyAsync<IOException>(() => LocalToolFiles.OpenEntryAsync(Left, original, default));
    }

    [TestMethod]
    public async Task CopyNeverOverwritesAndBatchExportPreservesRelativeNames()
    {
        var a = Path.Combine(Left, "a.txt");
        await File.WriteAllTextAsync(a, "keep");
        var data = new Dictionary<string, byte[]> { ["nested/a.txt"] = [1, 2, 3] };
        await Assert.ThrowsExactlyAsync<IOException>(() => LocalToolFiles.ExportAsync(Left, "a.txt", data, false, default));
        Assert.AreEqual("keep", await File.ReadAllTextAsync(a));
        var folder = await LocalToolFiles.ExportAsync(Left, "copies", data, true, default);
        CollectionAssert.AreEqual(data["nested/a.txt"], await File.ReadAllBytesAsync(Path.Combine(folder, "nested/a.txt")));
        await Assert.ThrowsExactlyAsync<IOException>(() => LocalToolFiles.ExportAsync(Left, "copies", data, true, default));
        Assert.HasCount(2, Directory.GetFileSystemEntries(Left));
    }

    [TestMethod]
    public async Task InvalidNamesAndCancellationLeaveNoPartialOutput()
    {
        var data = new Dictionary<string, byte[]> { ["nested/a.txt"] = [1, 2], ["../escape"] = [3] };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => LocalToolFiles.ExportAsync(Left, "copies", data, true, default));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => LocalToolFiles.ExportAsync(Left, "../bad", data, false, default));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => LocalToolFiles.ExportAsync(Left, "copies", data, true, cts.Token));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => LocalToolFiles.CompareAsync(Left, Right, true, cts.Token));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Left));
    }
}
