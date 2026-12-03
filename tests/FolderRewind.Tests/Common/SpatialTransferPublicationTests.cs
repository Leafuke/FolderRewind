using FolderRewind.Plugin.Abstractions;
using FolderRewind.History.Merge;
using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class SpatialTransferPublicationTests
{
    [TestMethod]
    public void HalfOpenRangesSelectAcrossZeroAndSupportSingleCellAndSubtraction()
    {
        var selected = new SpatialTransferSelectionSet();
        selected.Edit(new(-1, 0, 1, 16), false, false);
        Assert.AreEqual(2, selected.Count);
        selected.Edit(new(0, 0, 0, 0), false, true);
        Assert.IsTrue(selected.TryGet(0, 0, out var replace) && replace);
        Assert.IsTrue(selected.TryGet(-1, 0, out var keep) && !keep);
        selected.Edit(new(-16, 0, 0, 16), true, false);
        Assert.AreEqual(new SpatialTransferSelection(new(0, 0, 16, 16), true), selected.Snapshot().Single());
        Assert.Throws<ArgumentOutOfRangeException>(() => selected.Edit(new(0, 0, 8192, 8192), false, false));
        Assert.AreEqual(1, selected.Count);
    }

    [TestMethod]
    public void ReplacingTheCurrentSelectionPreservesOnlyExplicitEarlierDecisions()
    {
        var decisions = new SpatialTransferSelectionSet();
        var current = new SpatialTransferSelectionSet();
        current.Edit(new(-16, 0, 16, 16), false, false);
        decisions.Apply(current, true);
        current.Clear();
        current.Edit(new(0, 0, 32, 16), false, false);
        Assert.AreEqual(2, decisions.Count);
        var coverage = current.WithDecisions(decisions);
        CollectionAssert.AreEqual(new[] { new SpatialTransferSelection(new(-16, 0, 16, 16), true),
            new SpatialTransferSelection(new(16, 0, 32, 16), false) }, coverage);
        decisions.Apply(current, false);
        Assert.IsTrue(decisions.TryGet(-1, 0, out var source) && source);
        Assert.IsTrue(decisions.TryGet(0, 0, out var target) && !target);
    }

    [TestMethod]
    public async Task PublishMovesVerifiedCopyWithoutTouchingInputsOrCreatingHistory()
    {
        var root = Directory.CreateTempSubdirectory("fr-terrain-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "Source")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(root, "Base")).FullName;
            var state = Path.Combine(root, "State");
            var output = Path.Combine(root, "NewWorld");
            var original = Path.Combine(target, "level.dat");
            File.WriteAllText(original, "target metadata"); File.WriteAllText(Path.Combine(target, "session.lock"), "marker");
            Directory.CreateDirectory(Path.Combine(target, "empty"));
            File.WriteAllText(Path.Combine(source, "level.dat"), "source metadata");
            string journalPath;
            byte[] readyRecord;
            using (var publication = SpatialTransferPublication.Create(state, source, target, output, 32))
            using (var tree = SpatialTransferTree.Scan(target, ["session.lock"], default))
            {
                var (fixedInput, hashes) = await tree.FreezeAsync(publication.Result, null, default, publication);
                using (fixedInput)
                using (var actual = SpatialTransferTree.Scan(publication.Result, [], default))
                    await SpatialTransferTree.VerifyTreeAsync(actual, hashes, tree.Directories, default);
                Assert.IsFalse(Path.Exists(output));
                Assert.IsEmpty(SpatialTransferPublication.Recover(state));
                publication.Publish(default);
                journalPath = Directory.GetFiles(Path.Combine(state, "terrain-operations"), "*.json").Single();
                readyRecord = File.ReadAllBytes(journalPath);
                Assert.IsTrue(Directory.Exists(Path.Combine(output, "empty")));
                File.WriteAllText(Path.Combine(output, "level.dat"), "player used the result");
            }
            // Model a stop after the atomic move but before retirement of the ready record.
            File.WriteAllBytes(journalPath, readyRecord);
            Assert.IsEmpty(SpatialTransferPublication.Recover(state));
            Assert.IsFalse(File.Exists(journalPath));
            Assert.AreEqual("target metadata", File.ReadAllText(original));
            Assert.AreEqual("source metadata", File.ReadAllText(Path.Combine(source, "level.dat")));
            Assert.AreEqual("player used the result", File.ReadAllText(Path.Combine(output, "level.dat")));
            Assert.IsFalse(Path.Exists(Path.Combine(output, "session.lock")));
            Assert.IsFalse(Path.Exists(Path.Combine(state, "history")));
            Assert.IsEmpty(Directory.EnumerateDirectories(root, ".folderrewind-terrain-*"));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void CommittedWorldRemainsUsableWhenPrivateCleanupNeedsToRetry()
    {
        var root = Directory.CreateTempSubdirectory("fr-terrain-cleanup-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            var state = Path.Combine(root, "state");
            var output = Path.Combine(root, "published");
            var publication = SpatialTransferPublication.Create(state, source, target, output, 0);
            var scratch = Path.Combine(publication.Stage, "captured");
            using (publication.CreateFile(scratch)) { }
            using (var metadata = publication.CreateFile(Path.Combine(publication.Result, "level.dat"))) metadata.WriteByte(42);
            using (var blocked = new FileStream(scratch, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                publication.Publish(default);
                publication.Dispose();
                Assert.IsFalse(string.IsNullOrEmpty(publication.CleanupDiagnostic));
                Assert.HasCount(1, Directory.GetFiles(Path.Combine(state, "terrain-operations"), "*.json"));
                Assert.IsNotEmpty(SpatialTransferPublication.Recover(state));
                CollectionAssert.AreEqual(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(output, "level.dat")));
                File.WriteAllText(Path.Combine(output, "player.dat"), "played");
            }
            Assert.IsEmpty(SpatialTransferPublication.Recover(state));
            Assert.IsFalse(Directory.Exists(publication.Stage));
            Assert.IsEmpty(Directory.GetFiles(Path.Combine(state, "terrain-operations")));
            Assert.AreEqual("played", File.ReadAllText(Path.Combine(output, "player.dat")));
            Assert.IsEmpty(Directory.EnumerateFileSystemEntries(source));
            Assert.IsEmpty(Directory.EnumerateFileSystemEntries(target));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void RecoveryPreservesForeignDestinationAndDetectsReplacedStage()
    {
        var root = Directory.CreateTempSubdirectory("fr-transfer-recover-").FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            string state = Path.Combine(root, "state"), output = Path.Combine(root, "result");
            var publication = SpatialTransferPublication.Create(state, source, target, output, 0);
            var stage = publication.Stage;
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "player.dat"), "foreign");
            Assert.Throws<IOException>(() => publication.Publish(default));
            Assert.Throws<IOException>(() => publication.Dispose());
            Assert.IsNotEmpty(SpatialTransferPublication.Recover(state));
            Assert.AreEqual("foreign", File.ReadAllText(Path.Combine(output, "player.dat")));
            Directory.Move(output, Path.Combine(root, "moved-by-player"));
            Directory.Move(stage, Path.Combine(Path.GetDirectoryName(stage)!, "original-stage"));
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, "foreign"), "keep");
            Assert.IsNotEmpty(SpatialTransferPublication.Recover(state));
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(stage, "foreign")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task GroupReplacesOnlyDeclaredPrivateFilesAndInvalidatesStaleWriters()
    {
        var root = Directory.CreateTempSubdirectory("fr-terrain-output-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            Directory.CreateDirectory(Path.Combine(target, "region"));
            File.WriteAllBytes(Path.Combine(target, "region", "primary"), [1,2]);
            File.WriteAllBytes(Path.Combine(target, "region", "sidecar"), [3]);
            var final = Path.Combine(root, "output");
            using var publication = SpatialTransferPublication.Create(Path.Combine(root, "state"), source, target, final, 32);
            using var live = SpatialTransferTree.Scan(target, [], default);
            var (fixedInput, hashes) = await live.FreezeAsync(publication.Result, null, default, publication);
            using (fixedInput)
            {
                var scratch = Path.Combine(publication.Stage, "group");
                publication.EnsureDirectory(scratch);
                using var group = new SpatialTransferGroupOutput(publication, scratch, ["region/primary", "region/sidecar"], new SemanticMergeOutputBudget(), default);
                await Assert.ThrowsAsync<InvalidDataException>(async () => { using var escaped = await group.OpenWriteAsync("../target", default); });
                using (var stream = await group.OpenWriteAsync("region/primary", default)) await stream.WriteAsync(new byte[] { 9, 7 });
                await group.DeleteAsync("region/sidecar", default);
                await group.InstallAsync(publication.Result, hashes);
                await Assert.ThrowsAsync<ObjectDisposedException>(async () => { using var late = await group.OpenWriteAsync("region/primary", default); });
                using var actual = SpatialTransferTree.Scan(publication.Result, [], default);
                await SpatialTransferTree.VerifyTreeAsync(actual, hashes, live.Directories, default);
                publication.Publish(default);
            }
            CollectionAssert.AreEqual(new byte[] { 9, 7 }, File.ReadAllBytes(Path.Combine(final, "region", "primary")));
            Assert.IsFalse(File.Exists(Path.Combine(final, "region", "sidecar")));
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(target, "region", "primary")));
            Assert.IsTrue(File.Exists(Path.Combine(target, "region", "sidecar")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void CancellationDoesNotRemoveUnknownChildrenAddedUnderOwnedStage()
    {
        var root = Directory.CreateTempSubdirectory("fr-terrain-unknown-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            var state = Path.Combine(root, "state");
            var publication = SpatialTransferPublication.Create(state, source, target, Path.Combine(root, "output"), 0);
            string foreign = Directory.CreateDirectory(Path.Combine(publication.Result, "outside")).FullName;
            File.WriteAllText(Path.Combine(foreign, "player"), "keep");
            Assert.Throws<IOException>(() => publication.Dispose());
            Assert.IsNotEmpty(SpatialTransferPublication.Recover(state));
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(foreign, "player")));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "output")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task SparseFixedInputCannotInventAbsenceOrReadUncapturedBytes()
    {
        var root = Directory.CreateTempSubdirectory("fr-transfer-input-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            File.WriteAllText(Path.Combine(source, "captured"), "first");
            File.WriteAllText(Path.Combine(source, "other"), "second");
            using var live = SpatialTransferTree.Scan(source, ["session.lock"], default);
            var (fixedInput, _) = await live.FreezeAsync(Path.Combine(root, "fixed"), new HashSet<string> { "captured" }, default);
            using (fixedInput)
            {
                Assert.AreEqual(MergePathPresence.Present, (await fixedInput.InspectPathAsync("other", default)).Presence);
                Assert.AreEqual(MergePathPresence.Filtered, (await fixedInput.InspectPathAsync("session.lock", default)).Presence);
                Assert.AreEqual(MergePathPresence.Absent, (await fixedInput.InspectPathAsync("missing", default)).Presence);
                await Assert.ThrowsAsync<IOException>(async () => { using var stream = await fixedInput.OpenReadAsync("other", default); });
                await Assert.ThrowsAsync<InvalidDataException>(async () => { using var stream = await fixedInput.OpenReadAsync("../other", default); });
                File.WriteAllText(Path.Combine(source, "captured"), "changed after freeze");
                using var reader = new StreamReader(await fixedInput.OpenReadAsync("captured", default));
                Assert.AreEqual("first", await reader.ReadToEndAsync());
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
