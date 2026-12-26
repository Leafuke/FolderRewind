using FolderRewind.History.Capture;
using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class ArchiveCaptureEvidenceTests
{
    [TestMethod]
    public void PlanMembershipAndPhysicalSizeAreIndependent()
    {
        var plan = new Dictionary<string, SourceCaptureFileState> { ["poi/r.0.0.mca"] = new(491520, DateTime.UnixEpoch) };
        const string listing = "Solid = +\n----------\nPath = poi/r.0.0.mca\nSize = 491659\nFolder = -\nBlock = 0\n";
        Assert.IsTrue(SevenZipArchiveListingParser.TryParse(listing, out var files, out var directories, out _, out var solid));
        var archive = new ArchiveSafeListing(files, directories) { IsSolid = solid };
        Assert.IsTrue(archive.IsSolid);
        Assert.AreEqual(0, archive.Files.Values.Single().SolidBlock);
        Assert.IsTrue(ArchiveCaptureEvidence.TryMatch(archive, plan, [], null, out var evidence, out _));
        CollectionAssert.AreEqual(new[] { "poi/r.0.0.mca" }, evidence!.SizeDrift.ToArray());
        Assert.AreEqual(491659L, evidence.Files.Single().Value.Size);
        Assert.IsFalse(ArchiveLogicalStateVerifier.Matches(plan.ToDictionary(p => p.Key, p => p.Value.Size), files));
        Assert.IsFalse(ArchiveCaptureEvidence.TryMatch(archive with { Directories = ["outside"] },
            plan, [], null, out _, out _));
        Assert.IsFalse(ArchiveCaptureEvidence.TryMatch(archive, plan, ["missing-empty"], null, out _, out _));
        Assert.IsFalse(ArchiveCaptureEvidence.TryMatch(archive, new Dictionary<string, SourceCaptureFileState>
        {
            ["another-file"] = plan.Values.Single()
        }, [], null, out _, out _));
    }
}
