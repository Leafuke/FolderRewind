using FolderRewind.History.Application;
using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using FolderRewind.Services;
using System.Security.Cryptography;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryWorkingStatePreservationTests
{
    [TestMethod]
    public async Task TwoDeviceCheckoutPreservesDirtyBytesAndAllThreeAncestorsFromTheOldAnchor()
    {
        await using var fixture = new Fixture();
        await fixture.SeedAsync();
        var old = fixture.Old.NewBranchUpdates.Single();
        var remote = fixture.Advanced.NewBranchUpdates.Single();
        var before = await fixture.WorkspaceAsync();
        var checkout = await new HistoryCheckoutService(fixture.B, fixture.Restore()).CheckoutAsync(remote.UpdateId,
            [new(fixture.Source, fixture.SourceB)], before, HistoryCheckoutProtectionMode.ProtectCurrentWork);
        Assert.AreEqual(HistoryCheckoutReadiness.WorkingStatePreservationRequired, checkout.CheckoutPlan?.Readiness);
        Assert.AreEqual("device B private progress", File.ReadAllText(fixture.SaveB));

        var capture = await fixture.CaptureAsync(fixture.SourceB, before);
        var normal = fixture.Request(fixture.SourceB, before, capture);
        await Assert.ThrowsExactlyAsync<HistoryCommitConflictException>(() => fixture.B.Commit.CommitAsync(normal));
        await Assert.ThrowsExactlyAsync<HistoryCommitConflictException>(() => fixture.B.Branches.CaptureCurrentStateForBranchAsync(normal, "generic"));
        Assert.HasCount(2, await fixture.B.Repository.ReadAllPacksAsync());

        var plan = await fixture.PlanAsync();
        var stoppedChecks = 0;
        var preservation = HistoryBranchService.CreateWorkingStatePreservation(plan, "local progress", _ =>
        {
            stoppedChecks++;
            return ValueTask.CompletedTask;
        });
        await fixture.B.Commit.ValidateCapturePreflightAsync(fixture.Snapshot(fixture.SourceB), [fixture.Source], preservation, default);
        var committed = await fixture.B.Commit.CommitAsync(fixture.Request(fixture.SourceB, before, capture, preservation));
        Assert.AreEqual(2, stoppedChecks);
        Assert.AreEqual(old.UpdateId, committed.NewBranchUpdates.Single().ParentUpdateIds.Single());
        Assert.AreEqual(old.TargetCheckpointId, committed.NewCheckpoints.Single().ParentCheckpointIds.Single());
        Assert.AreEqual(fixture.Old.NewVersions.Single().VersionId, committed.NewVersions.Single().ParentVersionIds.Single());
        Assert.AreEqual(remote.UpdateId, (await fixture.B.Query.GetBranchTipsAsync(remote.BranchId)).Single().UpdateId);
        var active = (await fixture.WorkspaceAsync()).GetSourceState(fixture.Source);
        Assert.AreEqual(committed.NewBranchUpdates.Single().UpdateId, active.ActiveBranchUpdateId);
        Assert.IsTrue(plan.Directory.Matches(active.ExactDirectory));

        var destination = Path.Combine(fixture.Root, "separate-restore");
        var restored = await fixture.Restore().RestoreVersionAsync(committed.NewVersions.Single().VersionId,
            new(fixture.Source, destination), await fixture.WorkspaceAsync(), HistoryRestoreApplyMode.Clean);
        Assert.IsTrue(restored.Succeeded, restored.Diagnostic);
        CollectionAssert.AreEqual(File.ReadAllBytes(fixture.SaveB), File.ReadAllBytes(Path.Combine(destination, "save.txt")));
        CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(fixture.SourceB, "new.bin")), File.ReadAllBytes(Path.Combine(destination, "new.bin")));
        Assert.AreNotEqual(File.ReadAllText(fixture.SaveA), File.ReadAllText(Path.Combine(destination, "save.txt")));
    }

    [TestMethod]
    [DataRow("workspace")]
    [DataRow("directory")]
    [DataRow("boundary")]
    public async Task ChangeDuringReviewCannotCreateABranchOrRebindTheDirectory(string change)
    {
        await using var fixture = new Fixture();
        await fixture.SeedAsync();
        var plan = await fixture.PlanAsync();
        var preservation = HistoryBranchService.CreateWorkingStatePreservation(plan, "preserved");
        var capture = await fixture.CaptureAsync(fixture.SourceB, plan.Workspace);
        var snapshot = fixture.Snapshot(fixture.SourceB);
        switch (change)
        {
            case "workspace":
                await fixture.B.WorkspaceStore.SaveAsync(plan.Workspace.WithSourceStates([]), plan.Workspace.StateRevision);
                break;
            case "directory":
                Directory.Move(fixture.SourceB, fixture.SourceB + "-original");
                Directory.CreateDirectory(fixture.SourceB);
                File.WriteAllText(fixture.SaveB, "replacement directory");
                await Assert.ThrowsExactlyAsync<HistoryCommitConflictException>(() => fixture.PlanAsync());
                break;
            case "boundary":
                snapshot = new(fixture.Config, [fixture.SourceConfig(fixture.SourceB) with
                {
                    EffectiveSourceBoundary = new(EffectiveBoundaryScopeMode.All, [], EffectiveBoundaryFilterMode.Blacklist, ["ignored/**"], false)
                }]);
                break;
        }
        var current = await fixture.WorkspaceAsync();
        await Assert.ThrowsExactlyAsync<HistoryCommitConflictException>(() => fixture.B.Commit.ValidateCapturePreflightAsync(
            snapshot, [fixture.Source], preservation, default));
        await Assert.ThrowsExactlyAsync<HistoryCommitConflictException>(() => fixture.B.Commit.CommitAsync(
            fixture.Request(fixture.SourceB, plan.Workspace, capture, preservation, snapshot)));
        Assert.IsTrue(HistoryWorkspace.StateEquals(current, await fixture.WorkspaceAsync()));
        Assert.HasCount(2, await fixture.B.Repository.ReadAllPacksAsync());
        var original = change == "directory" ? Path.Combine(fixture.SourceB + "-original", "save.txt") : fixture.SaveB;
        Assert.AreEqual("device B private progress", File.ReadAllText(original));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ThirdTipOrLostStoppedProtectionDuringCommitKeepsTheReviewedWorkspace(bool lostProtection)
    {
        await using var fixture = new Fixture();
        await fixture.SeedAsync();
        await fixture.AddConcurrentTipAsync("second tip");
        var plan = await fixture.PlanAsync();
        Assert.HasCount(2, plan.ObservedTips);
        var capture = await fixture.CaptureAsync(fixture.SourceB, plan.Workspace);
        var participant = new BeforePublication(async () =>
        {
            if (!lostProtection) await fixture.AddConcurrentTipAsync("third tip");
        });
        var preservation = HistoryBranchService.CreateWorkingStatePreservation(plan, "preserved",
            lostProtection ? _ => ValueTask.FromException(new HistoryCommitConflictException("Stopped protection was lost.")) : null);
        await Assert.ThrowsExactlyAsync<HistoryCommitConflictException>(() => fixture.B.Commit.CommitAsync(
            fixture.Request(fixture.SourceB, plan.Workspace, capture with { CommitParticipant = participant }, preservation)));
        Assert.IsTrue(participant.Aborted);
        Assert.IsTrue(HistoryWorkspace.StateEquals(plan.Workspace, await fixture.WorkspaceAsync()));
        Assert.HasCount(lostProtection ? 3 : 4, await fixture.B.Repository.ReadAllPacksAsync());
        Assert.AreEqual("device B private progress", File.ReadAllText(fixture.SaveB));
    }

    private sealed class BeforePublication(Func<Task> prepare) : ICaptureCommitParticipant
    {
        public bool Aborted { get; private set; }
        public Task PrepareCommitAsync(PackId pack, HistoryTransactionId transaction, CancellationToken token) => prepare();
        public Task HistoryCommittedAsync(CancellationToken token) => throw new InvalidOperationException("Publication should have been blocked.");
        public Task CompleteCommitAsync(CancellationToken token) => Task.CompletedTask;
        public Task AbortCommitAsync(CancellationToken token) { Aborted = true; return Task.CompletedTask; }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "FolderRewindPreservation", Guid.NewGuid().ToString("N"));
        internal HistoryConfigId Config { get; } = new(Guid.NewGuid().ToString("N"));
        internal SourceId Source { get; } = SourceId.New();
        private string SourceA => Path.Combine(Root, "a", "world");
        internal string SourceB => Path.Combine(Root, "b", "world");
        internal string SaveA => Path.Combine(SourceA, "save.txt");
        internal string SaveB => Path.Combine(SourceB, "save.txt");
        private HistoryRuntime A { get; }
        internal HistoryRuntime B { get; }
        internal HistoryCommitBatch Old { get; private set; } = null!;
        internal HistoryCommitBatch Advanced { get; private set; } = null!;
        private readonly SevenZipArchiveProcessBackend _archive;

        internal Fixture()
        {
            var executable = SevenZipExecutableLocator.Resolve(Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_7Z"));
            Assert.IsNotNull(executable, "Run preservation with a real 7-Zip executable.");
            _archive = new(() => executable, () => null, false, ".restore-marker");
            A = new(new FileHistoryRepository(Config, new(Path.Combine(Root, "a", "repository"))));
            B = new(new FileHistoryRepository(Config, new(Path.Combine(Root, "b", "repository"))));
        }

        internal async Task SeedAsync()
        {
            Directory.CreateDirectory(SourceA);
            Directory.CreateDirectory(SourceB);
            await A.InitializeAsync();
            await B.InitializeAsync();
            var empty = new HistoryWorkspace(Config, 0, []);
            await B.WorkspaceStore.SaveAsync(empty, HistoryWorkspaceStore.MissingRevision);
            File.WriteAllText(SaveA, "shared checkpoint");
            Old = await A.Commit.CommitAsync(Request(SourceA, null, await CaptureAsync(SourceA, null)));
            await ImportAsync(Old);
            var checkout = await new HistoryCheckoutService(B, Restore()).CheckoutAsync(Old.NewBranchUpdates.Single().UpdateId,
                [new(Source, SourceB)], empty, HistoryCheckoutProtectionMode.DiscardCurrentChanges);
            Assert.IsTrue(checkout.Succeeded, checkout.Diagnostic);
            Assert.AreEqual("shared checkpoint", File.ReadAllText(SaveB));
            var localDirectory = (await WorkspaceAsync()).GetSourceState(Source).ExactDirectory;
            Assert.IsNotNull(localDirectory);
            Assert.IsTrue(localDirectory.Matches(WorkspaceSourceDirectory.TryRead(SourceB)));
            Assert.IsFalse(localDirectory.Matches(WorkspaceSourceDirectory.TryRead(SourceA)));
            File.WriteAllText(SaveA, "remote device A progress");
            Advanced = await A.Commit.CommitAsync(Request(SourceA, Old.UpdatedWorkspace, await CaptureAsync(SourceA, Old.UpdatedWorkspace)));
            await ImportAsync(Advanced);
            File.WriteAllText(SaveB, "device B private progress");
            File.WriteAllBytes(Path.Combine(SourceB, "new.bin"), [1, 4, 7, 255]);
        }

        private async Task ImportAsync(HistoryCommitBatch batch)
        {
            var encoded = new HistoryPackCodec().Encode(batch.Pack);
            await B.Repository.ImportAsync([encoded]);
            var replica = batch.UpdatedLocalReplicaCatalog!.Entries.Single(entry => entry.RepresentationId == batch.NewRepresentations.Single().RepresentationId);
            var destination = Path.Combine(Root, "b", "downloaded", replica.RepresentationId.ToString(), Path.GetFileName(replica.Locator.AbsolutePath!));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(replica.Locator.AbsolutePath!, destination);
            var catalog = (await B.LocalReplicaCatalogStore.LoadAsync()).Value;
            var revision = catalog?.CatalogRevision ?? LocalReplicaCatalogStore.MissingRevision;
            await B.LocalReplicaCatalogStore.SaveAsync(new(Config, revision + 1,
                (catalog?.Entries ?? []).Add(replica with { Locator = LocalReplicaLocator.ControlledAbsolute(destination) })), revision);
            await B.EnsureIndexCurrentAsync();
        }

        internal async Task AddConcurrentTipAsync(string name)
        {
            var anchor = Old.NewBranchUpdates.Single();
            var now = anchor.CreatedAtUtc.AddHours(-1);
            var codec = new HistoryPackCodec();
            await B.Repository.CommitAsync(new(PackId.New(), HistoryTransactionId.New(), now, [codec.CreateObject(new BranchUpdate(
                BranchUpdateId.New(), anchor.BranchId, [anchor.UpdateId], name, anchor.TargetCheckpointId, false, now,
                BranchUpdateReason.Renamed, Source))]));
        }

        internal async Task<HistoryWorkspace> WorkspaceAsync() => (await B.WorkspaceStore.LoadAsync()).Value!;
        internal async Task<HistoryWorkingStatePreservationPlan> PlanAsync()
            => (await B.Branches.PlanWorkingStatePreservationAsync(SourceConfig(SourceB), default))!;
        internal HistoryConfigSourceSnapshot SourceConfig(string path) => new(Source, new("World", path));
        internal HistoryConfigSnapshot Snapshot(string path) => new(Config, [SourceConfig(path)]);

        internal async Task<SourceCaptureResult> CaptureAsync(string directory, HistoryWorkspace? workspace)
        {
            var state = await MergeTreeManifest.ReadAsync(directory, _ => true, default);
            var id = RepresentationId.New();
            var template = new SourceVersion(VersionId.New(), Config, Source, [], DateTimeOffset.UtcNow, null,
                CaptureScope.FullSource, CaptureOutcome.Captured, [], SourceConfig(directory).Descriptor,
                state.Digest, HistoryProvenance.Native("test"), EffectiveSourceBoundarySnapshot.All);
            var payload = await _archive.CreateFullAsync(template, directory, id, Path.Combine(Root, "archives", id.ToString()), default);
            var bytes = await File.ReadAllBytesAsync(payload.PayloadPath);
            return new(Source, SourceCaptureOutcome.Captured, CaptureScope.FullSource, state.Digest, null,
                new(id, RepresentationKind.CoreFull, payload.Format, [], MaterializationFidelity.Exact, state.Digest, state.Digest, payload.Metadata),
                new(LocalReplicaId.New(), id, LocalReplicaLocator.ControlledAbsolute(payload.PayloadPath), CapturePayloadState.VerifiedFinal, DateTimeOffset.UtcNow),
                new(payload.PayloadPath, CapturePayloadState.VerifiedFinal, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))),
                workspace?.StateRevision ?? HistoryWorkspaceStore.MissingRevision, workspace?.GetSourceState(Source).BaseVersionId, null, [])
                { CapturedDirectory = WorkspaceSourceDirectory.TryRead(directory) };
        }

        internal HistoryCommitRequest Request(string path, HistoryWorkspace? workspace, SourceCaptureResult capture,
            HistoryWorkingStatePreservation? preservation = null, HistoryConfigSnapshot? snapshot = null)
        {
            var now = DateTimeOffset.UtcNow;
            return new(snapshot ?? Snapshot(path), new(RunId.New(), now, now, BackupInvocationKind.Manual, HistoryProvenance.Native("test")),
                workspace, [capture], preservation?.Branch) { WorkingStatePreservation = preservation };
        }

        internal HistoryRestoreService Restore() => new(B, new([new CoreArchiveRepresentationHandler(_archive)]),
            async token => new RepresentationEnvironment((await B.LocalReplicaCatalogStore.LoadAsync(token)).Value!.Entries, [], []),
            new FileSystemHistoryRestoreMutationBackend()) { UseTargetVolumeWorkspaces = true, AllowDirectorySwap = true };

        public async ValueTask DisposeAsync()
        {
            await B.DrainRestoreCleanupAsync();
            await B.DisposeAsync();
            await A.DisposeAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}
