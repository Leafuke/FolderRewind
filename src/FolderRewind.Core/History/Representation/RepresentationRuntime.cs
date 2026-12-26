using FolderRewind.History.Domain;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Representation;

public sealed class RepresentationRuntime
{
    private readonly ImmutableArray<IRepresentationHandler> _handlers;

    public RepresentationRuntime(IEnumerable<IRepresentationHandler> handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _handlers = [.. handlers];
        if (_handlers.IsEmpty)
        {
            throw new ArgumentException("At least one Representation handler is required.", nameof(handlers));
        }
    }

    public async Task<VersionAssessment> AssessVersionAsync(
        VersionId versionId,
        IReadOnlyList<VersionRepresentation> representations,
        IRepresentationEnvironment environment,
        AssessmentDepth depth,
        MaterializationFidelity requiredFidelity,
        CancellationToken cancellationToken = default,
        ArchiveRestoreVerificationContext? restoreVerification = null)
    {
        ArgumentNullException.ThrowIfNull(representations);
        ArgumentNullException.ThrowIfNull(environment);
        cancellationToken.ThrowIfCancellationRequested();
        var graph = representations.ToDictionary(item => item.RepresentationId);
        var candidates = representations.Where(item => item.VersionId == versionId).ToArray();
        if (candidates.Length == 0)
        {
            return new VersionAssessment(
                versionId,
                depth,
                requiredFidelity,
                HistoryReadiness.Unavailable,
                null,
                []);
        }

        var assessments = new Dictionary<RepresentationId, RepresentationAssessment>();
        foreach (var candidate in candidates)
        {
            await AssessRepresentationAsync(candidate, graph, environment, depth, assessments, cancellationToken, restoreVerification)
                .ConfigureAwait(false);
        }

        Services.HistoryOperationDiagnostics.Current?.Count("representation-diagnostic-entries",
            assessments.Values.Sum(item => (long)item.DirectDiagnosticCount));
        var candidateAssessments = candidates.Select(item => assessments[item.RepresentationId]).ToImmutableArray();
        var selected = candidateAssessments
            .Where(item => Satisfies(item.Fidelity, requiredFidelity))
            .OrderBy(SelectionScore)
            .ThenBy(item => graph[item.RepresentationId].Kind == RepresentationKind.CoreFull ? 0 : 1)
            .ThenBy(item => item.RepresentationId.ToString(), StringComparer.Ordinal)
            .FirstOrDefault();
        if (selected is null)
        {
            return new VersionAssessment(
                versionId,
                depth,
                requiredFidelity,
                candidateAssessments.Any(item => item.Readiness is HistoryReadiness.Ready or HistoryReadiness.PreparationRequired)
                    ? HistoryReadiness.Blocked
                    : candidateAssessments.All(item => item.Readiness == HistoryReadiness.Unavailable)
                        ? HistoryReadiness.Unavailable
                        : HistoryReadiness.Blocked,
                null,
                candidateAssessments);
        }

        return new VersionAssessment(
            versionId,
            depth,
            requiredFidelity,
            selected.Readiness,
            selected,
            candidateAssessments);
    }

    public async Task MaterializeAsync(
        RepresentationId representationId,
        IReadOnlyList<VersionRepresentation> representations,
        IRepresentationEnvironment environment,
        MaterializationFidelity requiredFidelity,
        string stagingDirectory,
        CancellationToken cancellationToken = default,
        ArchiveRestoreVerificationContext? restoreVerification = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        var graph = representations.ToDictionary(item => item.RepresentationId);
        if (!graph.TryGetValue(representationId, out var representation))
        {
            throw new KeyNotFoundException($"Representation '{representationId}' does not exist.");
        }

        var handler = ResolveHandler(representation)
            ?? throw new InvalidOperationException($"No handler understands {representation.Kind}/{representation.Format}.");
        var inlineVerification = handler is IInlineVerifiedMaterializer verifier && verifier.CanVerifyDuringMaterialization(representation);
        var assessments = new Dictionary<RepresentationId, RepresentationAssessment>();
        await AssessRepresentationAsync(
            representation,
            graph,
            environment,
            inlineVerification ? AssessmentDepth.Fast : AssessmentDepth.Deep,
            assessments,
            cancellationToken, restoreVerification).ConfigureAwait(false);
        var selected = assessments[representationId];
        if (selected.Readiness != HistoryReadiness.Ready
            || !Satisfies(selected.Fidelity, requiredFidelity))
        {
            throw new InvalidOperationException(
                $"Representation '{representationId}' is not Ready with required fidelity {requiredFidelity}.");
        }

        var closure = BuildDependencyFirstClosure(representation, graph, cancellationToken);
        Services.HistoryOperationDiagnostics.Current?.Count("logical-materializations");
        Directory.CreateDirectory(stagingDirectory);
        await handler.MaterializeAsync(
            new RepresentationMaterializationContext(
                representation,
                closure,
                assessments,
                stagingDirectory, restoreVerification),
            cancellationToken).ConfigureAwait(false);
    }

    // Restore-only eligibility. Explicit Deep assessment and multi-candidate selection retain their contracts.
    internal bool CanPrepareNativeInline(SourceVersion version, IReadOnlyList<VersionRepresentation> representations)
    {
        if (version.BoundaryConfidence != HistoricalBoundaryConfidence.Known) return false;
        VersionRepresentation? only = null;
        foreach (var representation in representations.Where(r => r.VersionId == version.VersionId))
        { if (only is not null) return false; only = representation; }
        return only is not null && only.DependencyRepresentationIds.IsEmpty && NativePluginArtifactBackend.IsSupported(only)
            && ResolveHandler(only) is IInlineVerifiedMaterializer verifier && verifier.CanVerifyDuringMaterialization(only);
    }

    internal Task<RepresentationReadLease> LockExactVersionAsync(VersionId versionId,
        IReadOnlyList<VersionRepresentation> representations, IRepresentationEnvironment environment, CancellationToken token,
        ArchiveRestoreVerificationContext? verification = null)
        => LockVersionAsync(versionId, representations, environment, MaterializationFidelity.Exact, token, verification);

    internal async Task<RepresentationReadLease> LockVersionAsync(VersionId versionId,
        IReadOnlyList<VersionRepresentation> representations, IRepresentationEnvironment environment,
        MaterializationFidelity requiredFidelity, CancellationToken token, ArchiveRestoreVerificationContext? verification = null)
    {
        if (requiredFidelity == MaterializationFidelity.Unknown) throw new ArgumentOutOfRangeException(nameof(requiredFidelity));
        var ownedVerification = verification is null ? new ArchiveRestoreVerificationContext(Models.RestoreArchivePreflightMode.Strict) : null;
        verification ??= ownedVerification!;
        var held = new RepresentationReadLease(verification, ownedVerification);
        try
        {
            var assessment = await AssessVersionAsync(versionId, representations, environment, AssessmentDepth.Deep, requiredFidelity, token, verification).ConfigureAwait(false);
            if (assessment.Readiness != HistoryReadiness.Ready || assessment.Selected is null)
            {
                var diagnostics = string.Join("; ", assessment.Candidates.SelectMany(c => c.Diagnostics).Distinct());
                throw new Merge.HistoryMergeBlockedException(new(assessment.Readiness == HistoryReadiness.PreparationRequired
                    ? Merge.MergeDiagnosticCode.PreparationRequired : Merge.MergeDiagnosticCode.ExactUnavailable,
                    VersionId: versionId, Detail: diagnostics));
            }
            var graph = representations.ToDictionary(r => r.RepresentationId);
            var root = graph[assessment.Selected.RepresentationId];
            var assessments = new Dictionary<RepresentationId, RepresentationAssessment>();
            await AssessRepresentationAsync(root, graph, environment, AssessmentDepth.Deep, assessments, token, verification).ConfigureAwait(false);
            held.RepresentationId = root.RepresentationId;
            foreach (var representation in BuildDependencyFirstClosure(root, graph, token))
            {
                var selected = assessments[representation.RepresentationId];
                if (selected.Readiness != HistoryReadiness.Ready) throw new IOException("Exact dependency became unavailable.");
                if (selected.SelectedLocalPath is not { } path) continue;
                if (verification.Protects(representation, path)) continue;
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                held.Streams.Add(file);
                if (representation.RepresentationSpecificMetadata.TryGetValue("storageSha256", out var expected))
                {
                    var actual = await Retention.HistoryMaintenanceExecution.HashAsync(file, token).ConfigureAwait(false);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(expected, actual)) throw new IOException("Exact payload storage hash changed.");
                    file.Position = 0;
                }
            }
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    private async Task AssessRepresentationAsync(
        VersionRepresentation representation,
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph,
        IRepresentationEnvironment environment,
        AssessmentDepth depth,
        Dictionary<RepresentationId, RepresentationAssessment> assessments,
        CancellationToken cancellationToken,
        ArchiveRestoreVerificationContext? restoreVerification = null)
    {
        foreach (var current in DependencyFirst(representation, graph, cancellationToken, assessments))
        {
            var dependencies = new Dictionary<RepresentationId, RepresentationAssessment>(current.DependencyRepresentationIds.Length);
            foreach (var id in current.DependencyRepresentationIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                dependencies[id] = assessments.GetValueOrDefault(id)
                    ?? new(id, HistoryReadiness.Blocked, MaterializationFidelity.Unknown, [],
                        ["Representation dependency is absent from metadata."]);
            }

            var handler = ResolveHandler(current);
            var result = handler is null
                ? new RepresentationAssessment(current.RepresentationId, HistoryReadiness.Blocked, MaterializationFidelity.Unknown,
                    [], [$"No handler understands {current.Kind}/{current.Format}."])
                : await handler.AssessAsync(new RepresentationAssessmentContext(
                    current, graph, dependencies, environment, depth, restoreVerification), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            assessments.Add(current.RepresentationId, result);
        }
    }

    private IRepresentationHandler? ResolveHandler(VersionRepresentation representation)
    {
        var matches = _handlers.Where(handler => handler.CanHandle(representation)).Take(2).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException(
                $"Multiple Representation handlers claim '{representation.Kind}/{representation.Format}'.")
        };
    }

    internal static IReadOnlyList<VersionRepresentation> BuildDependencyFirstClosure(
        VersionRepresentation root,
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph,
        CancellationToken token = default)
        => DependencyFirst(root, graph, token).ToImmutableArray();

    // Assessment consumes each completed node immediately and reports missing facts as Blocked.
    // Materialization and explicit downloads require a complete graph before the first mutation.
    private static IEnumerable<VersionRepresentation> DependencyFirst(
        VersionRepresentation root,
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph,
        CancellationToken token,
        IReadOnlyDictionary<RepresentationId, RepresentationAssessment>? assessments = null)
    {
        token.ThrowIfCancellationRequested();
        if (assessments?.ContainsKey(root.RepresentationId) == true) yield break;
        var complete = assessments is null ? new HashSet<RepresentationId>() : null;
        var visiting = new HashSet<RepresentationId> { root.RepresentationId };
        var pending = new Stack<(VersionRepresentation Node, int Next)>();
        pending.Push((root, 0));
        while (pending.TryPop(out var frame))
        {
            token.ThrowIfCancellationRequested();
            var (node, next) = frame;
            if (next == node.DependencyRepresentationIds.Length)
            {
                visiting.Remove(node.RepresentationId);
                complete?.Add(node.RepresentationId);
                yield return node;
                continue;
            }

            var id = node.DependencyRepresentationIds[next];
            pending.Push((node, next + 1));
            if (assessments?.ContainsKey(id) ?? complete!.Contains(id)) continue;
            if (!graph.TryGetValue(id, out var dependency))
            {
                if (assessments is not null) continue;
                throw new InvalidDataException($"Representation dependency '{id}' is missing.");
            }
            if (!visiting.Add(id)) throw new InvalidDataException("Representation dependency graph contains a cycle.");
            pending.Push((dependency, 0));
        }
    }

    private static int SelectionScore(RepresentationAssessment assessment)
        => (assessment.Readiness, assessment.Fidelity) switch
        {
            (HistoryReadiness.Ready, MaterializationFidelity.Exact) => 0,
            (HistoryReadiness.PreparationRequired, MaterializationFidelity.Exact) => 1,
            (HistoryReadiness.Ready, MaterializationFidelity.Partial) => 2,
            (HistoryReadiness.PreparationRequired, MaterializationFidelity.Partial) => 3,
            (HistoryReadiness.Blocked, _) => 4,
            _ => 5
        };

    private static bool Satisfies(
        MaterializationFidelity actual,
        MaterializationFidelity required)
        => required switch
        {
            MaterializationFidelity.Exact => actual == MaterializationFidelity.Exact,
            MaterializationFidelity.Partial => actual is MaterializationFidelity.Exact or MaterializationFidelity.Partial,
            MaterializationFidelity.Unknown => true,
            _ => false
        };
}

internal sealed class RepresentationReadLease(ArchiveRestoreVerificationContext verification, IDisposable? ownedVerification) : IDisposable
{
    internal RepresentationId RepresentationId { get; set; }
    internal ArchiveRestoreVerificationContext VerificationContext { get; } = verification;
    internal List<FileStream> Streams { get; } = [];
    public void Dispose() { foreach (var stream in Streams) stream.Dispose(); Streams.Clear(); ownedVerification?.Dispose(); }
}
