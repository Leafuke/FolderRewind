using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using System.Text;

namespace FolderRewind.Tests;

[TestClass]
public sealed class ProjectSettingsSnapshotTests
{
    private static readonly HistoryConfigId Project = new(Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Observed = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void PortableSettingsAreCanonicalAndRejectExtraFieldsOrAnUnexpectedIdentity()
    {
        var id = Guid.NewGuid().ToString("N");
        var content = new ProjectSettingsContent("World archive", new("folderrewind.core", "default"),
            new(false, [new("backups/**/*.tmp", PathFilterTarget.File)]),
            [new(SourceId.New(), "Overworld", new(true, ["world/data/**"]))]);
        var snapshot = ProjectSettingsSnapshotCodec.Create(Project, id, Observed, [], content);
        var bytes = ProjectSettingsSnapshotCodec.Encode(snapshot);
        var read = ProjectSettingsSnapshotCodec.Decode(bytes, Project, id);
        Assert.AreEqual(snapshot.ContentSha256, read.ContentSha256);
        CollectionAssert.AreEqual(bytes, ProjectSettingsSnapshotCodec.Encode(read));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ProjectSettingsSnapshotCodec.Decode(bytes, new(Guid.NewGuid().ToString("N")), id));
        Assert.ThrowsExactly<InvalidDataException>(() => ProjectSettingsSnapshotCodec.Decode(bytes, Project, Guid.NewGuid().ToString("N")));

        var injected = Encoding.UTF8.GetString(bytes).Replace("\"projectName\"", "\"password\":\"old-secret\",\"projectName\"", StringComparison.Ordinal);
        Assert.ThrowsExactly<System.Text.Json.JsonException>(() =>
            ProjectSettingsSnapshotCodec.Decode(Encoding.UTF8.GetBytes(injected), Project, id));
        var duplicate = Encoding.UTF8.GetString(bytes).Replace("\"formatVersion\":1", "\"formatVersion\":1,\"formatVersion\":1", StringComparison.Ordinal);
        Assert.ThrowsExactly<InvalidDataException>(() => ProjectSettingsSnapshotCodec.Decode(Encoding.UTF8.GetBytes(duplicate), Project, id));
    }

    [TestMethod]
    public void SiblingCandidatesFollowCausalParentsAcrossAReversedClock()
    {
        ProjectSettingsSnapshot Snapshot(string name, int offset, params string[] parents) =>
            ProjectSettingsSnapshotCodec.Create(Project, Guid.NewGuid().ToString("N"), Observed.AddHours(offset), parents, new(name, null, null, []));
        var olderByCausality = Snapshot("Known common settings", 6);
        var a = Snapshot("Device A preference", 2, olderByCausality.SnapshotId);
        var b = Snapshot("Device B preference", -2, olderByCausality.SnapshotId);
        CollectionAssert.AreEquivalent(new[] { a.SnapshotId, b.SnapshotId },
            ProjectSettingsSnapshotCodec.Project([b, olderByCausality, a]).Candidates.Select(s => s.SnapshotId).ToArray());
        Assert.ThrowsExactly<InvalidDataException>(() => ProjectSettingsSnapshotCodec.Project([a, b]));
        var followup = Snapshot("A next preference", -8, a.SnapshotId);
        CollectionAssert.AreEquivalent(new[] { b.SnapshotId, followup.SnapshotId },
            ProjectSettingsSnapshotCodec.Project([a, followup, b, olderByCausality]).Candidates.Select(s => s.SnapshotId).ToArray());
    }

    [TestMethod]
    [DataRow("C:\\machine\\world")]
    [DataRow("\\\\server\\machine")]
    [DataRow("/absolute/root")]
    [DataRow("../world")]
    [DataRow("settings/../other")]
    [DataRow("././world")]
    [DataRow("settings/./world")]
    [DataRow("%APPDATA%/game")]
    [DataRow("${root}/game")]
    public void PathOutsideTheProjectIsNeverPortable(string pattern)
    {
        Assert.IsNull(ProjectSettingsSnapshotCodec.PortablePattern(pattern));
        Assert.ThrowsExactly<InvalidDataException>(() => ProjectSettingsSnapshotCodec.Fingerprint(new(null, null, null,
            [new(SourceId.New(), null, new(true, [pattern]))])));
    }

    [TestMethod]
    public void PortableTypedRuleKeepsTheExplicitRootAnchor()
    {
        const string userPattern = @".\same.txt";
        var portable = ProjectSettingsSnapshotCodec.PortablePattern(userPattern);
        Assert.AreEqual("./same.txt", portable);
        var snapshot = ProjectSettingsSnapshotCodec.Create(Project, Guid.NewGuid().ToString("N"), Observed, [],
            new(null, null, new(false, [new(portable!, PathFilterTarget.File)]), []));
        var recovered = ProjectSettingsSnapshotCodec.Decode(ProjectSettingsSnapshotCodec.Encode(snapshot), Project, snapshot.SnapshotId);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "synthetic-portable-rules"));
        var before = PathRuleMatcher.CreateForBackupRules([new(userPattern, PathFilterTarget.File)], root, root, false);
        var after = PathRuleMatcher.CreateForBackupRules([.. recovered.Content.BackupFilters!.Rules.Select(rule => new PathFilterRule(rule.Pattern, rule.Target))],
            root, root, false);
        Assert.IsTrue(before.IsMatch(Path.Combine(root, "same.txt")));
        Assert.IsTrue(after.IsMatch(Path.Combine(root, "same.txt")));
        Assert.IsFalse(before.IsMatch(Path.Combine(root, "subfolder", "same.txt")));
        Assert.IsFalse(after.IsMatch(Path.Combine(root, "subfolder", "same.txt")));
    }

    [TestMethod]
    [TestCategory("ExternalTool")]
    public async Task ReadOnlyWebDavReturnsParallelCandidatesAndRefusesAnUnconfirmedListing()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Directory.CreateTempSubdirectory("FR-project-settings-webdav");
        try
        {
            ProjectSettingsSnapshot Snapshot(string name, params string[] parents)
                => ProjectSettingsSnapshotCodec.Create(Project, Guid.NewGuid().ToString("N"), Observed, parents, new(name, null, null, []));
            var basis = Snapshot("Common");
            var a = Snapshot("Earlier candidate", basis.SnapshotId);
            var b = Snapshot("Parallel candidate", basis.SnapshotId);
            var settingsPath = "/dav/_folderrewind/project-settings/v1/" + Project.Value + "/";
            var objects = new[] { basis, a, b }.ToDictionary(item => settingsPath + item.SnapshotId + ".json", ProjectSettingsSnapshotCodec.Encode);
            objects.Add("/dav/_folderrewind/history/" + Project.Value + "/repository.json", HistoryRepositoryDescriptor.Create(Project).ToCanonicalBytes());
            bool canList = true;
            await using var server = new CloudRepositoryDiscoveryWebDavTests.ReadOnlyWebDav(objects, (_, path) => canList || !path.StartsWith(settingsPath, StringComparison.Ordinal));
            using var credentials = await RcloneConnectionService.CreateWebDavAsync(executable!, Path.Combine(root.FullName, "connection"),
                server.Root + "dav/", CloudRepositoryDiscoveryWebDavTests.ReadOnlyWebDav.User, CloudRepositoryDiscoveryWebDavTests.ReadOnlyWebDav.Pass);
            using var connection = new RcloneExecutionContext(executable!, credentials.ConfigPath, root.FullName, credentials.RemoteRoot, Path.Combine(root.FullName, "tasks"));
            var remote = new ProjectSettingsRemote(connection, Project);
            var result = await remote.ReadCatalogAsync(default);
            CollectionAssert.AreEquivalent(new[] { a.SnapshotId, b.SnapshotId }, result.Candidates.Select(item => item.SnapshotId).ToArray());
            canList = false;
            await Assert.ThrowsExactlyAsync<RcloneProcessException>(() => remote.ReadCatalogAsync(default));
            Assert.IsTrue(server.Requests.All(request => request.Authorized && CloudRepositoryDiscoveryWebDavTests.ReadOnlyWebDav.IsRead(request.Method)));
            Assert.IsFalse(server.Requests.Any(request => request.Path.EndsWith(".frpack", StringComparison.Ordinal)
                || request.Path.EndsWith("/payload", StringComparison.Ordinal)));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [TestCategory("ExternalTool")]
    public async Task RealRcloneConcurrentWritesKeepBothSiblingsAcrossAReopenedConnection()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Directory.CreateTempSubdirectory("FR-settings-siblings");
        try
        {
            var config = Path.Combine(root.FullName, "rclone.conf");
            File.WriteAllText(config, "[fixture]\ntype = local\n");
            RcloneExecutionContext Context() => new(executable!, config, root.FullName, "fixture:remote", Path.Combine(root.FullName, "tasks"));
            var path = Directory.CreateDirectory(Path.Combine(root.FullName, "remote", "_folderrewind", "history", Project.Value));
            await File.WriteAllBytesAsync(Path.Combine(path.FullName, "repository.json"), HistoryRepositoryDescriptor.Create(Project).ToCanonicalBytes());
            ProjectSettingsSnapshot Snapshot(string name, params string[] parents) =>
                ProjectSettingsSnapshotCodec.Create(Project, Guid.NewGuid().ToString("N"), Observed, parents, new(name, null, null, []));
            var parent = Snapshot("Common");
            var a = Snapshot("Parallel A", parent.SnapshotId);
            var b = Snapshot("Parallel B", parent.SnapshotId);
            async Task Write(ProjectSettingsSnapshot snapshot)
            {
                using var connection = Context();
                await new ProjectSettingsRemote(connection, Project).WriteOnceAsync(snapshot, ProjectSettingsSnapshotCodec.Encode(snapshot), () => { }, default);
            }
            await Write(parent);
            await Task.WhenAll(Write(a), Write(b));
            await Write(a);
            using var reopen = Context();
            var catalog = await new ProjectSettingsRemote(reopen, Project).ReadCatalogAsync(default);
            Assert.HasCount(3, catalog.All);
            CollectionAssert.AreEquivalent(new[] { a.SnapshotId, b.SnapshotId }, catalog.Candidates.Select(item => item.SnapshotId).ToArray());
            Assert.IsTrue(catalog.Candidates.All(item => item.Parents.SequenceEqual([parent.SnapshotId])));
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void DurablePublicationReusesExactBytesAndAnOfflineRevocationClosesEveryStoredTarget()
    {
        var root = Directory.CreateTempSubdirectory("FR-project-settings");
        try
        {
            var firstTarget = new string('1', 64);
            var secondTarget = new string('2', 64);
            var first = new ProjectSettingsStateStore(root.FullName, Project, firstTarget);
            var second = new ProjectSettingsStateStore(root.FullName, Project, secondTarget);
            Assert.IsNull(first.LoadConsent());
            Assert.IsNull(second.LoadConsent());
            var consent = first.SetConsent(ProjectSettingsFields.ProjectName);
            second.SetConsent(ProjectSettingsFields.Kind);
            var snapshot = ProjectSettingsSnapshotCodec.Create(Project, Guid.NewGuid().ToString("N"), Observed, [],
                new("Published world", null, null, []));
            var bytes = ProjectSettingsSnapshotCodec.Encode(snapshot);
            first.Save(new("job-1", consent.Epoch, snapshot.SnapshotId, Observed, snapshot.Content, bytes));
            first.Save(first.Load("job-1")! with { Phase = ProjectSettingsPublicationPhase.Failed, Diagnostic = "readback stopped" });
            var restarted = new ProjectSettingsStateStore(root.FullName, Project, firstTarget);
            Assert.AreEqual(ProjectSettingsPublicationPhase.Failed, restarted.Load("job-1")!.Phase);
            CollectionAssert.AreEqual(bytes, restarted.Load("job-1")!.Bytes);
            Assert.IsNull(second.Load("job-1"));

            ProjectSettingsStateStore.Revoke(root.FullName, Project);

            Assert.IsNull(restarted.LoadConsent());
            Assert.IsNull(second.LoadConsent());
            CollectionAssert.AreEqual(bytes, restarted.Load("job-1")!.Bytes);
            Assert.AreNotEqual(consent.Epoch, restarted.SetConsent(ProjectSettingsFields.ProjectName).Epoch);
        }
        finally { root.Delete(recursive: true); }
    }
}
