using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class CloudRepositoryDiscoveryTests
{
    private string _root = null!;
    private string CacheRoot => Path.Combine(_root, "cache");
    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "FolderRewindCloudDiscovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "rclone.conf"), "[fixture]\ntype = local\n");
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [TestMethod]
    public async Task AdoptionProofReadsOriginalBytesEvenWhenDiscoveryCacheContainsTheSamePackId()
    {
        using var context = Context();
        var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
        var reader = new ReadOnlyReader();
        var entry = reader.Add(new(Guid.NewGuid().ToString("N")));
        var original = CloudDiscoveryFixturePack.Create(entry.Id, "original source");
        entry.Packs.Add(original.Id, original.Bytes);
        var discovery = new CloudRepositoryDiscoveryService(CacheRoot);
        var repository = (await discovery.RefreshAsync(target, reader, null, default)).Repositories.Single();
        await using (var cached = await discovery.OpenAsync(target, repository, reader, default))
            Assert.AreEqual(original.Version, cached.Versions.Single().VersionId);
        var confirmed = await CloudAdoptionHistoryReader.ReadAsync(target, repository, reader, default);
        var replacement = CloudDiscoveryFixturePack.Create(entry.Id, "different source");
        var codec = new HistoryPackCodec();
        var decoded = codec.Decode(replacement.Bytes).Pack;
        entry.Packs[original.Id] = codec.Encode(new(original.Id, decoded.TransactionId, decoded.CreatedAtUtc, decoded.Objects));

        var changed = await CloudAdoptionHistoryReader.ReadAsync(target, repository, reader, default);

        Assert.AreNotEqual(confirmed.Fingerprint, changed.Fingerprint);
        Assert.AreEqual("different source", changed.Sources.Single().Name);
        Assert.AreEqual(original.Id, changed.Packs.Single().Pack.PackId);
        reader.AcquireFailure = new IOException("the current remote is unavailable");
        await Assert.ThrowsExactlyAsync<IOException>(() => CloudAdoptionHistoryReader.ReadAsync(target, repository, reader, default));
        Assert.IsFalse(Directory.Exists(HistoryRepositoryPaths.ForConfigDirectory(CacheRoot, entry.Id).RepositoryRoot));
    }

    [TestMethod]
    public async Task AdoptionProofRejectsAPackAddedWhileTheSnapshotIsReading()
    {
        using var context = Context();
        var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
        var reader = new ReadOnlyReader();
        var entry = reader.Add(new(Guid.NewGuid().ToString("N")));
        var original = CloudDiscoveryFixturePack.Create(entry.Id, "original source");
        var later = CloudDiscoveryFixturePack.Create(entry.Id, "later source");
        entry.Packs.Add(original.Id, original.Bytes);
        reader.PauseDownload = _ => { entry.Packs.TryAdd(later.Id, later.Bytes); return Task.CompletedTask; };
        var repository = new DiscoveredCloudRepository(entry.Folder, entry.Id, null, null);

        var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            CloudAdoptionHistoryReader.ReadAsync(target, repository, reader, default));

        Assert.AreEqual("CloudAdoption_HistoryChanged", failure.Message);
        CollectionAssert.AreEqual(new[] { original.Id }, reader.Downloads);
    }

    [TestMethod]
    public async Task UnusableLocalIndexRetriesOnceInPrivateShortDirectory()
    {
        using var context = Context();
        var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
        var reader = new ReadOnlyReader();
        var entry = reader.Add(new(Guid.NewGuid().ToString("N")));
        var pack = CloudDiscoveryFixturePack.Create(entry.Id, "recoverable source");
        entry.Packs.Add(pack.Id, pack.Bytes);
        var repo = new DiscoveredCloudRepository(entry.Folder, entry.Id, null, null);
        var paths = new CloudRepositoryDiscoveryCache(CacheRoot, target).HistoryPaths(entry.Id);
        Directory.CreateDirectory(Path.Combine(paths.IndexRoot, "history-index.db"));
        var shortRoot = Path.Combine(_root, "short");
        var service = new CloudRepositoryDiscoveryService(CacheRoot, shortIndexDirectory: shortRoot);
        var attempts = 0;
        await using var history = await service.OpenAsync(target, repo, reader, default, () => attempts++);
        Assert.AreEqual(1, attempts);
        Assert.AreEqual(pack.Version, history.Versions.Single().VersionId);
        Assert.IsTrue(Path.GetFullPath(history.Runtime.Index.IndexPath).StartsWith(shortRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        CollectionAssert.AreEqual(new[] { pack.Id }, reader.Downloads);
    }

    [TestMethod]
    public async Task CompleteDiscoveryPaginatesWithoutPullingLegacyPacksAndSelectedPullImportsOnlyMissingPacks()
    {
        using var context = Context();
        var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
        var service = new CloudRepositoryDiscoveryService(CacheRoot);
        var reader = new ReadOnlyReader();
        var project = reader.Add(new("Legacy project"));
        for (var i = 0; i < OnboardingOperationBudgets.RemoteBatch + 6; i++)
            reader.Add(new(Guid.NewGuid().ToString("N")));
        var firstPack = CloudDiscoveryFixturePack.Create(project.Id, "synthetic old world");
        project.Packs.Add(firstPack.Id, firstPack.Bytes);
        var publishedBatches = new BatchRecorder();

        var catalog = await service.RefreshAsync(target, reader, publishedBatches, default);
        var discoveredProject = catalog.Repositories.Single(entry => entry.ConfigId == project.Id);

        Assert.AreEqual(CloudDiscoveryFailure.None, catalog.Failure);
        Assert.HasCount(OnboardingOperationBudgets.RemoteBatch + 7, catalog.Repositories);
        Assert.IsGreaterThan(1, publishedBatches.Counts.Count);
        Assert.AreEqual(catalog.Repositories.Length, publishedBatches.Counts[^1]);
        Assert.AreEqual(catalog.Repositories.Length, reader.DescriptorReads);
        Assert.AreEqual(catalog.Repositories.Length, reader.DisplayReads);
        Assert.AreEqual(0, reader.PackListings);
        Assert.IsEmpty(reader.Downloads);
        Assert.IsNull(discoveredProject.DisplayName);

        await using (var first = await service.OpenAsync(target, discoveredProject, reader, default))
        {
            Assert.AreEqual(1, first.DownloadedPacks);
            Assert.AreEqual(firstPack.Version, first.Versions.Single().VersionId);
            Assert.IsNull((await first.Runtime.WorkspaceStore.LoadAsync()).Value);
        }
        var nextPack = CloudDiscoveryFixturePack.Create(project.Id, "synthetic later world");
        project.Packs.Add(nextPack.Id, nextPack.Bytes);
        var restarted = new CloudRepositoryDiscoveryService(CacheRoot);
        var cached = await restarted.LoadAsync(target, default);
        Assert.HasCount(catalog.Repositories.Length, cached.Repositories);
        await using (var next = await restarted.OpenAsync(target, discoveredProject, reader, default))
        {
            Assert.AreEqual(1, next.DownloadedPacks);
            CollectionAssert.AreEquivalent(new[] { firstPack.Version, nextPack.Version }, next.Versions.Select(v => v.VersionId).ToArray());
        }
        await using (var unchanged = await restarted.OpenAsync(target, discoveredProject, reader, default))
        {
            Assert.AreEqual(0, unchanged.DownloadedPacks);
            Assert.HasCount(2, unchanged.Versions);
        }
        CollectionAssert.AreEqual(new[] { firstPack.Id, nextPack.Id }, reader.Downloads);
        TestContext.WriteLine($"folders={catalog.Repositories.Length} batches={publishedBatches.Counts.Count} descriptorReads={reader.DescriptorReads} "
            + $"displayReads={reader.DisplayReads} packListings={reader.PackListings} packDownloads={reader.Downloads.Count}");
    }

    [TestMethod]
    public async Task PartialAndOfflineRefreshPreserveKnownProjectsAndSuccessTime()
    {
        using var context = Context();
        var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
        var clock = new TestClock();
        var service = new CloudRepositoryDiscoveryService(CacheRoot, clock);
        var reader = new ReadOnlyReader();
        var a = reader.Add(new("World A"));
        var b = reader.Add(new("World B"));
        var initial = await service.RefreshAsync(target, reader, null, default);
        var c = reader.Add(new("World C"));

        reader.Folders = [a.Folder, c.Folder];
        reader.ListFailure = new RcloneProcessException(1, "directory enumeration interrupted after sending partial output");
        var partial = await service.RefreshAsync(target, reader, null, default);
        Assert.AreEqual(CloudDiscoveryFailure.ListingIncomplete, partial.Failure);
        Assert.AreEqual(initial.LastSucceededAtUtc, partial.LastSucceededAtUtc);
        CollectionAssert.AreEquivalent(new[] { a.Id, b.Id, c.Id }, partial.Repositories.Select(r => r.ConfigId).ToArray());
        var listsBeforeBackoff = reader.Listings;
        var duringBackoff = await service.RefreshAsync(target, reader, null, default);
        Assert.AreEqual(partial.RetryAfterUtc, duringBackoff.RetryAfterUtc);
        Assert.AreEqual(listsBeforeBackoff, reader.Listings);

        clock.Advance(TimeSpan.FromSeconds(15));
        reader.Folders = [];
        reader.ListFailure = new IOException("connectex: connection refused");
        var offline = await service.RefreshAsync(target, reader, null, default);
        Assert.AreEqual(CloudDiscoveryFailure.Offline, offline.Failure);
        Assert.HasCount(3, offline.Repositories);
        Assert.AreEqual(initial.LastSucceededAtUtc, offline.LastSucceededAtUtc);
        Assert.AreEqual(clock.GetUtcNow().AddSeconds(30), offline.RetryAfterUtc);
        Assert.HasCount(3, (await new CloudRepositoryDiscoveryService(CacheRoot).LoadAsync(target, default)).Repositories);

        clock.Advance(TimeSpan.FromSeconds(30));
        reader.Folders = [b.Folder];
        reader.ListFailure = null;
        var recovered = await service.RefreshAsync(target, reader, null, default);
        Assert.AreEqual(b.Id, recovered.Repositories.Single().ConfigId);
        Assert.AreEqual(clock.GetUtcNow(), recovered.LastSucceededAtUtc);
        Assert.AreEqual(CloudDiscoveryFailure.None, recovered.Failure);
        TestContext.WriteLine($"complete=2 partial=3 offline=3 recovered=1 remoteListings={reader.Listings} backoffListings=0");
    }

    [TestMethod]
    public async Task CachedPacksRemainOfflineAndAreIsolatedByRootConnectionRevisionAndConfigId()
    {
        var service = new CloudRepositoryDiscoveryService(CacheRoot);
        var reader = new ReadOnlyReader();
        var entry = reader.Add(new("world #1"));
        var otherEntry = reader.Add(new("world #2"));
        var pack = CloudDiscoveryFixturePack.Create(entry.Id, "cached history");
        entry.Packs.Add(pack.Id, pack.Bytes);
        CloudRepositoryDiscoveryTarget firstTarget;
        DiscoveredCloudRepository repository;
        using (var context = Context())
        {
            firstTarget = CloudRepositoryDiscoveryTarget.FromConnection(context, "profile", "first");
            var catalog = await service.RefreshAsync(firstTarget, reader, null, default);
            repository = catalog.Repositories.Single(r => r.ConfigId == entry.Id);
            await using var opened = await service.OpenAsync(firstTarget, repository, reader, default);
            Assert.AreEqual(pack.Version, opened.Versions.Single().VersionId);
        }

        reader.AcquireFailure = new IOException("connectex: connection refused");
        await using (var offline = await service.OpenAsync(firstTarget, repository, reader, default))
        {
            Assert.AreEqual(pack.Version, offline.Versions.Single().VersionId);
            Assert.AreEqual(0, offline.DownloadedPacks);
            Assert.AreEqual(CloudDiscoveryFailure.Offline, offline.Observation.Failure);
            Assert.IsNotNull(offline.Observation.LastSucceededAtUtc);
        }
        var otherRepository = new DiscoveredCloudRepository(otherEntry.Folder, otherEntry.Id, null, null);
        await AssertEmptyHistory(firstTarget, otherRepository);

        using (var sameConfigDifferentRoot = Context("fixture:other-root"))
            await AssertEmptyTarget(CloudRepositoryDiscoveryTarget.FromConnection(sameConfigDifferentRoot, "profile", "first"));
        using (var sameConfigDifferentProfileRevision = Context())
            await AssertEmptyTarget(CloudRepositoryDiscoveryTarget.FromConnection(sameConfigDifferentProfileRevision, "profile", "second"));
        File.WriteAllText(Path.Combine(_root, "rclone.conf"), "[fixture]\ntype = local\ncase_sensitive = false\n");
        using (var replacedCredentials = Context())
            await AssertEmptyTarget(CloudRepositoryDiscoveryTarget.FromConnection(replacedCredentials, "profile", "first"));

        Assert.HasCount(2, (await service.LoadAsync(firstTarget, default)).Repositories);
        Assert.HasCount(1, reader.Downloads);
        TestContext.WriteLine("offlineCachedVersions=1 otherConfigVersions=0 otherRootVersions=0 otherProfileRevisionVersions=0 newCredentialVersions=0");

        async Task AssertEmptyTarget(CloudRepositoryDiscoveryTarget target)
        {
            Assert.AreNotEqual(firstTarget.Key, target.Key);
            Assert.IsEmpty((await service.LoadAsync(target, default)).Repositories);
            await AssertEmptyHistory(target, repository);
        }

        async Task AssertEmptyHistory(CloudRepositoryDiscoveryTarget target, DiscoveredCloudRepository selected)
        {
            await using var result = await service.OpenAsync(target, selected, reader, default);
            Assert.IsEmpty(result.Versions);
            Assert.AreEqual(CloudDiscoveryFailure.Offline, result.Observation.Failure);
            Assert.IsNull(result.Observation.LastSucceededAtUtc);
        }
    }

    [TestMethod]
    public async Task DuplicateRefreshSharesOneListingAndCancellationLeavesCommittedCatalogAndPacks()
    {
        using var context = Context();
        var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
        var service = new CloudRepositoryDiscoveryService(CacheRoot);
        var reader = new ReadOnlyReader();
        var project = reader.Add(new("synthetic world"));
        var enteredList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.PauseList = token =>
        {
            enteredList.TrySetResult();
            return resumeList.Task.WaitAsync(token);
        };
        var first = service.RefreshAsync(target, reader, null, default);
        await enteredList.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.RefreshAsync(target, reader, null, default);
        resumeList.SetResult();
        await Task.WhenAll(first, second);
        var initial = await first;
        Assert.AreEqual(initial.LastSucceededAtUtc, (await second).LastSucceededAtUtc);
        Assert.AreEqual(1, reader.Listings);
        reader.PauseList = null;

        var repository = initial.Repositories.Single();
        var pack = CloudDiscoveryFixturePack.Create(project.Id, "first world");
        project.Packs.Add(pack.Id, pack.Bytes);
        await using (var opened = await service.OpenAsync(target, repository, reader, default))
            Assert.HasCount(1, opened.Versions);

        using var canceledList = new CancellationTokenSource();
        reader.PauseList = token => { canceledList.Cancel(); return Task.FromCanceled(token); };
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.RefreshAsync(target, reader, null, canceledList.Token));
        var afterCancel = await service.LoadAsync(target, default);
        Assert.AreEqual(initial.LastSucceededAtUtc, afterCancel.LastSucceededAtUtc);
        Assert.AreEqual(repository, afterCancel.Repositories.Single());

        var nextPack = CloudDiscoveryFixturePack.Create(project.Id, "pending world");
        project.Packs.Add(nextPack.Id, nextPack.Bytes);
        using var canceledPull = new CancellationTokenSource();
        reader.PauseDownload = token => { canceledPull.Cancel(); return Task.FromCanceled(token); };
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.OpenAsync(target, repository, reader, canceledPull.Token));
        reader.AcquireFailure = new IOException("connection refused");
        await using var offline = await service.OpenAsync(target, repository, reader, default);
        Assert.AreEqual(pack.Version, offline.Versions.Single().VersionId);
        Assert.HasCount(1, offline.Versions);
        TestContext.WriteLine($"coalescedListings=1 canceledListings=1 catalogRows={afterCancel.Repositories.Length} packsAfterCancel={offline.Versions.Length}");
    }

    [TestMethod]
    public async Task ADescriptorWithAnotherProjectIdentityCannotEnterDiscovery()
    {
        using var context = Context();
        var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
        var service = new CloudRepositoryDiscoveryService(CacheRoot);
        var reader = new ReadOnlyReader();
        var original = reader.Add(new("requested project"));
        var fake = HistoryRepositoryDescriptor.Create(new("foreign project")).ToCanonicalBytes();
        original.Descriptor = fake;

        var catalog = await service.RefreshAsync(target, reader, null, default);

        Assert.AreEqual(CloudDiscoveryFailure.InvalidDescriptor, catalog.Failure);
        Assert.IsEmpty(catalog.Repositories);
        Assert.AreEqual(0, reader.DisplayReads);
        Assert.AreEqual(0, reader.PackListings);
        Assert.IsEmpty(reader.Downloads);
    }

    private RcloneExecutionContext Context(string root = "fixture:root")
        => new(Environment.ProcessPath!, Path.Combine(_root, "rclone.conf"), _root, root, Path.Combine(_root, "tasks"));

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 2, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan interval) => _now += interval;
    }

    private sealed class BatchRecorder : IProgress<CloudDiscoveryCatalog>
    {
        internal List<int> Counts { get; } = [];
        public void Report(CloudDiscoveryCatalog value) => Counts.Add(value.Repositories.Length);
    }

    private sealed class ReadOnlyReader : ICloudRepositoryDiscoveryReader
    {
        private readonly Dictionary<string, Repository> _entries = new(StringComparer.Ordinal);
        internal string[]? Folders { get; set; }
        internal Exception? ListFailure { get; set; }
        internal Exception? AcquireFailure { get; set; }
        internal Func<CancellationToken, Task>? PauseList { get; set; }
        internal Func<CancellationToken, Task>? PauseDownload { get; set; }
        internal int Listings, DescriptorReads, DisplayReads, PackListings;
        internal List<PackId> Downloads { get; } = [];

        internal Repository Add(HistoryConfigId id)
        {
            var repository = new Repository(id);
            _entries.Add(repository.Folder, repository);
            return repository;
        }

        public Task<IDisposable?> AcquireAsync(CancellationToken token)
            => AcquireFailure is { } failure ? Task.FromException<IDisposable?>(failure) : Task.FromResult<IDisposable?>(null);

        public async Task ListFoldersAsync(Action<string> observed, CancellationToken token)
        {
            Interlocked.Increment(ref Listings);
            if (PauseList is { } pause) await pause(token);
            foreach (var folder in Folders ?? _entries.Keys.ToArray()) observed(folder);
            if (ListFailure is { } failure) throw failure;
        }

        public Task<byte[]?> ReadDescriptorAsync(string folder, CancellationToken token)
        {
            Interlocked.Increment(ref DescriptorReads);
            return Task.FromResult(_entries.GetValueOrDefault(folder)?.Descriptor);
        }

        public Task<CloudRepositoryDisplay?> ReadDisplayAsync(HistoryConfigId id, CancellationToken token)
        {
            Interlocked.Increment(ref DisplayReads);
            return Task.FromResult<CloudRepositoryDisplay?>(null);
        }

        public Task<IReadOnlyList<PackId>> ListPacksAsync(HistoryConfigId id, CancellationToken token)
        {
            Interlocked.Increment(ref PackListings);
            return Task.FromResult<IReadOnlyList<PackId>>(_entries[HistoryRepositoryPaths.EncodeConfigPathSegment(id)].Packs.Keys.ToArray());
        }

        public async Task<byte[]> DownloadPackAsync(HistoryConfigId id, PackId pack, CancellationToken token)
        {
            if (PauseDownload is { } pause) await pause(token);
            Downloads.Add(pack);
            return _entries[HistoryRepositoryPaths.EncodeConfigPathSegment(id)].Packs[pack];
        }

        internal sealed class Repository(HistoryConfigId id)
        {
            internal HistoryConfigId Id { get; } = id;
            internal string Folder => HistoryRepositoryPaths.EncodeConfigPathSegment(Id);
            internal byte[] Descriptor { get; set; } = HistoryRepositoryDescriptor.Create(id).ToCanonicalBytes();
            internal Dictionary<PackId, byte[]> Packs { get; } = [];
        }
    }
}

internal static class CloudDiscoveryFixturePack
{
    internal static (PackId Id, VersionId Version, byte[] Bytes) Create(HistoryConfigId id, string name)
    {
        var version = new SourceVersion(VersionId.New(), id, SourceId.New(), [], DateTimeOffset.UtcNow, null,
            CaptureScope.FullSource, CaptureOutcome.Recovered, [], new SourceDescriptorSnapshot(name, name),
            name, HistoryProvenance.Native("cloud-discovery-test"));
        var codec = new HistoryPackCodec();
        var pack = new HistoryCommitPack(PackId.New(), HistoryTransactionId.New(), DateTimeOffset.UtcNow, [codec.CreateObject(version)]);
        return (pack.PackId, version.VersionId, codec.Encode(pack));
    }
}
