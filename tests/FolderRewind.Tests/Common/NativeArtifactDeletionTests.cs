using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;

namespace FolderRewind.Tests;

[TestClass]
public sealed class NativeArtifactDeletionTests
{
    [TestMethod]
    public async Task ExplicitDeletionReleasesVersionDirectoryPinBeforeCollectingItsUnsharedRoot()
    {
        await using var f = new Fixture();
        await f.InitializeAsync();
        var shared = await f.AddAsync();
        var obsolete = await f.AddAsync(shared);
        var main = await f.AddAsync(shared);
        var branch = await f.AddAsync(shared);

        var project = new HistoryStorageProject(f.History.ConfigId, "test", f.Store.Root, f.History.Repository.Paths, []);
        var ownership = new HistoryArchiveStorageOwnership(_ => Task.FromResult<IReadOnlyList<HistoryStorageProject>>([project]));
        f.History.Repository.StorageOwnership = ownership;
        var store = new NativeArtifactStore(f.Store.Root, new UnusedCodec())
        {
            ProtectReclamationAsync = (path, token) => ownership.TryPinCollectionAsync(project.Id, path, token)
        };
        var deletion = new NativeArtifactVersionDeletion(f.History, store);

        var result = await deletion.CommitAsync(await f.PrepareAsync(deletion, obsolete), default);

        Assert.IsTrue(result.Committed);
        Assert.IsFalse(result.RecoveryRequired, result.Diagnostic);
        Assert.AreEqual(1L, result.ReclaimedBytes);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(store.PayloadPath(obsolete.Node))));
        foreach (var retained in new[] { shared, main, branch })
            Assert.IsTrue(File.Exists(store.PayloadPath(retained.Node)));
    }

    [TestMethod]
    public async Task DeletingVersionKeepsSharedClosureUntilLastOwnerIsDeleted()
    {
        await using var f = new Fixture(); await f.InitializeAsync();
        var a = await f.AddAsync(); var b = await f.AddAsync(a);
        var service = new NativeArtifactVersionDeletion(f.History, f.Store);
        var prepared = await f.PrepareAsync(service, a);
        var result = await service.CommitAsync(prepared, default);
        Assert.IsTrue(result.Committed); Assert.IsFalse(result.CleanupPending);
        Assert.AreEqual(0L, result.ReclaimedBytes);
        Assert.IsTrue(File.Exists(f.Store.PayloadPath(a.Node)));
        Assert.HasCount(1, (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries);
        Assert.IsTrue((await f.History.Query.GetAnnotationProjectionAsync(new(HistoryAnnotationTargetKind.Version, a.Version.VersionId.Value))).IsSuppressed);
        var last = await service.CommitAsync(await f.PrepareAsync(service, b), default);
        Assert.AreEqual(2L, last.ReclaimedBytes);
        Assert.IsEmpty((await f.Store.Ledger.LoadAsync()).Artifacts);
        Assert.IsFalse(File.Exists(f.Store.PayloadPath(a.Node)));
    }

    [TestMethod]
    public async Task DurableDeletionRecoversCatalogThenCollectsWithoutRetentionEnabled()
    {
        await using var f = new Fixture(); await f.InitializeAsync(); var a = await f.AddAsync();
        var service = new NativeArtifactVersionDeletion(f.History, f.Store, stage =>
        { if (stage == "pack-installed") throw new IOException("injected crash boundary"); });
        var result = await service.CommitAsync(await f.PrepareAsync(service, a), default);
        Assert.IsTrue(result.Committed); Assert.IsTrue(result.RecoveryRequired);
        Assert.IsTrue(File.Exists(f.Store.PayloadPath(a.Node)));
        await f.RestartAsync();
        Assert.IsEmpty((await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries);
        var reclaimed = await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 0, default);
        Assert.AreEqual(1L, reclaimed.Sum(r => r.ReclaimedBytes));
        Assert.IsEmpty(await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 0, default));
    }

    [TestMethod]
    public async Task WorkspaceProtectionAndChangedPreparationCannotBeBypassed()
    {
        await using var f = new Fixture(); await f.InitializeAsync(); var a = await f.AddAsync();
        await f.History.WorkspaceStore.SaveAsync(new(f.History.ConfigId, 1,
            [new WorkspaceSourceBaseline(a.Version.SourceId, a.Version.VersionId, WorkspaceBaselineRelation.Exact)]), 0);
        var service = new NativeArtifactVersionDeletion(f.History, f.Store);
        await Assert.ThrowsExactlyAsync<MaterializationPolicyCommandException>(() => f.PrepareAsync(service, a));
        await f.History.WorkspaceStore.SaveAsync(new(f.History.ConfigId, 2, []), 1);
        var prepared = await f.PrepareAsync(service, a);
        await f.History.Annotations.SetCommentAsync(new(HistoryAnnotationTargetKind.Version, a.Version.VersionId.Value), "changed");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.CommitAsync(prepared, default));
        Assert.IsTrue(File.Exists(f.Store.PayloadPath(a.Node)));
        Assert.HasCount(1, (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries);
    }

    [TestMethod]
    public async Task SameProcessRecoveryScansAgainAfterASuccessfulEarlierPass()
    {
        await using var f = new Fixture(); await f.InitializeAsync();
        var recovery = new HistoryRestoreService(f.History,
            new([new CoreArchiveRepresentationHandler(new UnusedCodec())]),
            _ => Task.FromResult<IRepresentationEnvironment>(new RepresentationEnvironment([], [], [])),
            new FileSystemHistoryRestoreMutationBackend())
        { RecoverNativeInsideOperation = (_, token) => NativeArtifactHistoryRecovery.RecoverAsync(f.History, f.Store, token) };
        for (var i = 0; i < 2; i++)
        {
            await f.Store.SavePendingAsync(new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"), new(Guid.NewGuid()), "Prepared"), default);
            Assert.HasCount(1, f.Store.Pending());
            await recovery.RecoverIncompleteAsync();
            Assert.IsEmpty(f.Store.Pending());
        }
    }

    [TestMethod]
    [DataRow(0)] [DataRow(1)]
    public async Task OrphanAccountingIsPersistedBeforeAckAndDoesNotRepeatAfterAckFailure(int keep)
    {
        await using var f = new Fixture(); await f.InitializeAsync(); var a = await f.AddAsync();
        var deletion = new NativeArtifactVersionDeletion(f.History, f.Store, point =>
        { if (point == "pack-installed") throw new IOException("injected durable deletion interruption"); });
        Assert.IsTrue((await deletion.CommitAsync(await f.PrepareAsync(deletion, a), default)).Committed);
        await f.RestartAsync();
        if (keep > 0) { var retained = await f.AddAsync(); await f.RecordBackupAsync(retained); }
        bool failAck = true;
        async Task<IReadOnlyList<NativeArtifactCollectionResult>> Collect(IReadOnlySet<SourceId> excluded, CancellationToken token)
        {
            var collections = await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, keep, token, deferAcknowledgment: true);
            return collections.Select(c => c with { Acknowledge = async ct =>
            {
                if (failAck) { failAck = false; throw new IOException("injected accounting acknowledgement failure"); }
                await c.Acknowledge!(ct);
            } }).ToArray();
        }
        var archive = new FolderRewind.Services.SevenZipArchiveProcessBackend(() => null, () => null, false, ".marker");
        var cleanup = new HistoryCleanupCoordinator(f.History, new([new CoreArchiveRepresentationHandler(new UnusedCodec())]),
            archive, f.Planner(), f.Store.Root, Collect);
        var first = await cleanup.ExecuteAsync(keep, 0, HistoryRetentionBenefitPolicy.CountFirst, HistoryCleanupExecutionMode.ManualRewrite);
        Assert.AreEqual(1L, first!.Sources.Sum(s => s.ReclaimedBytes));
        Assert.IsTrue(first.HasWarnings);
        var second = await cleanup.ExecuteAsync(keep, 0, HistoryRetentionBenefitPolicy.CountFirst, HistoryCleanupExecutionMode.ManualRewrite);
        Assert.AreEqual(0L, second!.Sources.Sum(s => s.ReclaimedBytes));
        var third = await cleanup.ExecuteAsync(keep, 0, HistoryRetentionBenefitPolicy.CountFirst, HistoryCleanupExecutionMode.ManualRewrite);
        Assert.AreEqual(0L, third?.Sources.Sum(s => s.ReclaimedBytes) ?? 0);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("corrupt")]
    [DataRow("known")]
    [DataRow("ledger")]
    public async Task LegacyAndNewReceiptsUseTheSameDurableAccountingBeforeAcknowledgement(string legacyReport)
    {
        await using var f = new Fixture();
        await f.InitializeAsync();
        var old = await f.AddAsync();
        var catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        await f.History.LocalReplicaCatalogStore.SaveAsync(new(f.History.ConfigId, catalog.CatalogRevision + 1, []), catalog.CatalogRevision);
        var legacy = (await f.Store.CollectDetailedAsync([], default)).Single();
        var oldIntent = Path.Combine(f.Store.Root, "gc", legacy.Id + ".json");
        var oldJson = JsonNode.Parse(await File.ReadAllTextAsync(oldIntent))!.AsObject();
        Assert.IsTrue(oldJson.Remove("HasAccountingReceipt"));
        await File.WriteAllTextAsync(oldIntent, oldJson.ToJsonString());
        Assert.IsTrue(f.Store.PendingCollectionReceipts().Single().LegacyAccounting);
        Assert.IsFalse(File.Exists(f.Store.PayloadPath(old.Node)));
        var localState = f.History.Repository.Paths.LocalStateRoot;
        var display = Path.Combine(localState, "retention-report.json");
        if (legacyReport == "corrupt") await File.WriteAllTextAsync(display, "{");
        if (legacyReport == "known")
            await File.WriteAllTextAsync(display, JsonSerializer.Serialize(new HistoryCleanupReport { NativeCollectionIds = [legacy.Id] }));
        if (legacyReport == "ledger")
            await File.WriteAllTextAsync(Path.Combine(localState, "retention-accounting.json"),
                JsonSerializer.Serialize(new { Version = 1, CollectionIds = new[] { legacy.Id } }));
        var fresh = await f.AddAsync();
        catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        await f.History.LocalReplicaCatalogStore.SaveAsync(new(f.History.ConfigId, catalog.CatalogRevision + 1, []), catalog.CatalogRevision);

        bool failAck = true;
        async Task<IReadOnlyList<NativeArtifactCollectionResult>> Collect(IReadOnlySet<SourceId> excluded, CancellationToken token)
        {
            var rows = await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 0, token, deferAcknowledgment: true);
            return rows.Select(row => row with { Acknowledge = ct => failAck
                ? Task.FromException(new IOException("injected acknowledgement failure"))
                : row.Acknowledge!(ct) }).ToArray();
        }
        var archive = new FolderRewind.Services.SevenZipArchiveProcessBackend(() => null, () => null, false, ".marker");
        var cleanup = new HistoryCleanupCoordinator(f.History, new([new PluginArtifactRepresentationHandler(new ReadyNativeBackend())]),
            archive, f.Planner(), f.Store.Root, Collect);
        var first = (await cleanup.ExecuteAsync(0, 0, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly))!;
        var unknown = legacyReport is "known" or "ledger" ? 0 : 1;
        Assert.AreEqual(unknown, first.UnknownHistoricalNativeReceipts);
        Assert.AreEqual(1L, first.Sources.Sum(row => row.ReclaimedBytes));
        Assert.IsFalse(File.Exists(f.Store.PayloadPath(fresh.Node)));
        Assert.HasCount(2, f.Store.PendingCollectionReceipts());
        Assert.Contains(i => i.Code == "CollectionAckPending", first.Issues);

        await File.WriteAllTextAsync(display, "{");
        failAck = false;
        var retry = (await cleanup.ExecuteAsync(0, 0, HistoryRetentionBenefitPolicy.SpaceFirst, HistoryCleanupExecutionMode.AutomaticPruneOnly))!;
        Assert.AreEqual(0L, retry.Sources.Sum(row => row.ReclaimedBytes));
        Assert.AreEqual(unknown, retry.UnknownHistoricalNativeReceipts);
        Assert.IsFalse(retry.HasWarnings);
        Assert.IsEmpty(f.Store.PendingCollectionReceipts());
    }

    [TestMethod]
    [DataRow(0)] [DataRow(1)] [DataRow(2)]
    public async Task RetentionCountPrunesOnlyUnprotectedNativeRoots(int keep)
    {
        await using var f = new Fixture(); await f.InitializeAsync();
        var a = await f.AddAsync(); var b = await f.AddAsync(); var c = await f.AddAsync();
        foreach (var item in new[] { a, b, c }) await f.RecordBackupAsync(item);
        var collections = await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, keep, default);
        Assert.AreEqual(keep == 0 ? 0 : 3 - keep, collections.Sum(r => r.DeletedObjects));
        Assert.HasCount(keep == 0 ? 3 : keep, (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries);
        Assert.IsTrue(File.Exists(f.Store.PayloadPath(c.Node)));
    }

    [TestMethod]
    public async Task RetentionKeepsSharedNativeDependenciesUntilNewIndependentCapture()
    {
        await using var f = new Fixture(); await f.InitializeAsync();
        var a = await f.AddAsync(); var b = await f.AddAsync(a);
        await f.RecordBackupAsync(a); await f.RecordBackupAsync(b);
        Assert.IsEmpty(await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 1, default));
        Assert.IsTrue(File.Exists(f.Store.PayloadPath(a.Node)));
        var c = await f.AddAsync(); await f.RecordBackupAsync(c);
        var results = await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 1, default);
        Assert.AreEqual(2, results.Sum(r => r.DeletedObjects)); Assert.IsTrue(File.Exists(f.Store.PayloadPath(c.Node)));
    }

    [TestMethod]
    public async Task BlockedSourceAndItsSharedObjectsSurviveAnotherSourcesRetention()
    {
        await using var f = new Fixture();
        await f.InitializeAsync();
        var old = await f.AddAsync();
        var pinnedByGroup = await f.AddAsync(old);
        var independent = SourceId.New();
        var unused = await f.AddAsync(sourceOverride: independent);
        var kept = await f.AddAsync(sourceOverride: independent);
        foreach (var item in new[] { old, pinnedByGroup, unused, kept }) await f.RecordBackupAsync(item);
        await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 1, default,
            excludedSources: new HashSet<SourceId> { old.Version.SourceId });
        var local = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries.Select(e => e.RepresentationId).ToHashSet();
        foreach (var item in new[] { old, pinnedByGroup, kept })
        {
            Assert.Contains(item.Representation.RepresentationId, local);
            Assert.IsTrue(File.Exists(f.Store.PayloadPath(item.Node)));
        }
        Assert.IsFalse(File.Exists(f.Store.PayloadPath(unused.Node)));
    }

    [TestMethod]
    public async Task OrphanCollectionWithRetentionOffPreservesHeldCloudRootsAndRejectsUnknownProtection()
    {
        await using var f = new Fixture(); await f.InitializeAsync();
        var protectedItem = await f.AddAsync(); var orphan = await f.AddAsync();
        var pack = (await f.History.Repository.ReadAllPacksAsync()).Single(p => p.Pack.Objects.Any(o => o.Id == protectedItem.Representation.RepresentationId.ToString())).Pack;
        _ = f.History.CloudJobs.RegisterManual(pack, new("test", "revision", "binding", "test:remote", f.History.ConfigId.Value), [protectedItem.Representation.RepresentationId]);
        var catalog = (await f.History.LocalReplicaCatalogStore.LoadAsync()).Value!;
        await f.History.LocalReplicaCatalogStore.SaveAsync(new(f.History.ConfigId, catalog.CatalogRevision + 1, []), catalog.CatalogRevision);
        Assert.ThrowsExactly<InvalidOperationException>(() => f.History.CloudJobs.RequireCleanupSafe());
        var results = await NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 0, default);
        Assert.AreEqual(1L, results.Sum(r => r.ReclaimedBytes));
        Assert.IsTrue(File.Exists(f.Store.PayloadPath(protectedItem.Node)));
        Assert.IsFalse(File.Exists(f.Store.PayloadPath(orphan.Node)));
        await File.WriteAllTextAsync(f.History.CloudJobs.JournalPath + ".attention", "unknown");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => NativeArtifactRetention.CollectAsync(f.History, f.Planner(), f.Store, 0, default));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "NativeDeletion", Guid.NewGuid().ToString("N"));
        private readonly HistoryConfigId config = new(Guid.NewGuid().ToString("N"));
        private readonly SourceId source = SourceId.New();
        public HistoryRuntime History { get; private set; } = null!;
        public NativeArtifactStore Store { get; private set; } = null!;
        public sealed record Item(SourceVersion Version, VersionRepresentation Representation, ArtifactLedgerEntry Node);
        public async Task InitializeAsync()
        {
            Store = new(Path.Combine(root, "store"), new UnusedCodec());
            History = new(new FileHistoryRepository(config, new(Path.Combine(root, "history"))));
            await History.InitializeAsync();
            await History.WorkspaceStore.SaveAsync(new(config, 0, []), -1);
            await History.LocalReplicaCatalogStore.SaveAsync(new(config, 0, []), -1);
        }
        public async Task<Item> AddAsync(Item? dependency = null, SourceId? sourceOverride = null)
        {
            var owner = sourceOverride ?? source;
            var id = new ArtifactId(Guid.NewGuid());
            var version = new SourceVersion(VersionId.New(), config, owner, [], DateTimeOffset.UtcNow, null,
                CaptureScope.FullSource, CaptureOutcome.Captured, [], new("test", "isolated"), null, HistoryProvenance.Native("test"));
            var representation = new VersionRepresentation(RepresentationId.New(), version.VersionId, RepresentationKind.PluginArtifact,
                "test-format", [], MaterializationFidelity.Exact, null, null, new Dictionary<string, string>
                { ["nativeArtifactContractVersion"] = "2", ["incrementalEvidence"] = "2", ["artifactRootId"] = id.Value.ToString("D"), ["pluginId"] = "plugin.test" });
            var node = new ArtifactLedgerEntry(id, new(new("plugin.test"), "test-format"), 1, new(new("plugin.test"), "restore"),
                config.Value, owner.Value, "artifacts/" + id.Value.ToString("N"), new string('A', 64), 1, new string('B', 64), 1,
                ArtifactCompleteness.Complete, CoreCaptureMode.Full, dependency is null ? [] : [dependency.Node.ArtifactId],
                Guid.NewGuid().ToString("N"), ArtifactAvailability.Available, ArtifactAvailability.Missing);
            var ledger = await Store.Ledger.LoadAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(Store.PayloadPath(node))!);
            await File.WriteAllBytesAsync(Store.PayloadPath(node), [1]);
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
            await File.WriteAllTextAsync(Path.Combine(Store.Root, ".folderrewind", "artifact-ledger.v2.json"),
                JsonSerializer.Serialize(ledger with { Revision = new(Guid.NewGuid().ToString("N")), Artifacts = ledger.Artifacts.Append(node).ToArray() }, options));
            var codec = new HistoryPackCodec();
            await History.Repository.CommitAsync(new(PackId.New(), HistoryTransactionId.New(), DateTimeOffset.UtcNow,
                new object[] { version, representation }.Select(o => codec.CreateObject(o))));
            await History.EnsureIndexCurrentAsync();
            var catalog = (await History.LocalReplicaCatalogStore.LoadAsync()).Value!;
            await History.LocalReplicaCatalogStore.SaveAsync(new(config, catalog.CatalogRevision + 1, catalog.Entries.Append(
                new(representation.RepresentationId, LocalReplicaId.New(), LocalReplicaLocator.ControlledAbsolute(Store.PayloadPath(node)), DateTimeOffset.UtcNow))), catalog.CatalogRevision);
            return new(version, representation, node);
        }
        public Task<PreparedNativeArtifactDeletion> PrepareAsync(NativeArtifactVersionDeletion service, Item item)
            => service.PrepareAsync(item.Version.VersionId, item.Representation.RepresentationId, Store.PayloadPath(item.Node), root, true, true, default);
        public HistoryRetentionPlanner Planner() => new(History, new([new PluginArtifactRepresentationHandler(new ReadyNativeBackend())]),
            _ => Task.FromResult<IRepresentationEnvironment>(new RepresentationEnvironment([], [], [])), new FileSystemHistoryLocalPayloadStore());
        public async Task RecordBackupAsync(Item item)
        {
            var runId = RunId.New();
            var checkpoint = new SourceCheckpoint(CheckpointId.New(), config, item.Version.CreatedAtUtc, runId,
                HistoryProvenance.Native("test"), [new CheckpointSource(item.Version.SourceId, item.Version.SourceDescriptorSnapshot,
                    item.Version.VersionId, CheckpointSourceDisposition.Captured)]);
            var run = new BackupRun(runId, config, item.Version.CreatedAtUtc, item.Version.CreatedAtUtc,
                BackupInvocationKind.Manual, BackupRunOutcome.Completed,
                [new BackupRunSourceResult(item.Version.SourceId, BackupRunSourceOutcome.Captured, item.Version.VersionId, [], checkpoint.CheckpointId)], []);
            var codec = new HistoryPackCodec();
            await History.Repository.CommitAsync(new(PackId.New(), HistoryTransactionId.New(), DateTimeOffset.UtcNow,
                new object[] { checkpoint, run }.Select(o => codec.CreateObject(o))));
            await History.EnsureIndexCurrentAsync();
        }
        public async Task RestartAsync()
        {
            await History.DisposeAsync(); History = new(new FileHistoryRepository(config, new(Path.Combine(root, "history"))));
            await History.InitializeAsync();
        }
        public async ValueTask DisposeAsync()
        { if (History is not null) await History.DisposeAsync(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    private sealed class ReadyNativeBackend : IPluginArtifactBackend
    {
        public ValueTask<PluginArtifactProbeResult> ProbeAsync(Guid root, string plugin, CancellationToken token)
            => ValueTask.FromResult(new PluginArtifactProbeResult(true, true, MaterializationFidelity.Exact, "fixture"));
        public ValueTask<PayloadVerificationResult> VerifyAsync(Guid root, string plugin, CancellationToken token)
            => ValueTask.FromResult(new PayloadVerificationResult(true, "fixture", ""));
        public ValueTask MaterializeAsync(Guid root, string plugin, string target, CancellationToken token)
            => throw new AssertFailedException("Retention must not decode or rebuild Native envelopes.");
    }
    private sealed class UnusedCodec : IArtifactEnvelopeCodec, IArchiveRepresentationBackend
    {
        public ValueTask<PayloadVerificationResult> VerifyAsync(VersionRepresentation representation, string path, CancellationToken token)
            => throw new AssertFailedException("Orphan collection must not verify Core archives.");
        public ValueTask MaterializeAsync(IReadOnlyList<ArchiveMaterializationInput> inputs, string target, CancellationToken token)
            => throw new AssertFailedException("Orphan collection must not materialize Core archives.");
        public Task PackAsync(string source, string target, bool encrypted, CancellationToken token) => throw new AssertFailedException("Deletion must not rebuild envelopes.");
        public Task UnpackAsync(string source, string target, bool encrypted, CancellationToken token) => throw new AssertFailedException("Deletion must not decode envelopes.");
    }
}
