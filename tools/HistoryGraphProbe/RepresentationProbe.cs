using FolderRewind.History.Domain;
using FolderRewind.History.Index;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.Services;
using System.Text.Json;

// Exercise the production handlers and traversal. A synthetic environment avoids
// measuring directory scans or requiring thousands of 7-Zip invocations.
internal static class RepresentationProbe
{
    internal static async Task RunAsync(int depth, string root)
    {
        var graph = new List<VersionRepresentation>();
        for (int i = 0; i < depth; i++)
        {
            var dependencies = new List<RepresentationId>();
            if (i > 0) dependencies.Add(graph[^1].RepresentationId);
            if (i == depth - 1 && i > 1) dependencies.Add(graph[0].RepresentationId); // shared leaf
            graph.Add(new(RepresentationId.New(), VersionId.New(), i == 0 ? RepresentationKind.CoreFull : RepresentationKind.CoreSmartDelta,
                "fixture", dependencies, MaterializationFidelity.Exact, null, null, null));
        }
        var backend = new Backend(graph);
        var runtime = new RepresentationRuntime([new CoreArchiveRepresentationHandler(backend), new SmartDeltaRepresentationHandler(backend)]);
        var leaf = graph[0].RepresentationId;
        var available = new Fixture(leaf, root, HistoryReadiness.Ready);
        var ready = await runtime.AssessVersionAsync(graph[^1].VersionId, graph, available, AssessmentDepth.Fast, MaterializationFidelity.Exact);
        if (ready.Readiness != HistoryReadiness.Ready || available.Probes != depth)
            throw new InvalidDataException("Readiness or shared dependency visits changed.");
        await runtime.MaterializeAsync(graph[^1].RepresentationId, graph, available, MaterializationFidelity.Exact,
            Path.Combine(root, "staging"));
        if (!backend.Materialized || available.Probes != depth * 2) throw new InvalidDataException("Incomplete materialization.");

        var counts = new List<long>();
        foreach (var leafStatus in new[] { HistoryReadiness.Unavailable, HistoryReadiness.PreparationRequired })
        {
            var inputs = new Fixture(leaf, root, leafStatus);
            var diagnostic = HistoryOperationDiagnostics.Begin("deep-chain");
            VersionAssessment result;
            using (diagnostic)
                result = await runtime.AssessVersionAsync(graph[^1].VersionId, graph, inputs, AssessmentDepth.Fast, MaterializationFidelity.Exact);
            var path = result.Candidates.Single().Diagnostics;
            var expected = leafStatus == HistoryReadiness.Unavailable ? HistoryReadiness.Blocked : HistoryReadiness.PreparationRequired;
            if (result.Readiness != expected || path.Length != depth || !path[^2].Contains(leaf.ToString(), StringComparison.Ordinal)
                || !path[^1].Contains("replica", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Missing dependency diagnostic path.");
            counts.Add(diagnostic.Summary!.Counters["representation-diagnostic-entries"]);
        }

        using var cancellation = new CancellationTokenSource();
        var interrupted = new Fixture(leaf, root, HistoryReadiness.Ready, () => cancellation.Cancel());
        try
        {
            await runtime.AssessVersionAsync(graph[^1].VersionId, graph, interrupted, AssessmentDepth.Fast,
                MaterializationFidelity.Exact, cancellation.Token);
            throw new InvalidDataException("Cancellation ignored.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && interrupted.Probes == 1) { }
        Console.WriteLine(JsonSerializer.Serialize(new { depth, backend.Materialized, counts, canceled = true }));
    }

    private sealed class Fixture(RepresentationId leaf, string path, HistoryReadiness status, Action? onRead = null)
        : IRepresentationEnvironment
    {
        public int Probes { get; private set; }
        public IReadOnlyList<LocalRepresentationCandidate> GetLocalCandidates(RepresentationId id)
        {
            Probes++;
            onRead?.Invoke();
            if (id == leaf && status != HistoryReadiness.Ready) return [];
            var entry = new LocalReplicaCatalogEntry(id, LocalReplicaId.New(), LocalReplicaLocator.ControlledAbsolute(path), DateTimeOffset.UnixEpoch);
            return [new(entry, path, ReplicaAvailabilityObservation.Available, "")];
        }
        public IReadOnlyList<StorageReplica> GetActiveSharedReplicas(RepresentationId id)
            => id == leaf && status == HistoryReadiness.PreparationRequired
                ? [new(ReplicaId.New(), id, ReplicaProviderKind.Cloud, "fixture/leaf", 1, null, HistoryProvenance.Native("probe"))] : [];
        public HistoryReplicaObservation? GetSharedReplicaObservation(ReplicaId id) => null;
    }

    private sealed class Backend(List<VersionRepresentation> expected) : IArchiveRepresentationBackend
    {
        public bool Materialized { get; private set; }
        public ValueTask<PayloadVerificationResult> VerifyAsync(VersionRepresentation representation, string localPath, CancellationToken token)
            => ValueTask.FromResult(new PayloadVerificationResult(true, "fixture", ""));

        public ValueTask MaterializeAsync(IReadOnlyList<ArchiveMaterializationInput> inputs, string staging, CancellationToken token)
        {
            if (!inputs.Select(item => item.Representation).SequenceEqual(expected))
                throw new InvalidDataException("Dependency order or deduplication changed.");
            Materialized = true;
            return ValueTask.CompletedTask;
        }
    }
}
