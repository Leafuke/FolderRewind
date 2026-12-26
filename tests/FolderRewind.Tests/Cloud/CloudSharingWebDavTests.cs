using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Services;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using static FolderRewind.Tests.CloudRepositoryDiscoveryWebDavTests;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class CloudSharingWebDavTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ReadOnlySharePreviewsWholeRootAndExportsSelectedVersionWithNoOverwrite()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        await using var f = new HistoryChainRewriteFixture();
        await f.InitializeAsync();
        var baseline = await f.AddAsync(null, path => File.WriteAllText(Path.Combine(path, "world.txt"), "original"));
        var version = await f.AddAsync(baseline, path => File.WriteAllText(Path.Combine(path, "world.txt"), "shared version"));
        var otherSource = await f.AddAsync(null, path => File.WriteAllText(Path.Combine(path, "private.txt"), "other source"), source: SourceId.New());
        var cloud = Path.Combine(f.Root, "cloud");
        var conf = Path.Combine(f.Root, "rclone.conf");
        await File.WriteAllTextAsync(conf, "[publish]\ntype = local\n");
        using (var writer = new RcloneExecutionContext(executable!, conf, f.Root, "publish:cloud", Path.Combine(f.Root, "publish-tasks")))
        {
            var transport = new RcloneNativeHistoryTransport(writer);
            await transport.CreateDescriptorOnceAsync(f.Config, HistoryRepositoryDescriptor.Create(f.Config).ToCanonicalBytes(), default);
            var metadata = new HistoryMetadataSyncService(f.History, transport);
            var result = await new HistoryCloudBackupService(f.History, transport, metadata.SyncExistingAsync)
                .UploadClosureAsync([version.Representation.RepresentationId], (id, _) =>
                    Task.FromResult<string?>(f.Nodes.Single(node => node.Representation.RepresentationId == id).Entry.Locator.AbsolutePath));
            Assert.IsTrue(result.Complete);
        }

        var files = new ConcurrentDictionary<string, byte[]>(Directory.EnumerateFiles(cloud, "*", SearchOption.AllDirectories)
            .Select(path => KeyValuePair.Create("/dav/" + Path.GetRelativePath(cloud, path).Replace('\\', '/'), File.ReadAllBytes(path))));
        var otherProject = new HistoryConfigId(Guid.NewGuid().ToString("N"));
        files["/dav/_folderrewind/history/" + HistoryRepositoryPaths.EncodeConfigPathSegment(otherProject) + "/repository.json"] =
            HistoryRepositoryDescriptor.Create(otherProject).ToCanonicalBytes();
        files["/dav/owner-notes.txt"] = [12];
        for (var index = 1; index <= 13; index++) files[$"/dav/same-root-{index:00}.txt"] = [(byte)index];
        files["/dav/_folderrewind/project-settings/v1/" + HistoryRepositoryPaths.EncodeConfigPathSegment(f.Config) + "/snapshot.json"] = "{}"u8.ToArray();
        var initialHashes = files.ToDictionary(item => item.Key, item => Convert.ToHexString(SHA256.HashData(item.Value)));
        var replica = (await f.History.Query.GetStorageReplicasAsync(version.Representation.RepresentationId)).Single();
        var payload = "/dav/_folderrewind/" + replica.ObjectKey;
        bool forbidRoot = false, forbidPayload = false;
        await using var dav = new ReadOnlyWebDav(files, (method, path) =>
            !(Volatile.Read(ref forbidRoot) && method == "PROPFIND" && path.TrimEnd('/') == "/dav")
            && !(Volatile.Read(ref forbidPayload) && method == "GET" && path == payload));
        using var credentials = await RcloneConnectionService.CreateWebDavAsync(executable!, Path.Combine(f.Root, "reader-config"),
            dav.Root + "dav/", ReadOnlyWebDav.User, ReadOnlyWebDav.Pass);
        using var connection = new RcloneExecutionContext(executable!, credentials.ConfigPath, f.Root, credentials.RemoteRoot, Path.Combine(f.Root, "reader-tasks"));
        var readerDirectory = Path.Combine(f.Root, "friend-local-state");
        var share = new CloudProjectShareService(readerDirectory);
        var scope = await share.PreviewAsync(connection, f.Config, 15, default);
        Assert.IsTrue(scope.ProjectFound);
        Assert.IsTrue(scope.CanProvideInstructions);
        Assert.AreEqual(CloudDiscoveryFailure.None, scope.Failure);
        Assert.AreEqual(otherProject, scope.OtherProjects.Single().ConfigId);
        Assert.HasCount(2, scope.Sources);
        Assert.Contains(otherSource.StateDirectory, scope.Sources.Single(source => source.Id == otherSource.Version.SourceId).PathHints);
        Assert.Contains("owner-notes.txt", scope.RootEntries);
        Assert.Contains("same-root-13.txt", scope.RootEntries);
        Assert.Contains("snapshot.json", scope.ProjectSettings);

        Volatile.Write(ref forbidRoot, true);
        var incomplete = await share.PreviewAsync(connection, f.Config, 15, default);
        Assert.AreEqual(CloudDiscoveryFailure.Permission, incomplete.Failure);
        Assert.IsTrue(incomplete.ProjectFound, "Having a valid project descriptor does not prove the full sharing scope.");
        Assert.IsFalse(incomplete.CanProvideInstructions);
        Volatile.Write(ref forbidRoot, false);
        var discovery = new CloudRepositoryDiscoveryService(readerDirectory);
        var target = CloudRepositoryDiscoveryTarget.FromConnection(connection);
        var reader = new RcloneCloudRepositoryDiscoveryReader(connection);
        var repositories = await discovery.RefreshAsync(target, reader, null, default);
        await using var opened = await discovery.OpenAsync(target, repositories.Repositories.Single(item => item.ConfigId == f.Config), reader, default);
        var friend = opened.Runtime;
        Assert.Contains(version.Version.VersionId, opened.Versions.Select(item => item.VersionId));
        Task<IRepresentationEnvironment> EnvironmentToRead(CancellationToken token) => HistoryOfflineCopyTests.OfflineEnvironmentAsync(friend, token);
        var transportReader = new RcloneNativeHistoryTransport(connection, 15);
        var exporter = new HistorySharedVersionExportService(friend, f.Engine, EnvironmentToRead,
            new(friend, f.Engine, EnvironmentToRead), new(friend, transportReader, () => throw new AssertFailedException("Archive only.")));
        var output = Path.Combine(f.Root, "friend-export");
        var roots = new[] { f.BackupRoot, cloud, readerDirectory, version.StateDirectory };

        Volatile.Write(ref forbidPayload, true);
        var denied = await Assert.ThrowsExactlyAsync<IOException>(() => exporter.ExportAsync(version.Version.VersionId,
            version.Representation.RepresentationId, output, roots, default));
        Assert.AreEqual("Permission", CloudFailurePresentation.Kind(denied), denied.Message);
        Assert.IsFalse(Directory.Exists(output));
        Volatile.Write(ref forbidPayload, false);
        Assert.IsTrue(files.TryRemove(payload, out var savedPayload));
        var missing = await Assert.ThrowsExactlyAsync<IOException>(() => exporter.ExportAsync(version.Version.VersionId,
            version.Representation.RepresentationId, output, roots, default));
        Assert.AreEqual("History", CloudFailurePresentation.Kind(missing), missing.Message);
        Assert.IsFalse(Directory.Exists(output));
        Assert.IsTrue(files.TryAdd(payload, savedPayload!));

        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => exporter.ExportAsync(version.Version.VersionId,
            version.Representation.RepresentationId, output, roots, stop.Token, (_, complete) => { if (!complete) stop.Cancel(); }));
        Assert.IsFalse(Directory.Exists(output));
        var occupied = Path.Combine(f.Root, "occupied");
        Directory.CreateDirectory(occupied);
        await File.WriteAllTextAsync(Path.Combine(occupied, "world.txt"), "keep this");
        var requestsBeforeOccupied = dav.Requests.Count;
        await Assert.ThrowsExactlyAsync<IOException>(() => exporter.ExportAsync(version.Version.VersionId,
            version.Representation.RepresentationId, occupied, roots, default));
        Assert.HasCount(requestsBeforeOccupied, dav.Requests);
        Assert.AreEqual("keep this", await File.ReadAllTextAsync(Path.Combine(occupied, "world.txt")));

        var packsBefore = (await friend.Repository.ReadAllPacksAsync()).Count;
        await exporter.ExportAsync(version.Version.VersionId, version.Representation.RepresentationId, output, roots, default);
        Assert.IsTrue(version.Tree.EquivalentTo(await HistoryRewriteTree.ReadAsync(output)));
        Assert.HasCount(packsBefore, await friend.Repository.ReadAllPacksAsync());
        Assert.IsEmpty(friend.Offline.Read().Pins);
        Assert.IsTrue(initialHashes.All(pair => files.TryGetValue(pair.Key, out var bytes) && Convert.ToHexString(SHA256.HashData(bytes)) == pair.Value));
        var all = dav.Requests.ToArray();
        Assert.IsTrue(all.All(request => request.Authorized && ReadOnlyWebDav.IsRead(request.Method)));
        Assert.IsTrue(all.All(request => request.Path != "/dav/owner-notes.txt" || request.Method != "GET"), "Scope preview lists names; it does not open unrelated data.");
        TestContext.WriteLine($"WebDAV reads={all.Length}, writes=0, other projects={scope.OtherProjects.Count}, project sources={scope.Sources.Count}, "
            + "root permissions and payload permissions separated from missing data, canceled/preexisting targets preserved, local export identical");
    }
}
