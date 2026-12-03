using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;
using System.Collections.Immutable;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryHandoffSendTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("ExternalTool")]
    public async Task OutboxProtectsPreparedSelectionAcrossRestartAndReleasesOnlyAfterVerifiedReceipt()
    {
        await using var fixture = new HistoryChainRewriteFixture();
        await fixture.InitializeAsync();
        var root = await fixture.AddAsync(null, path => File.WriteAllText(Path.Combine(path, "world"), "base"));
        var selected = await fixture.AddAsync(root, path => File.WriteAllText(Path.Combine(path, "world"), "selected"));
        var history = fixture.History;
        var branch = BranchId.New();
        var update = BranchUpdateId.New();
        var checkpoint = CheckpointId.New();
        var now = DateTimeOffset.UtcNow;
        var durablePack = new HistoryCommitPack(PackId.New(), HistoryTransactionId.New(), now,
            [new HistoryPackCodec().CreateObject(new BranchUpdate(update, branch, [], "Main", checkpoint, false,
                now, BranchUpdateReason.Created, fixture.Source))]);
        var intent = Intent(fixture.Config, fixture.Source, root.Representation.RepresentationId, branch);
        var selection = new HistoryHandoffSendSelection(durablePack.PackId, durablePack.TransactionId, branch, update, checkpoint,
            selected.Version.VersionId, selected.Representation.RepresentationId, [root.Representation.RepresentationId, selected.Representation.RepresentationId], EmptyObservations());
        await using (var gate = await history.MutationGate.EnterAsync())
        {
            history.HandoffSends.Begin(intent);
            CollectionAssert.AreEqual(new[] { root.Representation.RepresentationId }, history.CloudJobs.ProtectedRoots().ToArray());
            history.HandoffSends.PrepareSelection(intent.ReceiptId, selection, alreadyCommitted: false);
        }
        // Restart before the prepared selection has been published locally. Its roots still cannot be reclaimed.
        await using var resumed = new HistoryRuntime(new FileHistoryRepository(fixture.Config, history.Repository.Paths));
        await resumed.InitializeAsync();
        var evidence = resumed.HandoffSends.Require(intent.ReceiptId);
        Assert.AreEqual(HistoryHandoffSendPhase.LocalCommitPrepared, evidence.Phase);
        Assert.AreEqual(durablePack.PackId, evidence.Selection!.PackId);
        CollectionAssert.AreEquivalent(selection.Closure.ToArray(), resumed.CloudJobs.ProtectedRoots().ToArray());
        var receipt = new HistoryHandoffReceipt(1, intent.ReceiptId, fixture.Config, fixture.Source, branch, update, checkpoint,
            selection.VersionId, selection.RepresentationId, intent.DeviceId, "Device A", now, EmptyObservations());
        var bytes = HistoryHandoffReceiptCodec.Encode(receipt);
        await using (var gate = await resumed.MutationGate.EnterAsync())
        {
            resumed.HandoffSends.ConfirmLocalCommit(intent.ReceiptId);
            var job = resumed.CloudJobs.RegisterHandoff(durablePack, intent.Target, selection.RepresentationId, intent.ReceiptId);
            var replica = ReplicaId.New();
            resumed.CloudJobs.Update(job with
            {
                Phase = CloudJobPhase.Succeeded,
                UploadIntents = [new(selection.RepresentationId, replica, null)]
            });
            Assert.AreEqual(job.JobId, intent.ReceiptId.ToString("N"));
            Assert.AreEqual(replica, resumed.CloudJobs.RegisterHandoff(durablePack, intent.Target, selection.RepresentationId, intent.ReceiptId).UploadIntents.Single().ReplicaId);
            resumed.HandoffSends.PrepareReceipt(intent.ReceiptId, bytes);
            resumed.HandoffSends.ResolveReceipt(intent.ReceiptId, HistoryHandoffReceiptDecision.Missing);
            resumed.HandoffSends.ResolveReceipt(intent.ReceiptId, HistoryHandoffReceiptDecision.Conflict);
            Assert.AreEqual(HistoryHandoffSendPhase.Conflict, resumed.HandoffSends.Require(intent.ReceiptId).Phase);
            CollectionAssert.AreEqual(bytes, resumed.HandoffSends.Require(intent.ReceiptId).ReceiptBytes!);
            CollectionAssert.AreEquivalent(selection.Closure.ToArray(), resumed.CloudJobs.ProtectedRoots().ToArray());
            resumed.HandoffSends.ResolveReceipt(intent.ReceiptId, HistoryHandoffReceiptDecision.Published);
            resumed.CloudJobs.Update(resumed.CloudJobs.Read().Jobs.Single() with { Protection = CloudProtectionDisposition.Released });
            Assert.IsEmpty(resumed.CloudJobs.ProtectedRoots());
        }
    }

    [TestMethod]
    public async Task FinalClosureFailureDoesNotAttemptReceiptWrite()
    {
        var sequence = new List<string>();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => HistoryHandoffReceiptDelivery.PublishAsync([1], _ =>
        {
            sequence.Add("read"); return Task.FromResult<byte[]?>(null);
        }, _ => { sequence.Add("verify"); throw new InvalidDataException("Last Pack or Native dependency missing."); },
            (_, _) => { sequence.Add("write"); return Task.CompletedTask; }, default));
        CollectionAssert.AreEqual(new[] { "read", "verify" }, sequence);
    }

    [TestMethod]
    public async Task MissingWriteIsRetryableAndCancellationAfterWriteStillReconciles()
    {
        byte[] canonical = [1, 2, 3];
        byte[]? remote = null;
        var writes = 0;
        var missing = await HistoryHandoffReceiptDelivery.PublishAsync(canonical, _ => Task.FromResult(remote),
            _ => Task.CompletedTask, (_, _) => { writes++; throw new IOException("Dropped before receipt upload."); }, default);
        Assert.AreEqual(HistoryHandoffReceiptDecision.Missing, missing);
        using var stop = new CancellationTokenSource();
        var published = await HistoryHandoffReceiptDelivery.PublishAsync(canonical, ct =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(remote);
        }, _ => Task.CompletedTask, (bytes, ct) =>
        {
            writes++;
            remote = bytes.ToArray();
            stop.Cancel(); ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, stop.Token);
        Assert.AreEqual(HistoryHandoffReceiptDecision.Published, published);
        Assert.AreEqual(2, writes);
        CollectionAssert.AreEqual(canonical, remote);
    }

    [TestMethod]
    [TestCategory("ExternalTool")]
    public async Task RealRcloneReceiptIsLastCreateOnceAndSameKeyConflictDoesNotReplaceIt()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var selected = await f.AddAsync(null, path => File.WriteAllText(Path.Combine(path, "world"), "verified"));
        var conf = Path.Combine(f.Root, "rclone.conf");
        File.WriteAllText(conf, "[device]\ntype = local\n");
        using var context = new RcloneExecutionContext(executable!, conf, f.Root, "device:remote", Path.Combine(f.Root, "tasks"));
        var transport = new RcloneNativeHistoryTransport(context);
        var receipt = new HistoryHandoffReceipt(1, Guid.NewGuid(), f.Config, f.Source, BranchId.New(), BranchUpdateId.New(),
            CheckpointId.New(), selected.Version.VersionId, selected.Representation.RepresentationId, Guid.NewGuid(), "A", DateTimeOffset.UtcNow, EmptyObservations());
        var key = Path.Combine(f.Root, "remote", HistoryHandoffReceiptCodec.Key(receipt));
        var canonical = HistoryHandoffReceiptCodec.Encode(receipt);
        var metadata = new HistoryMetadataSyncService(f.History, transport);
        await transport.CreateDescriptorOnceAsync(f.Config, HistoryRepositoryDescriptor.Create(f.Config).ToCanonicalBytes(), default);
        var uploaded = await new HistoryCloudBackupService(f.History, transport, metadata.SyncExistingAsync)
            .UploadClosureAsync([selected.Representation.RepresentationId], (_, _) => Task.FromResult<string?>(selected.Entry.Locator.AbsolutePath));
        Assert.IsTrue(uploaded.Complete);
        Assert.IsFalse(File.Exists(key));
        var graph = (await f.History.Query.GetAllRepresentationsAsync()).ToDictionary(item => item.RepresentationId);
        var cache = new HistoryManagedOfflineCache(f.History, transport, () => throw new AssertFailedException("Archive-only fixture."));
        var writes = 0;
        var result = await HistoryHandoffReceiptDelivery.PublishAsync(canonical, ct => transport.ReadHandoffReceiptAsync(receipt, ct),
            async ct => Assert.IsTrue(await cache.CanRetrieveClosureAsync(selected.Representation, graph, uploaded.Items.Single().ReplicaId,
                transport.VerifyReplicaContentAsync, transport.VerifyObjectContentAsync, ct)), async (bytes, ct) =>
            {
                writes++;
                await transport.WriteHandoffReceiptOnceAsync(receipt, bytes, ct);
                throw new IOException("Lost receipt acknowledgement after the process wrote it.");
            }, default);
        Assert.AreEqual(HistoryHandoffReceiptDecision.Published, result);
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(canonical, await File.ReadAllBytesAsync(key));
        var same = await HistoryHandoffReceiptDelivery.PublishAsync(canonical, ct => transport.ReadHandoffReceiptAsync(receipt, ct), UnexpectedVerify, UnexpectedWrite, default);
        var different = await HistoryHandoffReceiptDelivery.PublishAsync(HistoryHandoffReceiptCodec.Encode(receipt with { DeviceAlias = "Other" }),
            ct => transport.ReadHandoffReceiptAsync(receipt, ct), UnexpectedVerify, UnexpectedWrite, default);
        Assert.AreEqual(HistoryHandoffReceiptDecision.Published, same);
        Assert.AreEqual(HistoryHandoffReceiptDecision.Conflict, different);
        CollectionAssert.AreEqual(canonical, await File.ReadAllBytesAsync(key));
        TestContext.WriteLine("real rclone local, receipt confirmed after discarded ack, same key reused, different bytes blocked, original receipt unchanged");

        static Task UnexpectedVerify(CancellationToken _) => throw new AssertFailedException("An existing receipt must be checked before repair.");
        static Task UnexpectedWrite(byte[] _, CancellationToken __) => throw new AssertFailedException("An existing receipt must remain unchanged.");
    }

    private static HistoryHandoffSendIntent Intent(HistoryConfigId config, SourceId source, RepresentationId startingRoot, BranchId branch)
        => new(Guid.NewGuid(), new(source, branch, null, null, 0, null, "config-signature", "boundary-fingerprint", new DirectoryObjectIdentity(1, 2, 3, true)),
            new("profile", "profile-revision", "binding-revision", "device:remote", config.Value), Guid.NewGuid(), "Device A", DateTimeOffset.UtcNow, [startingRoot]);

    private static ImmutableSortedDictionary<string, string> EmptyObservations() => ImmutableSortedDictionary<string, string>.Empty;
}
