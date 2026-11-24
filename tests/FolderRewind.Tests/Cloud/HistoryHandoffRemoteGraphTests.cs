using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System.Collections.Immutable;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryHandoffRemoteGraphTests
{
    [TestMethod]
    public void CausalSuccessorsWinOverClocksAndKeepParallelHandoffsVisible()
    {
        var history = new Fixture();
        var parent = history.Add(null, DateTimeOffset.UnixEpoch.AddDays(4));
        var a = history.Add(parent, DateTimeOffset.UnixEpoch.AddDays(2));
        var b = history.Add(parent, DateTimeOffset.UnixEpoch.AddDays(1));
        var graph = history.Project();
        var repeat = a with { ReceiptId = Guid.NewGuid(), PublishedAtUtc = DateTimeOffset.UtcNow };
        var latest = graph.Latest([Resolve(graph, parent), Resolve(graph, a), Resolve(graph, repeat), Resolve(graph, b)], default);

        CollectionAssert.AreEquivalent(new[] { a.BranchUpdateId, b.BranchUpdateId }, latest.Select(item => item.Receipt.BranchUpdateId).ToArray());
        Assert.IsTrue(latest.All(item => item.CurrentTips.Length == 2 && !item.IsCurrent));
        CollectionAssert.AreEqual(latest[0].CurrentTips.ToArray(), latest[1].CurrentTips.ToArray());
    }

    [TestMethod]
    public void NewOrdinaryTipAndThirdTipInvalidateApplyButLeaveVerifiedOldBytesExportable()
    {
        var history = new Fixture();
        var original = history.Add();
        var initial = Resolve(history.Project(), original);
        Assert.IsTrue(initial.IsCurrent);

        history.Add(original);
        var moved = history.Project();
        var old = Resolve(moved, original);
        Assert.AreEqual(original.ReceiptId, moved.Latest([old], default).Single().Receipt.ReceiptId);
        Assert.IsFalse(old.IsCurrent);
        Assert.IsFalse(initial.Matches(old, compareTips: true));
        Assert.IsTrue(initial.Matches(old, compareTips: false));

        history.Add(original);
        var two = Resolve(history.Project(), original);
        Assert.HasCount(2, two.CurrentTips);
        history.Add(original);
        var three = Resolve(history.Project(), original);
        Assert.HasCount(3, three.CurrentTips);
        Assert.IsFalse(two.Matches(three, compareTips: true));
        Assert.IsTrue(two.Matches(three, compareTips: false));
    }

    [TestMethod]
    public void AReceiptMustNameTheExactRepresentationAndKeepItsCanonicalBytes()
    {
        var history = new Fixture();
        var receipt = history.Add();
        var partial = history.AddPartialRepresentation(receipt);
        var graph = history.Project();
        var actual = Resolve(graph, receipt);
        Assert.IsTrue(actual.IsCurrent);
        Assert.IsNull(graph.Resolve(receipt with { RepresentationId = partial }, "partial", default));
        Assert.IsNull(graph.Resolve(receipt with { SourceId = SourceId.New() }, "another source", default));
        Assert.IsNull(graph.Resolve(receipt with { CheckpointId = CheckpointId.New() }, "another checkpoint", default));

        var changed = Resolve(graph, receipt with { DeviceAlias = "Changed receipt bytes" });
        Assert.AreEqual(actual.HistorySha256, changed.HistorySha256);
        Assert.IsFalse(actual.Matches(changed, compareTips: false));
    }

    private static HistoryHandoffCandidate Resolve(HistoryHandoffRemoteGraph graph, HistoryHandoffReceipt receipt)
    {
        var result = graph.Resolve(receipt, HistoryPackCodec.ComputeSha256(HistoryHandoffReceiptCodec.Encode(receipt)), default);
        Assert.IsNotNull(result);
        return result;
    }

    private sealed class Fixture
    {
        private readonly HistoryConfigId _config = new(Guid.NewGuid().ToString("N"));
        private readonly SourceId _source = SourceId.New();
        private readonly BranchId _branch = BranchId.New();
        private readonly Guid _device = Guid.NewGuid();
        private readonly HistoryPackCodec _codec = new();
        private readonly List<object> _facts = [];

        internal HistoryHandoffReceipt Add(HistoryHandoffReceipt? prior = null, DateTimeOffset? time = null)
        {
            var now = time ?? DateTimeOffset.UtcNow;
            var version = VersionId.New();
            var representation = RepresentationId.New();
            var checkpoint = CheckpointId.New();
            var update = BranchUpdateId.New();
            var descriptor = new SourceDescriptorSnapshot("World", @"C:\fixture\world");
            var provenance = HistoryProvenance.Native("test");
            _facts.Add(new SourceVersion(version, _config, _source, prior is null ? [] : [prior.VersionId], now, null,
                CaptureScope.FullSource, CaptureOutcome.Captured, [], descriptor, "tree", provenance));
            _facts.Add(new VersionRepresentation(representation, version, RepresentationKind.CoreFull, "7z",
                [], MaterializationFidelity.Exact, "tree", "layout", new Dictionary<string, string>()));
            _facts.Add(new SourceCheckpoint(checkpoint, _config, now, null, provenance,
                [new(_source, descriptor, version, CheckpointSourceDisposition.Captured)], prior is null ? [] : [prior.CheckpointId],
                CheckpointCreationKind.Capture));
            _facts.Add(new BranchUpdate(update, _branch, prior is null ? [] : [prior.BranchUpdateId], "main", checkpoint, false, now,
                prior is null ? BranchUpdateReason.Created : BranchUpdateReason.Backup, _source));
            return new(1, Guid.NewGuid(), _config, _source, _branch, update, checkpoint, version, representation, _device, null, now,
                ImmutableSortedDictionary<string, string>.Empty);
        }

        internal RepresentationId AddPartialRepresentation(HistoryHandoffReceipt receipt)
        {
            var id = RepresentationId.New();
            _facts.Add(new VersionRepresentation(id, receipt.VersionId, RepresentationKind.CoreFull, "7z",
                [], MaterializationFidelity.Partial, "tree", "layout", new Dictionary<string, string>()));
            return id;
        }

        internal HistoryHandoffRemoteGraph Project()
        {
            var pack = new HistoryCommitPack(PackId.New(), HistoryTransactionId.New(), DateTimeOffset.UtcNow, _facts.Select(item => _codec.CreateObject(item)));
            return new(_config, [_codec.Decode(_codec.Encode(pack))], default);
        }
    }
}
