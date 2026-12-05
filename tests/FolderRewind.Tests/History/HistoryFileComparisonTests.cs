using FolderRewind.History.Domain;
using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryFileComparisonTests
{
    [TestMethod]
    public async Task CandidatePreviewLimitsCROnlyFilesAndKeepsCompleteEncodingAndLineEndingMetadata()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(root, "entry");
            var encoding = new System.Text.UnicodeEncoding(true, true, true);
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("x\r", 5001)) + "y\nlast\r\n", encoding);
            var file = (await MergeTreeManifest.ReadAsync(root, _ => true, default)).Files["entry"];
            var preview = await MergeFilePreview.ReadVerifiedAsync(file, root, default);
            Assert.AreEqual(MergePreviewKind.Limited, preview.Kind);
            Assert.AreEqual(5000, preview.Text.Count(c => c == '\r'));
            Assert.AreEqual(new FileTextFormat("UTF-16 BE", true, "LF+CR+CRLF", true), preview.TextFormat);
            Assert.AreEqual(file.Digest, preview.ContentDigest);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class Probe(Func<FileComparisonRequest, Task<FileComparisonResult?>> body) : IFileComparisonCapability
    {
        public string ProviderId => "probe";
        public ValueTask<FileComparisonResult?> CompareAsync(FileComparisonRequest request, PluginInvocationContext context) => new(body(request));
    }
    private sealed class Lease : IDisposable
    {
        internal readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Released.TrySetResult();
    }
    private static Task<FileComparisonResult?> Invoke(Probe provider, Lease lease, ComparisonInputFile file, CancellationToken token = default)
        => FileComparisonInvocation.RunAsync(provider, new(new("com.test.compare"), null!, token, default), lease,
            new(new("folderrewind.core"), "default"), Guid.NewGuid(), "entry", file, file, token);

    [TestMethod]
    public async Task CancelingAnUncooperativeComparisonRevokesInputBeforeRuntimeLeaseDrains()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new Lease();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "entry"), "data");
            var file = (await MergeTreeManifest.ReadAsync(root, _ => true, default)).Files["entry"];
            using var cancellation = new CancellationTokenSource();
            var pending = Invoke(new(async request =>
            {
                opened.SetResult(await request.Left.Content!.OpenReadAsync(default));
                await release.Task;
                return null;
            }), lease, new("v", "r", MergePathPresence.Present, root, file), cancellation.Token);
            var stream = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.IsFalse(lease.Released.Task.IsCompleted);
            Assert.ThrowsExactly<ObjectDisposedException>(() => stream.ReadByte());
        }
        finally
        {
            release.TrySetResult();
            await lease.Released.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task EnforcesResultLimitsAndAlwaysLabelsTruncatedInput()
    {
        var file = new ComparisonInputFile("v", "r", MergePathPresence.Present, Path.GetTempPath(),
            new("unopened", "unused", FileComparisonLimits.Default.MaximumReadBytesPerSide + 1L));
        var empty = new FileComparisonResult(1, [], [], null, null, false);
        var result = await Invoke(new(_ => Task.FromResult<FileComparisonResult?>(empty)), new(), file);
        Assert.IsTrue(result!.IsTruncated);
        var oversized = empty with { Fields = Enumerable.Repeat(new FileFieldChange("/x", 1, 2), FileComparisonLimits.Default.MaximumFields + 1).ToArray() };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Invoke(new(_ => Task.FromResult<FileComparisonResult?>(oversized)), new(), file));
    }

    [TestMethod]
    public async Task FileGrantsExposeOnlyTheVerifiedPrefixAndRevokeAllReaders()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(root, "entry"), [1, 2, 3, 4, 5]);
            var tree = await MergeTreeManifest.ReadAsync(root, _ => true, default);
            var file = tree.Files["entry"];
            using var grant = new ComparisonFileAccess("v1", "r1", MergePathPresence.Present, root, file, 2, default);
            var one = await grant.Side.Content!.OpenReadAsync(default);
            var two = await grant.Side.Content.OpenReadAsync(default);
            Assert.AreEqual(5L, grant.Side.Length);
            Assert.AreEqual(2L, one.Length);
            Assert.AreEqual(1, one.ReadByte()); Assert.AreEqual(2, one.ReadByte()); Assert.AreEqual(-1, one.ReadByte());
            Assert.AreEqual(1, two.ReadByte());
            grant.Dispose();
            Assert.ThrowsExactly<ObjectDisposedException>(() => two.ReadByte());
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => grant.OpenReadAsync(default).AsTask());
            using var excluded = new ComparisonFileAccess("v1", "r1", MergePathPresence.Filtered, root, file, 2, default);
            Assert.IsNull(excluded.Side.Content); Assert.IsNull(excluded.Side.Length);
            await File.WriteAllBytesAsync(Path.Combine(root, "entry"), [1, 2, 3, 4, 6]);
            using var changed = new ComparisonFileAccess("v1", "r1", MergePathPresence.Present, root, file, 2, default);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => changed.OpenReadAsync(default).AsTask());
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void MissingFilesDistinguishExactFileInventoryFiltersAndUnknownLegacyCoverage()
    {
        var id = SourceId.New();
        SourceVersion Version(EffectiveSourceBoundarySnapshot boundary, bool legacy = false) => new(VersionId.New(), new HistoryConfigId("fixture"),
            id, [], DateTimeOffset.UtcNow, null, CaptureScope.PartialSource, CaptureOutcome.Recovered, [],
            new("fixture", Path.GetTempPath()), null, new(legacy ? HistoryOrigin.LegacyMigration : HistoryOrigin.Native, "", ""), boundary);
        var filtered = EffectiveSourceBoundarySnapshot.CreateTyped(EffectiveBoundaryScopeMode.All, [], EffectiveBoundaryFilterMode.Blacklist,
            [new("logs/", PathFilterTarget.Directory)], false);
        var a = MergeTreeManifest.Create(new[] { "notes.txt", "logs/a.txt", "stay.txt" }.ToDictionary(path => path, path => new MergeFileValue(path, "a", 1)));
        var b = MergeTreeManifest.Create(new[] { "new.txt", "stay.txt" }.ToDictionary(path => path, path => new MergeFileValue(path, "b", 1)));
        var left = new HistoryFileComparisonInput(Version(EffectiveSourceBoundarySnapshot.All), a, true);
        var known = HistoryFileComparisonInput.Compare(left, new(Version(filtered), b, true), default).ToDictionary(row => row.Path);
        Assert.AreEqual(HistoryFileChangeKind.Deleted, known["notes.txt"].Kind);
        Assert.AreEqual(HistoryFileChangeKind.Filtered, known["logs/a.txt"].Kind);
        Assert.AreEqual(HistoryFileChangeKind.Added, known["new.txt"].Kind);
        Assert.AreEqual(HistoryFileChangeKind.Modified, known["stay.txt"].Kind);
        var legacy = HistoryFileComparisonInput.Compare(left, new(Version(EffectiveSourceBoundarySnapshot.All, true), b, false), default).ToDictionary(row => row.Path);
        Assert.AreEqual(MergePathPresence.Unknown, legacy["notes.txt"].Right);
        Assert.AreEqual(HistoryFileChangeKind.Modified, legacy["stay.txt"].Kind);
        Assert.AreEqual(MergePathPresence.Unknown, new HistoryFileComparisonInput(Version(filtered), b, false).Presence("notes.txt"));
    }
}
