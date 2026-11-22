using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Services;
using System.Collections.Concurrent;
using static FolderRewind.Tests.CloudRepositoryDiscoveryWebDavTests;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class HistoryOfflineCopyTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SourcePolicyProtectsFutureVersionsWhileExplicitPinsSurvivePolicyRemoval()
    {
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var first = await f.AddAsync(null, path => File.WriteAllText(Path.Combine(path, "file"), "first"));
        var other = await f.AddAsync(null, path => File.WriteAllText(Path.Combine(path, "file"), "other source"), source: SourceId.New());
        await f.History.Offline.SetSourceAsync(f.Source, true, default);
        var later = await f.AddAsync(first, path => File.WriteAllText(Path.Combine(path, "file"), "later"));
        var graph = await f.History.Query.GetAllRepresentationsAsync();
        var protection = await f.History.Offline.ProtectedAsync(graph, default);
        CollectionAssert.AreEquivalent(new[] { first.Representation.RepresentationId, later.Representation.RepresentationId }, protection.ToArray());
        Assert.DoesNotContain(other.Representation.RepresentationId, protection);
        using (await f.History.Offline.BeginPreparationAsync(f.Source, first.Version.VersionId, first.Representation.RepresentationId,
            [first.Representation.RepresentationId], true, default)) { }
        using (await f.History.Offline.BeginPreparationAsync(f.Source, later.Version.VersionId, later.Representation.RepresentationId,
            [first.Representation.RepresentationId, later.Representation.RepresentationId], false, default)) { }
        await f.History.Offline.UnpinAsync(first.Version.VersionId, default);
        Assert.HasCount(2, f.History.Offline.Read().Pins);
        Assert.IsTrue(f.History.Offline.Read().Pins.All(pin => !pin.Explicit));
        using (await f.History.Offline.BeginPreparationAsync(f.Source, first.Version.VersionId, first.Representation.RepresentationId,
            [first.Representation.RepresentationId], true, default)) { }
        await f.History.Offline.SetSourceAsync(f.Source, false, default);
        Assert.AreEqual(first.Version.VersionId, f.History.Offline.Read().Pins.Single().VersionId);
        Assert.IsTrue(File.Exists(later.Entry.Locator.AbsolutePath));
        File.Move(f.History.Offline.PathName, f.History.Offline.PathName + ".saved");
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => f.History.Offline.ProtectedAsync(graph, default));
    }

    [TestMethod]
    public async Task ReadOnlyDownloadsSurviveRestartAndSharedBaselineSurvivesConcurrentEviction()
    {
        var rclone = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(rclone) || !File.Exists(rclone)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var full = await f.AddAsync(null, path => File.WriteAllText(Path.Combine(path, "base.txt"), "baseline"));
        var left = await f.AddAsync(full, path => File.WriteAllText(Path.Combine(path, "left.txt"), "left fork"));
        var right = await f.AddAsync(full, path => File.WriteAllText(Path.Combine(path, "right.txt"), "right fork"));
        var conf = Path.Combine(f.Root, "writer.conf");
        await File.WriteAllTextAsync(conf, "[publisher]\ntype = local\n");
        var cloud = Path.Combine(f.Root, "cloud");
        using (var context = new RcloneExecutionContext(rclone!, conf, f.Root, "publisher:cloud", Path.Combine(f.Root, "writer-tasks")))
        {
            var writer = new RcloneNativeHistoryTransport(context);
            await writer.CreateDescriptorOnceAsync(f.Config, HistoryRepositoryDescriptor.Create(f.Config).ToCanonicalBytes(), default);
            var metadata = new HistoryMetadataSyncService(f.History, writer);
            var published = await new HistoryCloudBackupService(f.History, writer, metadata.SyncExistingAsync)
                .UploadClosureAsync([left.Representation.RepresentationId, right.Representation.RepresentationId],
                    (id, _) => Task.FromResult<string?>(f.Nodes.Single(node => node.Representation.RepresentationId == id).Entry.Locator.AbsolutePath));
            Assert.IsTrue(published.Complete, string.Join('\n', published.Items.Select(item => item.Diagnostic)));
            Assert.HasCount(3, published.Items);
        }

        var remoteFiles = new ConcurrentDictionary<string, byte[]>(Directory.EnumerateFiles(cloud, "*", SearchOption.AllDirectories)
            .Select(path => KeyValuePair.Create("/dav/" + Path.GetRelativePath(cloud, path).Replace('\\', '/'), File.ReadAllBytes(path))));
        var paths = new HistoryRepositoryPaths(Path.Combine(f.Root, "receiver"));
        var receiver = new HistoryRuntime(new FileHistoryRepository(f.Config, paths));
        var before = remoteFiles.ToDictionary(pair => pair.Key, pair => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pair.Value)));
        int requests;
        await using (var dav = new ReadOnlyWebDav(remoteFiles))
        {
            using var credentials = await RcloneConnectionService.CreateWebDavAsync(rclone!, Path.Combine(f.Root, "reader-credentials"),
                dav.Root + "dav/", ReadOnlyWebDav.User, ReadOnlyWebDav.Pass);
            using var connection = new RcloneExecutionContext(rclone!, credentials.ConfigPath, f.Root, credentials.RemoteRoot, Path.Combine(f.Root, "reader-tasks"));
            var reader = new RcloneNativeHistoryTransport(connection);
            await using (receiver)
            {
                await receiver.InitializeAsync();
                await receiver.WorkspaceStore.SaveAsync(new(f.Config, 0, []), -1);
                await receiver.LocalReplicaCatalogStore.SaveAsync(new(f.Config, 0, []), -1);
                Assert.IsTrue((await new HistoryMetadataSyncService(receiver, reader).PullAsync()).Succeeded);
                var copy = new HistoryOfflineCopyService(receiver, f.Engine, token => OfflineEnvironmentAsync(receiver, token));
                var plan = await copy.PreviewAsync(left.Version.VersionId, default);
                Assert.IsNotNull(plan);
                CollectionAssert.AreEqual(new[] { full.Representation.RepresentationId, left.Representation.RepresentationId },
                    plan.Closure.Select(item => item.RepresentationId).ToArray());
                Assert.HasCount(2, plan.Missing);
                Assert.IsGreaterThan(0, plan.EstimatedBytes!.Value);
                using var canceled = new CancellationTokenSource();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => copy.PrepareAsync(plan, true, (_, _, token) =>
                {
                    var pending = receiver.Offline.Read().Pins.Single();
                    Assert.AreEqual(HistoryOfflineStatus.Pending, pending.Status);
                    Assert.IsTrue(File.Exists(receiver.Offline.PathName + ".required"));
                    CollectionAssert.AreEqual(plan.Closure.Select(item => item.RepresentationId).ToArray(), pending.Closure.ToArray());
                    canceled.Cancel(); token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }, canceled.Token));
            }

            await using var reopened = new HistoryRuntime(new FileHistoryRepository(f.Config, paths));
            await reopened.InitializeAsync();
            Assert.AreEqual(HistoryOfflineStatus.Pending, reopened.Offline.Read().Pins.Single().Status);
            var service = new HistoryOfflineCopyService(reopened, f.Engine, token => OfflineEnvironmentAsync(reopened, token));
            var cache = new HistoryManagedOfflineCache(reopened, reader, () => throw new AssertFailedException("Archive-only fixture."));
            var replica = (await reopened.Query.GetStorageReplicasAsync(left.Representation.RepresentationId)).Single();
            var baseReplica = (await reopened.Query.GetStorageReplicasAsync(full.Representation.RepresentationId)).Single();
            var baseManifest = remoteFiles.Keys.Single(path => path.EndsWith("/" + baseReplica.ReplicaId + "/manifest.json", StringComparison.Ordinal));
            Assert.IsTrue(remoteFiles.TryRemove(baseManifest, out var manifestBytes));
            var leftPlan = (await service.PreviewAsync(left.Version.VersionId, default))!;
            await Assert.ThrowsExactlyAsync<IOException>(() => service.PrepareAsync(leftPlan, true, cache.DownloadAsync, default));
            Assert.IsEmpty((await reopened.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries);
            Assert.AreEqual(HistoryOfflineStatus.Pending, reopened.Offline.Read().Pins.Single().Status);
            Assert.IsTrue(remoteFiles.TryAdd(baseManifest, manifestBytes!));

            Assert.AreEqual(HistoryOfflineStatus.Ready, await service.PrepareAsync(leftPlan, true, cache.DownloadAsync, default));
            var rightPlan = (await service.PreviewAsync(right.Version.VersionId, default))!;
            Assert.HasCount(1, rightPlan.Missing);
            Assert.AreEqual(HistoryOfflineStatus.Ready, await service.PrepareAsync(rightPlan, true, cache.DownloadAsync, default));
            var tags = (await reopened.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries;
            Assert.HasCount(3, tags);
            Assert.IsTrue(tags.All(entry => entry.OfflineCache is { ArchiveId: not null }));
            Assert.IsEmpty((await reopened.Query.GetAllAnnotationUpdatesAsync()).Where(item => item.AnnotationKind == HistoryAnnotationKind.Pin));
            await reopened.Offline.UnpinAsync(left.Version.VersionId, default);
            Assert.IsTrue(File.Exists(tags.Single(item => item.RepresentationId == left.Representation.RepresentationId).Locator.AbsolutePath));
            var planner = new HistoryRetentionPlanner(reopened, f.Engine, token => OfflineEnvironmentAsync(reopened, token), new FileSystemHistoryLocalPayloadStore());
            Task<HistoryRetentionPlan> Plan(CancellationToken token) => planner.PlanAsync(new(0, HistoryRetentionOperationRoots.Empty), token);
            var protection = await Plan(default);
            Assert.Contains(full.Representation.RepresentationId, protection.ProtectedOperationRepresentations);
            Assert.Contains(right.Representation.RepresentationId, protection.ProtectedOperationRepresentations);

            var factsPack = (await reopened.Repository.ReadAllPacksAsync()).Single(pack => pack.Pack.Objects.Any(item =>
                item.Kind == HistoryObjectKinds.StorageReplica && item.Id == replica.ReplicaId.ToString()));
            var packPath = remoteFiles.Keys.Single(path => path.EndsWith("/" + factsPack.Pack.PackId + ".frpack", StringComparison.Ordinal));
            var packBytes = remoteFiles[packPath];
            Task<HistoryOfflineCacheRelease> pendingRelease;
            await using (await NativeHistoryConfigurationOperationGate.EnterHistoryAsync(f.Config))
            {
                pendingRelease = cache.ReleaseUnprotectedAsync(Plan, reader.VerifyReplicaContentAsync, reader.VerifyObjectContentAsync, () => { }, default);
                Assert.IsFalse(pendingRelease.IsCompleted);
                Assert.IsTrue(remoteFiles.TryRemove(packPath, out _));
            }
            var noPack = await pendingRelease;
            Assert.AreEqual(0, noPack.Removed);
            Assert.IsTrue(remoteFiles.TryAdd(packPath, packBytes!));

            IDisposable active;
            await using (await NativeHistoryConfigurationOperationGate.EnterHistoryAsync(f.Config))
            {
                pendingRelease = cache.ReleaseUnprotectedAsync(Plan, reader.VerifyReplicaContentAsync, reader.VerifyObjectContentAsync, () => { }, default);
                active = await reopened.Offline.HoldAsync(left.Representation.RepresentationId);
            }
            using (active) Assert.AreEqual(0, (await pendingRelease).Removed);

            var cachedLeft = tags.Single(item => item.RepresentationId == left.Representation.RepresentationId);
            Assert.IsNotNull(cachedLeft.OfflineCache!.ArchiveFileIdentity);
            var originalPath = cachedLeft.Locator.AbsolutePath + ".original";
            File.Move(cachedLeft.Locator.AbsolutePath, originalPath);
            File.Copy(originalPath, cachedLeft.Locator.AbsolutePath);
            Assert.AreEqual(0, (await cache.ReleaseUnprotectedAsync(Plan, reader.VerifyReplicaContentAsync, reader.VerifyObjectContentAsync, () => { }, default)).Removed);
            Assert.IsTrue(File.Exists(cachedLeft.Locator.AbsolutePath), "The byte-identical replacement belongs to a different file identity.");
            File.Delete(cachedLeft.Locator.AbsolutePath);
            File.Move(originalPath, cachedLeft.Locator.AbsolutePath);

            var released = await cache.ReleaseUnprotectedAsync(Plan, reader.VerifyReplicaContentAsync, reader.VerifyObjectContentAsync, () => { }, default);
            Assert.AreEqual(1, released.Removed);
            Assert.IsGreaterThan(0, released.Bytes);
            Assert.AreEqual(2, released.Retained);
            Assert.IsFalse(File.Exists(cachedLeft.Locator.AbsolutePath));
            File.Copy(left.Entry.Locator.AbsolutePath, cachedLeft.Locator.AbsolutePath);
            Assert.AreEqual(HistoryOfflineStatus.Ready, await service.PrepareAsync(leftPlan, null, cache.DownloadAsync, default));
            var preexisting = (await reopened.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries.Single(item => item.RepresentationId == cachedLeft.RepresentationId);
            Assert.IsNull(preexisting.OfflineCache!.ArchiveFileIdentity);
            Assert.AreEqual(0, (await cache.ReleaseUnprotectedAsync(Plan, reader.VerifyReplicaContentAsync, reader.VerifyObjectContentAsync, () => { }, default)).Removed);
            Assert.IsTrue(File.Exists(cachedLeft.Locator.AbsolutePath));
            Assert.IsTrue(File.Exists(full.Entry.Locator.AbsolutePath), "The original archive belongs to the publisher.");
            Assert.IsTrue(dav.Requests.All(request => request.Authorized && ReadOnlyWebDav.IsRead(request.Method)));
            Assert.IsTrue(dav.Requests.Any(request => request.Method == "GET" && request.Path.EndsWith("/payload", StringComparison.Ordinal)));
            requests = dav.Requests.Count;

        }

        await using var offline = new HistoryRuntime(new FileHistoryRepository(f.Config, paths));
        await offline.InitializeAsync();
        var destination = Path.Combine(f.Root, "restored-with-webdav-stopped");
        await f.Engine.MaterializeAsync(right.Representation.RepresentationId, await offline.Query.GetAllRepresentationsAsync(),
            await OfflineEnvironmentAsync(offline, default, cloud: false), MaterializationFidelity.Exact, destination);
        Assert.IsTrue(right.Tree.EquivalentTo(await HistoryRewriteTree.ReadAsync(destination)));
        Assert.HasCount(1, offline.Offline.Read().Pins);
        Assert.IsTrue(before.All(pair => remoteFiles.TryGetValue(pair.Key, out var bytes)
            && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) == pair.Value));
        TestContext.WriteLine($"authorized WebDAV reads={requests} writes=0, retained=2, released=1, restart and offline tree verified");
    }

    private static async Task<IRepresentationEnvironment> OfflineEnvironmentAsync(HistoryRuntime history, CancellationToken token, bool cloud = true)
    {
        var catalog = (await history.LocalReplicaCatalogStore.LoadAsync(token)).Value!;
        if (!cloud) return new RepresentationEnvironment(catalog.Entries, [], []);
        var replicas = new List<StorageReplica>();
        var active = new List<ReplicaId>();
        foreach (var representation in await history.Query.GetAllRepresentationsAsync(token))
            foreach (var replica in await history.Query.GetStorageReplicasAsync(representation.RepresentationId, token))
            {
                replicas.Add(replica);
                if (HistoryCloudReplicaValidity.IsActive(await history.Query.GetReplicaLifecycleUpdatesAsync(replica.ReplicaId, token)))
                    active.Add(replica.ReplicaId);
            }
        return new RepresentationEnvironment(catalog.Entries, replicas, active);
    }
}
