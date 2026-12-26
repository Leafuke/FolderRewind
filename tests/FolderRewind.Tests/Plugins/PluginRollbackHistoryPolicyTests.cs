using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;

namespace FolderRewind.Tests;

[TestClass]
public sealed class PluginRollbackHistoryPolicyTests
{
    [TestMethod]
    [DataRow("released", true)]
    [DataRow("no-policy", false)]
    [DataRow("retained-again", false)]
    [DataRow("pinned-again", false)]
    [DataRow("registered-local", false)]
    [DataRow("missing-catalog", false)]
    [DataRow("depends", false)]
    [DataRow("cloud-unknown", false)]
    [DataRow("cloud-only", false)]
    [DataRow("cloud-retired", true)]
    [DataRow("cloud-conflict", false)]
    public async Task OnlyExplicitlyReleasedUnreferencedHistoryMayLackALedger(string scenario, bool allowed)
    {
        var root = Directory.CreateTempSubdirectory("PluginRollback-");
        try
        {
            var id = new HistoryConfigId(Guid.NewGuid().ToString("N"));
            await using var history = new HistoryRuntime(new FileHistoryRepository(id, new(root.FullName)));
            await history.InitializeAsync();
            var plugin = new PluginId("com.example.package");
            var artifactId = Guid.NewGuid();
            var version = new SourceVersion(VersionId.New(), id, SourceId.New(), [], DateTimeOffset.UtcNow, null,
                CaptureScope.FullSource, CaptureOutcome.Recovered, [], new("source", "source"), null, HistoryProvenance.Native("test"));
            var representation = new VersionRepresentation(RepresentationId.New(), version.VersionId,
                RepresentationKind.PluginArtifact, "native", [], MaterializationFidelity.Exact, null, null,
                new Dictionary<string, string> { ["pluginId"] = plugin.Value, ["artifactRootId"] = artifactId.ToString("D") });
            var facts = new List<object> { version, representation };
            var released = new MaterializationPolicyUpdate(MaterializationPolicyUpdateId.New(), version.VersionId,
                [], MaterializationPolicyState.Released, DateTimeOffset.UtcNow, "confirmed removal");
            if (scenario != "no-policy") facts.Add(released);
            if (scenario == "retained-again")
                facts.Add(new MaterializationPolicyUpdate(MaterializationPolicyUpdateId.New(), version.VersionId,
                    [released.UpdateId], MaterializationPolicyState.Retained, DateTimeOffset.UtcNow, "retain"));
            if (scenario == "pinned-again")
                facts.Add(new HistoryAnnotationUpdate(AnnotationUpdateId.New(),
                    new(HistoryAnnotationTargetKind.Version, version.VersionId.Value), HistoryAnnotationKind.Pin, [], "true", DateTimeOffset.UtcNow));
            if (scenario == "depends")
                facts.Add(new VersionRepresentation(RepresentationId.New(), version.VersionId, RepresentationKind.CoreSmartDelta,
                    "delta", [representation.RepresentationId], MaterializationFidelity.Exact, null, null, null));
            if (scenario.StartsWith("cloud-", StringComparison.Ordinal))
            {
                var cloud = new StorageReplica(ReplicaId.New(), representation.RepresentationId,
                    ReplicaProviderKind.Cloud, "test/key", 100, null, HistoryProvenance.Native("test"));
                var active = new ReplicaLifecycleUpdate(ReplicaLifecycleUpdateId.New(), cloud.ReplicaId, [],
                    ReplicaLifecycleState.Active, DateTimeOffset.UtcNow, "uploaded");
                facts.Add(cloud);
                if (scenario != "cloud-unknown") facts.Add(active);
                if (scenario is "cloud-retired" or "cloud-conflict")
                    facts.Add(new ReplicaLifecycleUpdate(ReplicaLifecycleUpdateId.New(), cloud.ReplicaId,
                        scenario == "cloud-retired" ? [active.UpdateId] : [], ReplicaLifecycleState.Retired, DateTimeOffset.UtcNow, "released"));
            }
            var codec = new HistoryPackCodec();
            await history.Repository.CommitAsync(new(PackId.New(), HistoryTransactionId.New(), DateTimeOffset.UtcNow,
                facts.Select(f => codec.CreateObject(f))));
            if (scenario != "missing-catalog")
            {
                var entries = new List<LocalReplicaCatalogEntry>();
                if (scenario == "registered-local")
                    entries.Add(new(representation.RepresentationId, LocalReplicaId.New(),
                        LocalReplicaLocator.ControlledAbsolute(Path.Combine(root.FullName, "offline")), DateTimeOffset.UtcNow));
                await history.LocalReplicaCatalogStore.SaveAsync(new(id, 0, entries), -1);
            }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.AreEqual(allowed, await PluginRollbackHistoryPolicy.HasCompleteEvidenceAsync(
                history, plugin, new HashSet<Guid>(), limit.Token));
            Assert.IsTrue(await PluginRollbackHistoryPolicy.HasCompleteEvidenceAsync(
                history, plugin, new HashSet<Guid> { artifactId }, limit.Token));
        }
        finally { root.Delete(recursive: true); }
    }
}
