using FolderRewind.History.Domain;
using FolderRewind.Services;

namespace FolderRewind.History.Application;

// Owned by one CommitAsync under MutationGate. The index can be rebuilt by a reader,
// so never combine facts from two publications, even within the same commit.
internal sealed class HistoryCommitGraph(HistoryRuntime runtime)
{
    private Snapshot? _current;

    private sealed class Snapshot
    {
        private readonly Dictionary<VersionId, SourceVersion> _versions;
        private readonly Dictionary<RepresentationId, VersionRepresentation> _representations;
        private int _visible;

        internal Snapshot(long revision, IReadOnlyList<SourceVersion> versions,
            IReadOnlyList<VersionRepresentation> representations, CancellationToken token)
        {
            Revision = revision;
            Committed = representations;
            _versions = versions.ToDictionary(v => v.VersionId);
            _representations = representations.ToDictionary(r => r.RepresentationId);
            Admission = new(_versions, _representations, token);
        }

        internal long Revision { get; }
        internal IReadOnlyList<VersionRepresentation> Committed { get; }
        internal HistoryExactCheckpointAdmission.EvaluationContext Admission { get; }

        internal void IncludePrefix(IReadOnlyList<SourceVersion> versions,
            IReadOnlyList<VersionRepresentation> representations, CancellationToken token)
        {
            // BuildBatch emits one representation per captured version. As in standalone
            // admission, a committed fact wins an ID collision; pack validation still runs.
            while (_visible < versions.Count)
            {
                token.ThrowIfCancellationRequested();
                var version = versions[_visible];
                var representation = representations[_visible++];
                _versions.TryAdd(version.VersionId, version);
                Admission.AdvanceCandidatePrefix(_representations.TryAdd(representation.RepresentationId, representation)
                    ? representation : null);
            }
        }
    }

    private async ValueTask<Snapshot> LoadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_current is { } known && known.Revision == runtime.Index.FactsRevision) return known;
        if (_current is not null) HistoryOperationDiagnostics.Current?.Count("history-commit-graph-reloads");
        while (true)
        {
            var revision = runtime.Index.FactsRevision;
            var versions = await runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false);
            var representations = await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
            if (revision == runtime.Index.FactsRevision)
                return _current = new(revision, versions, representations, token);
            HistoryOperationDiagnostics.Current?.Count("history-commit-graph-reloads");
        }
    }

    internal async ValueTask<HistoryExactCheckpointAdmissionResult> EvaluateAsync(SourceCheckpoint candidate,
        IReadOnlyList<SourceVersion> versions, IReadOnlyList<VersionRepresentation> representations, CancellationToken token)
    {
        var snapshot = await LoadAsync(token).ConfigureAwait(false);
        snapshot.IncludePrefix(versions, representations, token);
        return snapshot.Admission.Evaluate(candidate, token);
    }

    // Reused versions must already exist on disk. The batch only appends new Version IDs,
    // so their roots do not participate in this representation-only check.
    internal async ValueTask<bool> HasDeclaredExactClosureAsync(VersionId id, CancellationToken token)
        => (await LoadAsync(token).ConfigureAwait(false)).Admission.HasExactVersion(id, token);

    internal async ValueTask<IReadOnlyList<VersionRepresentation>> ForCloudAsync(HistoryCommitBatch batch, CancellationToken token)
    {
        var committed = (await LoadAsync(token).ConfigureAwait(false)).Committed;
        return batch.NewRepresentations.IsEmpty ? committed : [.. committed, .. batch.NewRepresentations];
    }
}
