using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using FolderRewind.Services;
using Microsoft.Data.Sqlite;

namespace FolderRewind.Tests;

[TestClass]
public sealed class FolderCopySessionTests
{
    private string _root = null!;
    private FolderCopyRequest _request = null!;
    private string Slot => Path.Combine(_request.DestinationParent, _request.OutputName);
    private string Source(string path) => Path.Combine(_request.SourceRoot, path);
    private string Target(string path) => Path.Combine(Slot, path);

    [TestInitialize]
    public void Initialize()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Requires Windows NTFS.");
        _root = Path.Combine(Path.GetTempPath(), "FolderRewind-CopyTest-" + Guid.NewGuid().ToString("N"));
        _request = new(Guid.NewGuid().ToString("N"), "source-a", Path.Combine(_root, "source"), Path.Combine(_root, "backup"),
            "My World", Path.Combine(_root, "state"), "all");
        Directory.CreateDirectory(_request.SourceRoot);
    }
    [TestCleanup] public void Cleanup()
    {
        if (_root is not null && Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private async Task<FolderCopyResult> Run(FolderCopyRequest? request = null)
    {
        using var operation = FolderCopySession.Open(request ?? _request);
        await operation.SealAsync();
        return await operation.InstallAsync();
    }

    [TestMethod]
    public async Task SealedBytesInstallAfterSourceChangesAndOnlyChangedFilesAreRead()
    {
        Directory.CreateDirectory(Source("empty"));
        File.WriteAllText(Source("data.txt"), "original");
        using (var capture = FolderCopySession.Open(_request))
        {
            await capture.SealAsync();
            Assert.IsFalse(File.Exists(Target("data.txt")));
            File.WriteAllText(Source("data.txt"), "later");
            var result = await capture.InstallAsync();
            Assert.IsTrue(result.Complete, string.Join(", ", result.Issues));
            Assert.AreEqual(1, result.Added);
            Assert.AreEqual(1, result.CreatedDirectories);
            Assert.AreEqual("original", File.ReadAllText(Target("data.txt")));
        }
        var changed = await Run();
        Assert.IsTrue(changed.Complete, string.Join(", ", changed.Issues));
        Assert.AreEqual(1, changed.Updated);
        using var busy = File.Open(Source("data.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var unchanged = await Run();
        Assert.AreEqual(1, unchanged.Unchanged);
        Assert.AreEqual(0L, unchanged.BytesWritten);
        Assert.IsTrue(Directory.Exists(Target("empty")));
    }

    [TestMethod]
    public async Task DeletionFilterChangeExternalEditAndUnknownFilesArePreserved()
    {
        foreach (var name in new[] {"deleted", "filtered", "edited", "missing", "removed-from-both"}) File.WriteAllText(Source(name), "original");
        Assert.IsTrue((await Run()).Complete);
        File.Delete(Source("deleted"));
        File.Delete(Source("removed-from-both"));
        File.Delete(Target("removed-from-both"));
        File.Delete(Target("missing"));
        File.WriteAllText(Target("edited"), "user");
        File.WriteAllText(Target("unknown"), "external");
        var request = _request with { BoundaryFingerprint = "v2", IncludeFile = p => p != "filtered" };
        var result = await Run(request);
        Assert.IsFalse(result.Complete);
        Assert.AreEqual(2, result.Retained);
        Assert.AreEqual("edited", result.Issues.Single().RelativePath);
        Assert.AreEqual("user", File.ReadAllText(Target("edited")));
        Assert.AreEqual("external", File.ReadAllText(Target("unknown")));
        foreach (var name in new[] {"deleted", "filtered", "missing"}) Assert.AreEqual("original", File.ReadAllText(Target(name)));
    }

    [TestMethod]
    public async Task SameStatisticsTargetEditIsReportedByReadOnlyDeepVerificationAndByReplacement()
    {
        File.WriteAllText(Source("a"), "aaaa");
        await Run();
        var time = File.GetLastWriteTimeUtc(Target("a"));
        File.WriteAllText(Target("a"), "bbbb");
        File.SetLastWriteTimeUtc(Target("a"), time);
        var verify = await Run(_request with { VerifyOnly = true });
        Assert.AreEqual("verify", verify.Issues.Single().Phase);
        var update = await Run();
        Assert.AreEqual("conflict", update.Issues.Single().Phase);
        Assert.AreEqual("bbbb", File.ReadAllText(Target("a")));
    }

    [TestMethod]
    [DataRow("a")]
    [DataRow("level.dat")]
    public async Task DeepVerificationInvalidatesFastKeyForSameSizeSameTimeSourceChanges(string name)
    {
        File.WriteAllText(Source(name), "aaaa");
        await Run();
        var sourceTime = File.GetLastWriteTimeUtc(Source(name));
        File.WriteAllText(Source(name), "bbbb");
        File.SetLastWriteTimeUtc(Source(name), sourceTime);
        using (File.Open(Source(name), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var unchanged = await Run();
            Assert.IsTrue(unchanged.Complete);
            Assert.AreEqual(1, unchanged.Unchanged);
        }
        Assert.IsFalse((await Run(_request with { VerifyOnly = true })).Complete);
        Assert.AreEqual(1, (await Run()).Updated);
        Assert.AreEqual("bbbb", File.ReadAllText(Target(name)));
    }

    [TestMethod]
    public async Task ExplicitRepairChecksActualApprovedDigestAndOnlyRepairsOneFile()
    {
        File.WriteAllText(Source("a"), "source-a");
        File.WriteAllText(Source("b"), "source-b");
        var complete = (await Run()).LastCompleteUtc;
        File.WriteAllText(Target("a"), "first outside edit");
        var issue = (await Run()).Issues.Single();
        var repair = _request with { ResolveConflictPath = issue.RelativePath, ExpectedTargetDigest = issue.ObservedTargetDigest };
        File.WriteAllText(Target("a"), "second outside edit");
        File.WriteAllText(Source("b"), "later");
        var changedAgain = (await Run(repair)).Issues.Single();
        Assert.AreEqual("second outside edit", File.ReadAllText(Target("a")));
        var repaired = await Run(repair with { ExpectedTargetDigest = changedAgain.ObservedTargetDigest });
        Assert.IsTrue(repaired.Complete, string.Join(", ", repaired.Issues));
        Assert.AreEqual(1, repaired.Updated);
        Assert.AreEqual(complete, repaired.LastCompleteUtc);
        Assert.AreEqual("source-a", File.ReadAllText(Target("a")));
        Assert.AreEqual("source-b", File.ReadAllText(Target("b")));
    }

    [TestMethod]
    public async Task CoordinatedReadSharesWritersOnlyInsideTheBoundWorld()
    {
        File.WriteAllText(Source("world"), "region");
        File.WriteAllText(Source("unrelated"), "outside");
        using var game = File.Open(Source("world"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var other = File.Open(Source("unrelated"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var session = FolderCopySession.Open(_request with { StrictSeal = false, CanReadSharedSourceFile = p => p == "world" });
        await session.SealAsync(default, coordinatedLiveRead: true);
        var result = await session.InstallAsync();
        Assert.AreEqual("region", File.ReadAllText(Target("world")));
        Assert.AreEqual("unrelated", result.Issues.Single().RelativePath);
    }

    [TestMethod]
    public async Task DiskOnlyCopyUpdatesTheSameSlotAndDoesNotSeedTheNextProtectedBaseline()
    {
        Directory.CreateDirectory(Source("world"));
        File.WriteAllText(Source("world/level.dat"), "metadata");
        var file = Source("world/region");
        File.WriteAllText(file, "one");
        var stamp = File.GetLastWriteTimeUtc(file);
        Assert.IsTrue((await Run()).Complete);
        File.WriteAllText(file, "two");
        File.SetLastWriteTimeUtc(file, stamp);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var session = FolderCopySession.Open(_request))
        {
            await session.SealAsync(default, coordinatedLiveRead: false, uncoordinatedWorld: "world");
            Assert.IsTrue((await session.InstallAsync()).Complete);
        }
        Assert.AreEqual("two", File.ReadAllText(Target("world/region")));

        File.WriteAllText(file, "six");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.IsTrue((await Run()).Complete);
        Assert.AreEqual("six", File.ReadAllText(Target("world/region")));
    }

    [TestMethod]
    public async Task DiskOnlyCopyDoesNotReuseAFormerLiveWorldsStagingAfterTheActiveWorldChanges()
    {
        foreach (var world in new[] { "world-a", "world-b" })
        {
            Directory.CreateDirectory(Source(world));
            File.WriteAllText(Source($"{world}/level.dat"), "metadata");
            File.WriteAllText(Source($"{world}/region"), "one");
        }
        var first = Source("world-a/region");
        var stamp = File.GetLastWriteTimeUtc(first);
        Assert.IsTrue((await Run()).Complete);
        File.WriteAllText(first, "two");
        File.SetLastWriteTimeUtc(first, stamp);
        using (File.Open(Target("world-a/region"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var pending = FolderCopySession.Open(_request))
        {
            await pending.SealAsync(default, false, "world-a");
            Assert.IsFalse((await pending.InstallAsync()).Complete);
        }

        File.WriteAllText(first, "six");
        File.SetLastWriteTimeUtc(first, stamp);
        using (var next = FolderCopySession.Open(_request))
        {
            await next.SealAsync(default, false, "world-b");
            Assert.IsTrue((await next.InstallAsync()).Complete);
        }
        Assert.AreEqual("six", File.ReadAllText(Target("world-a/region")));
    }

    [TestMethod]
    public async Task DiskOnlyCopyRejectsNamespaceChangesBeforeReplacingTheCopy()
    {
        Directory.CreateDirectory(Source("world"));
        File.WriteAllText(Source("world/level.dat"), "metadata");
        File.WriteAllText(Source("world/region"), "old");
        File.WriteAllText(Source("sibling"), "sibling");
        Assert.IsTrue((await Run()).Complete);
        File.WriteAllText(Source("world/region"), "new");
        using var session = FolderCopySession.Open(_request with { ForceRead = path =>
        {
            if (path == "sibling") File.WriteAllText(Source("world/new-region"), "new file");
            return true;
        }});
        await Assert.ThrowsExactlyAsync<FolderCopyException>(() => session.SealAsync(default, false, "world"));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => session.InstallAsync());
        Assert.AreEqual("old", File.ReadAllText(Target("world/region")));
    }

    [TestMethod]
    public async Task PluginRiskViewReadsChangedAfterEnumerationBytesFromTheLocalSealedFile()
    {
        File.WriteAllText(Source("a"), "first");
        await Run();
        using var session = FolderCopySession.Open(_request with { ForceRead = path =>
        {
            File.WriteAllText(Source(path), "second");
            return true;
        }});
        await session.SealAsync();
        File.WriteAllText(Source("a"), "after release");
        CollectionAssert.AreEqual(new[] {"a"}, session.RiskPaths.ToArray());
        using var view = session.OpenRiskView(2, 1024);
        var batch = await view.OpenRiskFilesAsync(["a","outside"], default);
        Assert.HasCount(1, batch);
        using var read = new StreamReader(batch["a"]);
        Assert.AreEqual("second", await read.ReadToEndAsync());
    }

    [TestMethod]
    public async Task CollisionAfterSealingAndPhysicalSlotReplacementAreRejected()
    {
        File.WriteAllText(Source("a"), "source");
        using (var capture = FolderCopySession.Open(_request))
        {
            await capture.SealAsync();
            File.WriteAllText(Target("a"), "user");
            Assert.IsFalse((await capture.InstallAsync()).Complete);
        }
        Directory.Move(Slot, Slot + "-old");
        Directory.CreateDirectory(Slot);
        Assert.ThrowsExactly<FolderCopyException>(() => FolderCopySession.Open(_request));
        Assert.AreEqual("user", File.ReadAllText(Path.Combine(Slot + "-old", "a")));
    }

    [TestMethod]
    public async Task SharingFailuresHaveSourcePathAndOnlyOrdinarySourceCanPartiallyInstall()
    {
        File.WriteAllText(Source("locked"), "busy");
        File.WriteAllText(Source("other"), "readable");
        using var busy = File.Open(Source("locked"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using (var online = FolderCopySession.Open(_request))
        {
            var error = await Assert.ThrowsExactlyAsync<FolderCopyException>(() => online.SealAsync());
            Assert.AreEqual("source", error.Side);
            Assert.AreEqual("locked", error.RelativePath);
            Assert.AreEqual(32, error.NativeErrorCode);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => online.InstallAsync());
        }
        Assert.IsFalse(File.Exists(Target("other")));
        var ordinary = await Run(_request with { StrictSeal = false });
        Assert.AreEqual(1, ordinary.Added);
        Assert.IsNull(ordinary.LastCompleteUtc);
        Assert.AreEqual("source", ordinary.Issues.Single().Side);
    }

    [TestMethod]
    public async Task RetryAfterTargetLockUsesConfirmedSealedBytesEvenWhenLiveSourceIsExclusivelyOpen()
    {
        File.WriteAllText(Source("region"), "old");
        await Run();
        File.WriteAllText(Source("region"), "new confirmed capture");
        using (var syncClient = File.Open(Target("region"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = await Run();
            Assert.AreEqual("target", blocked.Issues.Single().Side);
        }
        using var game = File.Open(Source("region"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var retry = await Run();
        Assert.IsTrue(retry.Complete, string.Join(", ", retry.Issues));
        Assert.AreEqual("new confirmed capture", File.ReadAllText(Target("region")));
        Assert.IsEmpty(Directory.GetFiles(_request.StateRoot, "*.sealed", SearchOption.AllDirectories));
    }

    [TestMethod]
    public void PhysicalLockAndOwnershipAreIndependentOfConfigAndOverlapIsRejected()
    {
        using (var hold = FolderCopySession.Open(_request))
            Assert.ThrowsExactly<FolderCopyException>(() => FolderCopySession.Open(_request with { ConfigId = "other" }));
        Assert.ThrowsExactly<FolderCopyException>(() => FolderCopySession.Open(_request with { ConfigId = "other" }));
        Assert.ThrowsExactly<FolderCopyException>(() => FolderCopySession.Open(_request with { DestinationParent = Source("backup") }));
        Assert.IsFalse(Directory.Exists(Source("backup")));
        Assert.ThrowsExactly<FolderCopyException>(() => FolderCopySession.Open(_request with { OutputName = "other", DestinationParent = Slot }));
    }

    [TestMethod]
    public async Task AnotherProcessCannotTakeTheActiveDestinationLock()
    {
        using var session = FolderCopySession.Open(_request);
        var control = Path.Combine(_request.DestinationParent, FolderCopySession.ControlDirectoryName);
        var marker = Directory.GetFiles(control, "*.owner").Single();
        var start = PowerShell("try { $f=[IO.File]::Open($env:FR_COPY_TEST_LOCK,'Open','ReadWrite','None'); $f.Dispose(); exit 1 } catch { if (($_.Exception.GetBaseException().HResult -band 65535) -eq 32) { exit 0 }; exit 2 }");
        start.Environment["FR_COPY_TEST_LOCK"] = Path.ChangeExtension(marker, ".lock");
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode);
    }

    [TestMethod]
    public async Task SourceAndDestinationJunctionsNeverTraverseIntoAnUnrelatedTree()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "proof"), "external");
        var sourceLink = Source("alias");
        await Junction(sourceLink, outside);
        using (var operation = FolderCopySession.Open(_request))
        {
            var failure = await Assert.ThrowsExactlyAsync<FolderCopyException>(() => operation.SealAsync());
            Assert.AreEqual("source", failure.Side);
            Assert.AreEqual("alias", failure.RelativePath);
        }
        Directory.Delete(sourceLink);
        Directory.CreateDirectory(Source("sub"));
        File.WriteAllText(Source("sub/proof"), "ours");
        Assert.IsTrue((await Run()).Complete);
        Directory.Move(Target("sub"), Target("saved-sub"));
        await Junction(Target("sub"), outside);
        try
        {
            var blocked = await Run();
            Assert.IsFalse(blocked.Complete);
            Assert.IsTrue(blocked.Issues.Any(x => x.RelativePath == "sub" && x.Side == "target"));
            Assert.AreEqual("external", File.ReadAllText(Path.Combine(outside, "proof")));
        }
        finally { Directory.Delete(Target("sub")); }
    }

    private static ProcessStartInfo PowerShell(string script) => new("powershell.exe")
    {
        UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }
    };
    private static async Task Junction(string path, string target)
    {
        var start = PowerShell("New-Item -ItemType Junction -Path $env:FR_COPY_TEST_LINK -Target $env:FR_COPY_TEST_TARGET -ErrorAction Stop | Out-Null");
        start.Environment["FR_COPY_TEST_LINK"] = path;
        start.Environment["FR_COPY_TEST_TARGET"] = target;
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(1, true)]
    public void InterruptedInitializationRequiresItsOriginalEmptyPhysicalSlot(int markerCount, bool externalContent)
    {
        using (var initial = FolderCopySession.Open(_request)) { }
        var control = Path.Combine(_request.DestinationParent, FolderCopySession.ControlDirectoryName);
        var marker = Directory.GetFiles(control, "*.owner").Single();
        var claim = Directory.GetFiles(control, "*.claim").Single();
        using var doc = JsonDocument.Parse(File.ReadAllText(marker));
        var fields = doc.RootElement;
        var dbPath = Directory.GetFiles(_request.StateRoot, "state.sqlite", SearchOption.AllDirectories).Single();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,Pooling=false}.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO initializing SELECT slot,owner,$parent,$physical FROM binding; DELETE FROM binding;";
            cmd.Parameters.AddWithValue("$parent", fields.GetProperty("Parent").GetString());
            cmd.Parameters.AddWithValue("$physical", fields.GetProperty("Slot").GetString());
            cmd.ExecuteNonQuery();
        }
        if (markerCount < 2) File.Delete(marker);
        if (markerCount < 1) File.Delete(claim);
        if (externalContent)
        {
            File.WriteAllText(Target("foreign"), "external");
            Assert.ThrowsExactly<FolderCopyException>(() => FolderCopySession.Open(_request));
            Assert.AreEqual("external", File.ReadAllText(Target("foreign")));
        }
        else
        {
            using var resumed = FolderCopySession.Open(_request);
            Assert.AreEqual(File.ReadAllText(claim), File.ReadAllText(marker));
        }
    }

    [TestMethod]
    public async Task LostManifestCannotClaimAnExistingOwnedSlot()
    {
        File.WriteAllText(Source("save"), "v1");
        await Run();
        File.Delete(Directory.GetFiles(_request.StateRoot, "state.sqlite", SearchOption.AllDirectories).Single());
        Assert.ThrowsExactly<FolderCopyException>(() => FolderCopySession.Open(_request));
        Assert.AreEqual("v1", File.ReadAllText(Target("save")));
        Assert.IsTrue((await Run(_request with { VerifyOnly = true })).Complete);
        Assert.IsEmpty(Directory.GetFiles(_request.StateRoot, "state.sqlite", SearchOption.AllDirectories));
    }

    [TestMethod]
    [DataRow("con.txt")]
    [DataRow("../elsewhere")]
    [DataRow(".folderrewind-copy")]
    [DataRow("x ")]
    [DataRow("NUL")]
    public void RejectsUnsafeOutputNames(string name) => Assert.IsFalse(FolderCopySession.IsValidOutputName(name));

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RestartReconcilesRealReplacementEvidenceAndKeepsRacingExternalBytes(bool installed, bool raced)
    {
        File.WriteAllText(Source("a"), "old");
        await Run();
        File.WriteAllText(Source("a"), "new contents");
        var control = Path.Combine(_request.DestinationParent, FolderCopySession.ControlDirectoryName);
        var workspace = Directory.GetDirectories(control).Single();
        var token = Guid.NewGuid().ToString("N");
        var staged = Path.Combine(workspace, token + ".new");
        var backup = Path.Combine(workspace, token + ".old");
        File.Copy(Source("a"), staged);
        var database = Directory.GetFiles(_request.StateRoot, "state.sqlite", SearchOption.AllDirectories).Single();
        var slotKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((_request.FolderId + "\0" + Slot).ToUpperInvariant())));
        using (var store = new FolderCopyStore(database, slotKey))
        {
            var existing = store.Entries()["a"];
            var stagedInfo = FolderCopyFileSystem.Inspect(staged)!;
            store.Record(new("a", token, existing.Hash, existing.Identity, stagedInfo.Identity, stagedInfo.Size,
                File.GetLastWriteTimeUtc(Source("a")).Ticks, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(staged))),
                store.Binding()!.Value.SourceIdentity + ":" + _request.BoundaryFingerprint));
        }
        if (raced) File.WriteAllText(Target("a"), "external race");
        if (installed) File.Replace(staged, Target("a"), backup);
        var result = await Run();
        if (raced)
        {
            Assert.AreEqual("conflict", result.Issues.Single().Phase);
            Assert.AreEqual("external race", File.ReadAllText(backup));
        }
        else
        {
            Assert.IsTrue(result.Complete, string.Join(", ", result.Issues));
            Assert.IsFalse(File.Exists(backup));
            Assert.AreEqual("new contents", File.ReadAllText(Target("a")));
        }
    }
}

