using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Services;
using System.Security.Cryptography;
using System.Text.Json;

namespace FolderRewind.Tests;

[TestClass]
public sealed class FolderTransferTests
{
    [TestMethod]
    [DataRow("../parent")]
    [DataRow("C:/elsewhere")]
    [DataRow("dir/CON.txt")]
    [DataRow("dir /file")]
    [DataRow("dir\\file")]
    public void InvalidManifestCannotCreateFiles(string path)
    {
        var id = Guid.NewGuid();
        var manifest = new FolderTransferManifest(1, id, "offer", [new(path, true, 0, null)]);
        Assert.ThrowsExactly<InvalidDataException>(() => manifest.Validate(id));
    }

    [TestMethod, TestCategory("ExternalTool")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationAtPublicationBoundaryCanResumeAfterRestart(bool markerAlreadyVisible)
    {
        var exe = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Directory.CreateTempSubdirectory("FR-transfer-cancel-").FullName;
        try
        {
            var config = Path.Combine(root, "rclone.conf");
            File.WriteAllText(config, "[delivery]\ntype = local\n");
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            await File.WriteAllTextAsync(Path.Combine(source, "test.txt"), "confirmed content");
            var jobs = Path.Combine(root, "jobs");
            RcloneExecutionContext Open() => new(exe, config, root, "delivery:target", Path.Combine(root, "rclone-tasks"));
            Guid id;
            FolderTransferTarget target;
            using (var context = Open())
            {
                var service = new FolderTransferService(jobs);
                target = new("shared", "revision", context.RemoteRoot, context.RevisionEvidence);
                id = (await service.PrepareAsync(source, target, default)).Send.Id;
                var remote = Path.Combine(root, "target", "_folderrewind", "transfers", "v1", id.ToString("N"));
                var boundary = markerAlreadyVisible ? Path.Combine(remote, "complete.v1.json") : Path.Combine(remote, "files", "test.txt");
                using var cancel = new CancellationTokenSource();
                context.TargetGuard = () => { if (File.Exists(boundary)) cancel.Cancel(); };
                await Assert.ThrowsAsync<OperationCanceledException>(() => service.PublishAsync(id, target, context, cancel.Token));
                Assert.AreEqual(markerAlreadyVisible, File.Exists(Path.Combine(remote, "complete.v1.json")));
            }
            using var retry = Open();
            var restarted = new FolderTransferService(jobs);
            Assert.AreEqual(id, restarted.Pending().Single().Id);
            await restarted.PublishAsync(id, target, retry, default);
            var offer = (await FolderTransferService.ListAsync(retry, default)).Single();
            var final = Path.Combine(root, "received");
            using var stop = new CancellationTokenSource();
            retry.TargetGuard = () =>
            {
                if (Directory.EnumerateDirectories(root, ".folderrewind-receive-*").Any(p => File.Exists(Path.Combine(p, "test.txt"))))
                    stop.Cancel();
            };
            await Assert.ThrowsAsync<OperationCanceledException>(() => restarted.ReceiveAsync(retry, offer, final, stop.Token));
            Assert.IsFalse(Directory.Exists(final));
            retry.TargetGuard = null;
            await new FolderTransferService(jobs).ReceiveAsync(retry, offer, final, default);
            Assert.AreEqual("confirmed content", await File.ReadAllTextAsync(Path.Combine(final, "test.txt")));
            var next = (await restarted.PrepareAsync(source, target, default)).Send;
            await restarted.PublishAsync(next.Id, target, retry, default);
            var otherOffer = (await FolderTransferService.ListAsync(retry, default)).Single(item => item.Manifest.TransferId == next.Id);
            var racingDestination = Path.Combine(root, "race");
            using var peer = Open();
            var races = new[] { restarted.ReceiveAsync(retry, offer, racingDestination, default),
                restarted.ReceiveAsync(peer, otherOffer, racingDestination, default) };
            await Assert.ThrowsAsync<IOException>(() => Task.WhenAll(races));
            Assert.AreEqual(1, races.Count(t => t.IsCompletedSuccessfully));
            Assert.AreEqual("confirmed content", await File.ReadAllTextAsync(Path.Combine(racingDestination, "test.txt")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod, TestCategory("ExternalTool")]
    public async Task OrdinaryFolderOverwritesSameNamesKeepsExtrasAndChecksReviewedDownload()
    {
        var exe = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Directory.CreateTempSubdirectory("FR-ordinary-").FullName;
        try
        {
            var conf = Path.Combine(root, "rclone.conf");
            File.WriteAllText(conf, "[testremote]\ntype = local\n");
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            Directory.CreateDirectory(Path.Combine(source, "empty"));
            var remote = Directory.CreateDirectory(Path.Combine(root, "cloud", "copies", "source")).FullName;
            File.WriteAllText(Path.Combine(source, "A"), "new");
            File.WriteAllText(Path.Combine(source, "B"), "B");
            File.WriteAllText(Path.Combine(remote, "A"), "old");
            File.SetLastWriteTimeUtc(Path.Combine(remote, "A"), File.GetLastWriteTimeUtc(Path.Combine(source, "A")));
            File.WriteAllText(Path.Combine(remote, "C"), "C");
            using var context = new RcloneExecutionContext(exe, conf, root, "testremote:cloud", Path.Combine(root, "tasks"));
            const string relative = "copies/source";
            await FolderTransferService.UploadOrdinaryAsync(context, source, relative, default);
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(remote, "A")));
            Assert.AreEqual("B", File.ReadAllText(Path.Combine(remote, "B")));
            Assert.AreEqual("C", File.ReadAllText(Path.Combine(remote, "C")));
            Assert.IsTrue(Directory.Exists(Path.Combine(remote, "empty")));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "cloud", "_folderrewind")));

            var service = new FolderTransferService(Path.Combine(root, "jobs"));
            var sourceId = new FolderRewind.History.Domain.SourceId(Guid.NewGuid());
            File.WriteAllText(Path.Combine(source, "local-only"), "keep");
            File.WriteAllText(Path.Combine(remote, "A"), "edited in cloud");
            var reviewed = await FolderTransferService.PreviewIntoSourceAsync(context, relative, source, default);
            Assert.AreEqual(1, reviewed.Added);
            Assert.AreEqual(1, reviewed.Replaced);
            Assert.AreEqual(1, reviewed.Retained);
            File.WriteAllText(Path.Combine(source, "A"), "edited after preview");
            try
            {
                await service.InstallIntoSourceAsync(context, reviewed, Guid.NewGuid(), sourceId, _ => Task.CompletedTask, default);
                Assert.Fail("Concurrent source change must require a fresh review.");
            }
            catch (IOException) { }
            Assert.AreEqual("edited after preview", File.ReadAllText(Path.Combine(source, "A")));
            reviewed = await FolderTransferService.PreviewIntoSourceAsync(context, relative, source, default);
            var job = Guid.NewGuid();
            await service.InstallIntoSourceAsync(context, reviewed, job, sourceId, _ => Task.CompletedTask, default);
            await service.InstallIntoSourceAsync(context, reviewed, job, sourceId, _ => Task.CompletedTask, default);
            Assert.AreEqual("edited in cloud", File.ReadAllText(Path.Combine(source, "A")));
            Assert.AreEqual("C", File.ReadAllText(Path.Combine(source, "C")));
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(source, "local-only")));
            Assert.IsEmpty(Directory.GetDirectories(root, ".folderrewind-transfer-*"));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod, TestCategory("ExternalTool")]
    public async Task RestartAfterFileReplacementPreservesPostInterruptionEditsAndCanUndoProvenMoves()
    {
        var exe = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Directory.CreateTempSubdirectory("FR-overlay-restart-").FullName;
        try
        {
            var config = Path.Combine(root, "rclone.conf");
            File.WriteAllText(config, "[store]\ntype = local\n");
            using var connection = new RcloneExecutionContext(exe, config, root, "store:cloud", Path.Combine(root, "tasks"));
            var target = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var remote = Directory.CreateDirectory(Path.Combine(root, "cloud", "copy")).FullName;
            var dest = Path.Combine(target, "save.txt");
            File.WriteAllText(dest, "original");
            File.WriteAllText(Path.Combine(remote, "save.txt"), "received");
            var reviewed = await FolderTransferService.PreviewIntoSourceAsync(connection, "copy", target, default);

            target = reviewed.Target;
            dest = Path.Combine(target, "save.txt");
            var parent = Path.GetDirectoryName(target)!;
            // Recreate the on-disk boundary after both renames but before the commit receipt is flushed.
            var id = Guid.NewGuid();
            var sourceId = new SourceId(Guid.NewGuid());
            var stage = Directory.CreateDirectory(Path.Combine(parent, ".folderrewind-transfer-" + id.ToString("N"))).FullName;
            var incoming = Path.Combine(stage, "incoming");
            var old = Path.Combine(stage, "original");
            File.WriteAllText(incoming, "received");
            RestorePlanObject ObjectAt(string path) => new(path, WindowsRestoreFileSystem.Identity(path), File.GetAttributes(path));
            var owner = ObjectAt(stage); var local = ObjectAt(dest); var fresh = ObjectAt(incoming); var folder = ObjectAt(target);
            var plan = new HistoryRestoreFileSystemPlan(new(id), [stage], [ObjectAt(parent), owner, local, fresh, folder],
                [new(0, sourceId, dest, old, local.Identity, folder.Identity, owner.Identity),
                 new(1, sourceId, incoming, dest, fresh.Identity, owner.Identity, folder.Identity)]);
            var jobs = Path.Combine(root, "jobs");
            HostArtifactWorkspace.CreatePrivateDirectory(jobs);
            var record = Path.Combine(jobs, id.ToString("N") + ".install.json");
            var proof = HistoryRestoreFileSystemPlanStore.Save(record + ".plan", plan);
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(incoming)));
            var receipt = new FolderInstallReceipt(target, folder.Identity, proof, false) { Files = [new("save.txt", fresh.Identity, hash)] };
            File.WriteAllBytes(record, JsonSerializer.SerializeToUtf8Bytes(receipt, FolderTransferManifest.Json));
            File.Move(dest, old); File.Move(incoming, dest);

            var service = new FolderTransferService(jobs);
            Task Retry() => service.InstallIntoSourceAsync(connection, reviewed, id, sourceId, _ => Task.CompletedTask, default);
            File.WriteAllText(dest, "edited by user");
            await Assert.ThrowsExactlyAsync<IOException>(Retry);
            Assert.AreEqual("edited by user", File.ReadAllText(dest));
            Assert.AreEqual("original", File.ReadAllText(old));

            File.WriteAllText(dest, "received");
            File.WriteAllText(Path.Combine(remote, "save.txt"), "different remote version");
            var stale = await Assert.ThrowsExactlyAsync<IOException>(Retry);
            Assert.AreEqual("original", File.ReadAllText(dest), stale.ToString());
            Assert.IsFalse(Directory.Exists(stage));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod, TestCategory("ExternalTool")]
    public async Task VerifiedDeliveryResumesAtSameTargetAndCopiesIntoANewDirectory()
    {
        var exe = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Directory.CreateTempSubdirectory("FR-transfer-").FullName;
        try
        {
            var conf = Path.Combine(root, "rclone.conf");
            File.WriteAllText(conf, "[testremote]\ntype = local\n");
            using var context = new RcloneExecutionContext(exe, conf, root, "testremote:delivery", Path.Combine(root, "rclone-tasks"));
            var service = new FolderTransferService(Path.Combine(root, "jobs"));
            var target = new FolderTransferTarget("test-profile", "v1", context.RemoteRoot, context.RevisionEvidence);
            var source = Path.Combine(root, "世界");
            Directory.CreateDirectory(Path.Combine(source, "空目录"));
            await File.WriteAllTextAsync(Path.Combine(source, "内容.txt"), "测试交付");
            await File.WriteAllBytesAsync(Path.Combine(source, "zero"), []);
            var (send, manifest) = await service.PrepareAsync(source, target, default);
            var remote = Path.Combine(root, "delivery", "_folderrewind", "transfers", "v1", send.Id.ToString("N"));
            Assert.IsFalse(Directory.Exists(remote));
            Assert.HasCount(3, manifest.Entries);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.PublishAsync(send.Id, target with { ProfileRevision = "changed" }, context, default));
            Directory.CreateDirectory(Path.Combine(remote, "files"));
            await File.WriteAllTextAsync(Path.Combine(remote, "files", "内容.txt"), "different");
            await Assert.ThrowsAsync<Exception>(() => service.PublishAsync(send.Id, target, context, default));
            Assert.AreEqual("different", await File.ReadAllTextAsync(Path.Combine(remote, "files", "内容.txt")));
            Assert.IsEmpty(await FolderTransferService.ListAsync(context, default));
            File.Delete(Path.Combine(remote, "files", "内容.txt"));
            await File.WriteAllTextAsync(Path.Combine(source, "内容.txt"), "编辑后的源目录");
            service = new(Path.Combine(root, "jobs"));
            Assert.AreEqual(send.Id, service.Pending().Single().Id);
            await service.PublishAsync(send.Id, target, context, default);
            Assert.IsEmpty(service.Pending());
            var offer = (await FolderTransferService.ListAsync(context, default)).Single();
            var destination = Path.Combine(root, "收到");
            var occupied = Path.Combine(root, "occupied");
            Directory.CreateDirectory(occupied);
            await Assert.ThrowsExactlyAsync<IOException>(() => service.ReceiveAsync(context, offer, occupied, default));
            Assert.IsEmpty(Directory.GetFileSystemEntries(occupied));
            await service.ReceiveAsync(context, offer, destination, default);
            Assert.AreEqual("测试交付", await File.ReadAllTextAsync(Path.Combine(destination, "内容.txt")));
            Assert.IsTrue(Directory.Exists(Path.Combine(destination, "空目录")));
            Assert.AreEqual(0L, new FileInfo(Path.Combine(destination, "zero")).Length);
            await service.ReceiveAsync(context, offer, destination, default);
            var ordinary = await FolderTransferService.PreviewOrdinaryAsync(context, "_folderrewind/transfers/v1/" + send.Id.ToString("N") + "/files", default);
            Assert.AreEqual(manifest.Entries.Single(e => e.Path == "内容.txt").Sha256!.ToLowerInvariant(),
                ordinary.Manifest.Entries.Single(e => e.Path == "内容.txt").Sha256);
            var other = Path.Combine(root, "普通副本");
            await service.ReceiveAsync(context, ordinary, other, default);
            Assert.AreEqual("测试交付", await File.ReadAllTextAsync(Path.Combine(other, "内容.txt")));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "delivery", "_folderrewind", "history")));
        }
        finally { Directory.Delete(root, true); }
    }
}
