using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Interop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FolderRewind.Tests.KnotLink;

[TestClass]
public sealed class MinecraftBackupCatalogTests
{
    [TestMethod]
    public void KeepsTheOriginalCommentAndStableReferenceSeparateFromTheFilename()
    {
        var version = Version(" edited & \u6CE8\u91CA ");
        var row = MinecraftBackupCatalog.CreateEntry(version);
        var decoded = MinecraftWire.Parse(MinecraftWire.Encode(row));

        Assert.AreEqual(version.VersionId.Value.ToString("D"), decoded.Required("backupRef"));
        Assert.AreEqual("archive.7z", decoded.Required("label"));
        Assert.AreEqual(version.Comment, decoded.Required("comment"));
        Assert.AreEqual(version.CreatedAtUtc.ToString("O"), decoded.Required("createdAt"));
        Assert.AreEqual("", MinecraftBackupCatalog.CreateEntry(version with { Comment = "" })["comment"]!.GetValue<string>());
    }

    [TestMethod]
    public void OmitsAnOversizedCommentWithoutLosingTheBackup()
    {
        var version = Version(new string('&', MinecraftBackupCatalog.PageBudget));
        var row = MinecraftBackupCatalog.CreateEntry(version);
        Assert.IsFalse(row.ContainsKey("comment"));
        Assert.AreEqual(version.VersionId.Value.ToString("D"), row.Required("backupRef"));
        Assert.AreEqual("archive.7z", row.Required("label"));
        MinecraftWire.Encode(row, MinecraftBackupCatalog.PageBudget);
    }

    private static TimelineEntrySummary Version(string comment) => new(
        new VersionId(Guid.NewGuid()), null, new SourceId(Guid.NewGuid()),
        new DateTimeOffset(2026, 12, 1, 5, 34, 14, TimeSpan.Zero),
        "Display name", "archive.7z", "archive.7z", comment,
        false, false, false, CaptureScope.FullSource, HistoryPresentationReadiness.Ready,
        MaterializationFidelity.Exact, [], [], [], null, 0);
}
