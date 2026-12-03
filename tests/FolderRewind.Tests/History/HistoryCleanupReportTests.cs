using FolderRewind.History.Retention;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryCleanupReportTests
{
    [TestMethod]
    public void LegacyJobAndReportWithoutGroupProtectionFieldsRemainReadable()
    {
        var root = Path.Combine(Path.GetTempPath(), "retention-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var jobs = new HistoryMaintenanceJobStore("test", root);
            var initial = jobs.Request("before-upgrade", DateTimeOffset.UtcNow);
            var path = Path.Combine(root, "maintenance-job.json");
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.IsTrue(json.Remove("GroupFaults"));
            File.WriteAllText(path, json.ToJsonString());
            Assert.AreEqual(initial.JobId, jobs.Read().JobId);
            Assert.IsEmpty(jobs.Read().GroupFaults);
            File.WriteAllText(Path.Combine(root, "retention-report.json"),
                """{"Status":"Completed","Sources":[{"SourceId":"old","After":1,"ReclaimedBytes":91}]}""");
            var row = new HistoryCleanupReportStore(root).Read()!.Sources.Single();
            Assert.IsEmpty(row.ProtectionReasons);
            Assert.AreEqual(91L, row.ReclaimedBytes);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow("Completed", false)]
    [DataRow("NoWork", false)]
    [DataRow("Incomplete", true)]
    [DataRow("Partial", true)]
    [DataRow("Canceled", true)]
    [DataRow("Interrupted", true)]
    public void CleanupStatusDeterminesPostCommitWarning(string status, bool warning)
        => Assert.AreEqual(warning, new HistoryCleanupReport { Status = status }.HasWarnings);

    [TestMethod]
    public void CompletedCleanupStillWarnsWhenReportOrSourceHasFailures()
    {
        var report = new HistoryCleanupReport { Status = "Completed" };
        report.Issues.Add(new("ReportWriteFailed", "disk unavailable"));
        Assert.IsTrue(report.HasWarnings);
        report.Issues.Clear();
        report.Sources.Add(new() { Status = "Completed", Issues = [new("AssessmentFailed")] });
        Assert.IsTrue(report.HasWarnings);
    }

    [TestMethod]
    public void AccountingReportRecoversInterruptedRunAndSurvivesCorruptProjection()
    {
        var root = Path.Combine(Path.GetTempPath(), "cleanup-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new HistoryCleanupReportStore(root);
            store.Save(new() { Status = "Running", NativeCollectionIds = ["durable-receipt"],
                Sources = [new() { ReclaimedBytes = 123, NativeDeletedObjects = 1 }] });
            File.WriteAllText(Path.Combine(root, "retention-report.json"), "{");
            var recovered = new HistoryCleanupReportStore(root).Read();
            Assert.IsNotNull(recovered); Assert.AreEqual("Interrupted", recovered.Status);
            Assert.AreEqual(123L, recovered.Sources.Single().ReclaimedBytes);
            CollectionAssert.AreEqual(new[] { "durable-receipt" }, recovered.NativeCollectionIds);
            store.Save(new() { Trigger = "Automatic", Status = "NoWork" });
            Assert.AreEqual(123L, store.Read()!.Sources.Single().ReclaimedBytes);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public void CorruptDisplayReportDoesNotPreventNewCleanupReport()
    {
        var root = Path.Combine(Path.GetTempPath(), "cleanup-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "retention-report.json"), "{");
            var store = new HistoryCleanupReportStore(root);
            Assert.IsNull(store.Read()); store.Save(new() { Status = "Completed" });
            Assert.AreEqual("Completed", store.Read()!.Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public void MalformedDisplayShapeIsIgnored()
    {
        var root = Path.Combine(Path.GetTempPath(), "cleanup-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "retention-report.json"), "{\"Sources\":null}");
            Assert.IsNull(new HistoryCleanupReportStore(root).Read());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
