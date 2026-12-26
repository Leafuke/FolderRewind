using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using System.Text.Json;

namespace FolderRewind.Tests;

[TestClass]
public sealed class SemanticMergePlanDataTests
{
    [TestMethod]
    public async Task FileOverrideRestoresPartialDecisionsAcrossPagesAndReimports()
    {
        using var fixture = new PlanFixture();
        const string path = "notes.md";
        var tree = MergeTreeManifest.Create(new Dictionary<string, MergeFileValue> { [path] = new(path, "input", 5) });
        using var writer = fixture.Writer(tree: tree);
        var text = new LocalizedText(path, new Dictionary<string, string>());
        var state = JsonSerializer.SerializeToElement(new { });
        await writer.AddGroupAsync(new("file", text, state), default);
        await writer.ClaimPathsAsync("file", [path], [path], default);
        var sides = Enum.GetValues<MergeInputSide>().Select(side => new MergePreviewSource(side, path)).ToArray();
        foreach (var page in Enumerable.Range(0, 501).Chunk(500))
        {
            var units = page.Select(i => new MergeSubject("unit-" + i, "file", "input-" + i, text, text,
                [MergeDecisionKind.Ours, MergeDecisionKind.Theirs, MergeDecisionKind.Base], false, state)
            {
                Presentation = new("text-diff/v2", 2, sides, path, JsonSerializer.SerializeToElement(new
                {
                    mode = "line", unitKind = "line", unitOrder = i, truncated = false, formatConflict = false,
                    conflicts = new[] { new { baseStart = i + 1, baseCount = 1 } }
                }))
            }).ToArray();
            await writer.AddSubjectsAsync(units, default);
        }
        await writer.CompleteAsync();
        var store = fixture.Store;
        var session = store.Update(fixture.LastSession!, MergeSessionState.Resolving);
        var first = store.ConflictPage(session).First().Conflict;
        var source = first.Subject.SourceId;
        var choice = new MergeResolution(session.Plan.Revision, first.Id, first.InputSignature, MergeResolutionChoice.Base);
        session = store.Resolve(session, choice);
        Assert.AreEqual(500, store.ConflictCounts(session).Unresolved);
        var files = store.QueryFileReview(session, path, "Unresolved", 0, 1);
        Assert.AreEqual(1, files.Matching);
        Assert.AreEqual(500, files.Unresolved);
        var file = files.Rows.Single();
        Assert.AreEqual(new MergeFileReviewCount(501, 1, false), file.File);
        Assert.AreEqual(file.Conflict.Id, store.NextFileReview(session, path, file.Conflict.Id));
        var ordered = store.FileUnitsFor(session, file.Conflict);
        CollectionAssert.AreEqual(Enumerable.Range(0, 501).ToArray(), ordered.Select(x =>
            x.Conflict.SemanticSubject!.Presentation!.Data.GetProperty("unitOrder").GetInt32()).ToArray());
        Assert.IsEmpty(store.QueryFileReview(session, path, "All", 1, 1).Rows);
        async Task<MergeFileValue> OwnedFile(string value)
        {
            var directory = Directory.CreateDirectory(Path.Combine(store.SessionDirectory(session.Id), Guid.NewGuid().ToString("N"))).FullName;
            await File.WriteAllTextAsync(Path.Combine(directory, "content"), value);
            return (await MergeTreeManifest.ReadAsync(directory, _ => true, default)).Files["content"];
        }
        session = store.SetGroupFile(session, first, await OwnedFile("first import"));
        Assert.AreEqual(MergeSessionState.Ready, session.State);
        var last = await OwnedFile("second import");
        session = store.SetGroupFile(session, first, last);
        var reopened = store.Load(session.Id);
        Assert.AreEqual(last, store.GetGroupManual(reopened, source, "file"));
        Assert.AreEqual(1, store.ReviewDecisions(reopened).OtherDecisions);
        Assert.AreEqual(new MergeFileReviewCount(501, 501, true),store.QueryFileReview(reopened,path,"Resolved",0,1).Rows.Single().File);
        Assert.IsNull(store.NextFileReview(reopened,path,null));
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Resolve(reopened, choice));
        session = store.ClearGroupFile(reopened, first);
        Assert.IsNull(store.GetGroupManual(session, source, "file"));
        Assert.AreEqual(new MergeFileReviewCount(501,1,false),store.QueryFileReview(session,path,"Unresolved",0,1).Rows.Single().File);
        Assert.AreEqual(choice, store.GetConflict(session, first.Id).Resolution);
        Assert.AreEqual(500, store.ConflictCounts(session).Unresolved);
        Assert.AreEqual(MergeSessionState.Resolving, session.State);
        Assert.Throws<InvalidOperationException>(() => store.ClearGroupFile(reopened, first));
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, false)]
    public async Task TextUnitPlanRejectsExtraOutputOrMissingFirstUnit(int order, bool extraPath)
    {
        using var fixture = new PlanFixture();
        const string path = "notes.md";
        var tree = MergeTreeManifest.Create(new Dictionary<string, MergeFileValue> { [path] = new(path, "input", 5) });
        using var writer = fixture.Writer(tree: tree);
        var title = new LocalizedText(path, new Dictionary<string, string>());
        var state = JsonSerializer.SerializeToElement(new { });
        await writer.AddGroupAsync(new("file", title, state), default);
        await writer.ClaimPathsAsync("file", [path], extraPath ? [path, "other.txt"] : [path], default);
        var sides = Enum.GetValues<MergeInputSide>().Select(side => new MergePreviewSource(side, path)).ToArray();
        await writer.AddSubjectsAsync([new MergeSubject("unit", "file", "identity", title, title, [], true, state)
        {
            Presentation = new("text-diff/v2", 2, sides, path, JsonSerializer.SerializeToElement(new
            {
                mode = "line", unitKind = "automatic", unitOrder = order, truncated = false, formatConflict = false,
                conflicts = Array.Empty<object>()
            }))
        }], default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => writer.CompleteAsync());
    }

    [TestMethod]
    [DataRow("own", "own", true)]
    [DataRow("other", "own", false)]
    [DataRow("own", "other", false)]
    public async Task EvenUnknownRenderersAreConfinedToTheDeclaringGroup(string sourcePath, string outputPath, bool allowed)
    {
        using var fixture = new PlanFixture();
        var tree = MergeTreeManifest.Create(new[] { "own", "other" }.ToDictionary(path => path, path => new MergeFileValue(path, "digest", 1L)));
        using var writer = fixture.Writer(tree: tree);
        var text = new LocalizedText("file", new Dictionary<string, string>());
        var state = JsonSerializer.SerializeToElement(new { });
        foreach (var path in new[] { "own", "other" })
        {
            await writer.AddGroupAsync(new(path, text, state), default);
            await writer.ClaimPathsAsync(path, [path], [path], default);
        }
        await writer.AddSubjectsAsync([new MergeSubject("file", "own", "id", text, text, [], true, state)
            { Presentation = new("future-renderer", 7, [new(MergeInputSide.Ours, sourcePath)], outputPath, state) }], default);
        if (allowed) Assert.HasCount(2, await writer.CompleteAsync());
        else await Assert.ThrowsExactlyAsync<InvalidDataException>(() => writer.CompleteAsync());
    }

    [TestMethod]
    [DataRow(true, false, false, false)]
    [DataRow(true, true, false, true)]
    [DataRow(false, false, true, false)]
    [DataRow(false, false, false, true)]
    public void ManualImportAndPersistedDecisionUseTheSameEligibility(bool automatic, bool canOverride, bool blocked, bool allowed)
    {
        var text = new FolderRewind.Plugin.Abstractions.LocalizedText("subject", new Dictionary<string, string>());
        var subject = new FolderRewind.Plugin.Abstractions.MergeSubject("s", "g", "input", text, text,
            [FolderRewind.Plugin.Abstractions.MergeDecisionKind.Manual], automatic, System.Text.Json.JsonSerializer.SerializeToElement(new { }))
            { CanOverrideAutomatic = canOverride, IsBlocked = blocked };
        var tree = MergeTreeManifest.Empty;
        var conflict = new MergeConflict("c", new(SourceId.New(), []), MergeConflictKind.ModifyModify, "input", tree.Files, tree.Files, tree.Files)
            { SemanticSubject = subject };
        Assert.AreEqual(allowed, conflict.CanImportFile);
        Assert.AreEqual(allowed, MergeSessionStore.SemanticChoiceAllowed(subject, MergeResolutionChoice.Manual));
        Assert.IsFalse((conflict with { SemanticSubject = subject with { AllowedDecisions = [] } }).CanImportFile);
    }

    [TestMethod]
    public async Task AutomaticOverridesPersistResetToDefaultAndCannotChangeLockedSubjects()
    {
        using var fixture = new PlanFixture(); using var writer = fixture.Writer();
        var text = new FolderRewind.Plugin.Abstractions.LocalizedText("item", new Dictionary<string, string>());
        var state = System.Text.Json.JsonSerializer.SerializeToElement(new { });
        await writer.AddGroupAsync(new("group", text, state), default);
        await writer.AddSubjectsAsync([
            new("editable", "group", "one", text, text, [FolderRewind.Plugin.Abstractions.MergeDecisionKind.Ours, FolderRewind.Plugin.Abstractions.MergeDecisionKind.Theirs], true, state)
            { CanOverrideAutomatic = true, SpatialLocations = [new(".", "layer", new(-16, -16, 0, 0))] },
            new("locked", "group", "two", text, text, [], true, state)
            { SpatialLocations = [new(".", "layer", new(0, 0, 16, 16))] }
        ], default);
        var session = fixture.Store.Update(fixture.LastSession!, MergeSessionState.Ready);
        var initial = fixture.Store.QuerySemanticChanges(session, "", "Automatic", 0, 100);
        Assert.HasCount(2, initial.Rows);
        Assert.AreEqual(0, fixture.Store.ReviewDecisions(session).MapDecisions);
        var editable = initial.Rows.Single(r => r.Conflict.SemanticSubject!.CanOverrideAutomatic).Conflict;
        var locked = initial.Rows.Single(r => !r.Conflict.SemanticSubject!.CanOverrideAutomatic).Conflict;
        session = fixture.Store.ResolveBatch(session, [new(session.Plan.Revision, editable.Id, editable.InputSignature, MergeResolutionChoice.Theirs)]);
        var reopened = fixture.Store.Load(session.Id);
        Assert.AreEqual(MergeResolutionChoice.Theirs, fixture.Store.GetConflict(reopened, editable.Id).Resolution!.Choice);
        Assert.HasCount(1, fixture.Store.QuerySemanticChanges(reopened, "", "Resolved", 0, 100).Rows);
        Assert.AreEqual(1, fixture.Store.ReviewDecisions(reopened).MapDecisions);
        Assert.AreEqual(0, fixture.Store.ReviewDecisions(reopened).OtherDecisions);
        Assert.HasCount(1, fixture.Store.SpatialChanges(reopened, ".", "layer", new(-16, -16, 0, 0), 0, 100));
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Store.ResolveBatch(reopened, [
            new(reopened.Plan.Revision, editable.Id, editable.InputSignature, MergeResolutionChoice.Ours),
            new(reopened.Plan.Revision, locked.Id, locked.InputSignature, MergeResolutionChoice.Theirs)]));
        Assert.AreEqual(MergeResolutionChoice.Theirs, fixture.Store.GetConflict(reopened, editable.Id).Resolution!.Choice);
        session = fixture.Store.SetResolutions(reopened, new Dictionary<string, MergeResolution?> { [editable.Id] = null });
        Assert.AreEqual(MergeSessionState.Ready, session.State);
        Assert.AreEqual(MergeResolutionChoice.Automatic, fixture.Store.GetConflict(session, editable.Id).Resolution!.Choice);
        Assert.HasCount(2, fixture.Store.QuerySemanticChanges(session, "", "Automatic", 0, 100).Rows);
    }

    [TestMethod]
    public async Task AnalysisReadbackRequiresClosedOwnedDataAndExpiresWithInvocation()
    {
        using var fixture = new PlanFixture();
        using var cancellation = new CancellationTokenSource();
        var writer = fixture.Writer(cancellation.Token);
        using var other = fixture.Writer();
        try
        {
            await using (var output = await writer.OpenDataWriteAsync("index", default))
            {
                Assert.IsFalse(output.CanRead);
                Assert.ThrowsExactly<NotSupportedException>(() => output.ReadByte());
                await output.WriteAsync(new byte[] { 1, 2, 3 });
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => writer.OpenDataReadAsync("index", default).AsTask());
            }
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => other.OpenDataReadAsync("index", default).AsTask());
            await using (var excessive = await other.OpenDataWriteAsync("budget", default))
            {
                excessive.Position = FolderRewind.Plugin.Abstractions.MergeLimits.Default.MaximumPlanBytes;
                Assert.ThrowsExactly<IOException>(() => excessive.WriteByte(1));
            }
            var input = await writer.OpenDataReadAsync("index", default);
            Assert.IsFalse(input.CanWrite); Assert.AreEqual(1, input.ReadByte());
            cancellation.Cancel();
            Assert.ThrowsExactly<OperationCanceledException>(() => input.ReadByte());
            writer.Dispose();
            Assert.ThrowsExactly<ObjectDisposedException>(() => input.ReadByte());
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => writer.OpenDataReadAsync("index", default).AsTask());
        }
        finally { writer.Dispose(); }
    }

    [TestMethod]
    public async Task SameLengthIndexMutationIsRejectedBeforeReadbackAndPublication()
    {
        using var fixture = new PlanFixture();
        using var writer = fixture.Writer();
        await using (var output = await writer.OpenDataWriteAsync("index", default)) await output.WriteAsync(new byte[] { 1, 2, 3 });
        await using (var input = await writer.OpenDataReadAsync("index", default)) Assert.AreEqual(1, input.ReadByte());
        var data = Directory.GetFiles(fixture.Store.SessionDirectory(fixture.LastSession!.Id), "*", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(data, [3, 2, 1]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => writer.OpenDataReadAsync("index", default).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => writer.CompleteAsync());
    }

    private sealed class PlanFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "FolderRewindMergePlanTests", Guid.NewGuid().ToString("N"));
        internal MergeSessionStore Store { get; }
        internal MergeSession? LastSession { get; private set; }
        internal PlanFixture() => Store = new(_root);
        internal SemanticMergePlanWriter Writer(CancellationToken token = default, MergeTreeManifest? tree = null)
        {
            var source = SourceId.New(); var version = VersionId.New(); var checkpoint = CheckpointId.New();
            var config = new HistoryConfigId("merge-plan-test");
            var ours = new BranchUpdate(BranchUpdateId.New(), BranchId.New(), [], "ours", checkpoint, false, DateTimeOffset.UtcNow, BranchUpdateReason.Created, sourceId: source);
            var theirs = new BranchUpdate(BranchUpdateId.New(), BranchId.New(), [], "theirs", checkpoint, false, DateTimeOffset.UtcNow, BranchUpdateReason.Created, sourceId: source);
            var identity = new CheckpointSource(source, new("world", "world"), version, CheckpointSourceDisposition.Captured);
            var plan = new HistoryMergePlan(Guid.NewGuid(), HistoryMergeMode.ThreeWay, ours, theirs, checkpoint,
                new HistoryWorkspace(config, 0, Array.Empty<WorkspaceSourceBaseline>()), "config", [],
                [new(source, identity, identity, identity, HistoryMergeSourceAction.MergeFiles, null)]);
            LastSession = Store.Create(plan, [version]);
            tree ??= MergeTreeManifest.Empty;
            return new(Store, LastSession, source, tree, tree, tree, _ => true, token);
        }
        public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }
}
