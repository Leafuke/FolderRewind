using FolderRewind.Services;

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
