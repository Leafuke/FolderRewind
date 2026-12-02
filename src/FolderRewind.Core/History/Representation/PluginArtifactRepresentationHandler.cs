using FolderRewind.History.Domain;
using FolderRewind.History.Index;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Representation;

public sealed class PluginArtifactRepresentationHandler : IRepresentationHandler, IInlineVerifiedMaterializer
{
    public const string ArtifactRootIdMetadataKey = "artifactRootId";
    public const string PluginIdMetadataKey = "pluginId";
    private readonly IPluginArtifactBackend _backend;

    public PluginArtifactRepresentationHandler(IPluginArtifactBackend backend)
        => _backend = backend ?? throw new ArgumentNullException(nameof(backend));

    public bool CanHandle(VersionRepresentation representation)
        => representation.Kind == RepresentationKind.PluginArtifact;

    public bool CanVerifyDuringMaterialization(VersionRepresentation representation)
        => representation.DependencyRepresentationIds.IsEmpty && _backend is IInlineVerifiedMaterializer verifier
            && verifier.CanVerifyDuringMaterialization(representation);

    public async ValueTask<RepresentationAssessment> AssessAsync(
        RepresentationAssessmentContext context,
        CancellationToken cancellationToken)
    {
        var dependencyFidelity = MaterializationFidelity.Exact;
        foreach (var dependencyId in context.Representation.DependencyRepresentationIds)
        {
            if (!context.DependencyAssessments.TryGetValue(dependencyId, out var dependency)
                || dependency.Readiness is HistoryReadiness.Blocked or HistoryReadiness.Unavailable)
            {
                return Blocked(context.Representation, $"Dependency '{dependencyId}' is not materializable.");
            }
            if (dependency.Readiness == HistoryReadiness.PreparationRequired)
            {
                return new RepresentationAssessment(
                    context.Representation.RepresentationId,
                    HistoryReadiness.PreparationRequired,
                    dependency.Fidelity,
                    dependency.Evidence,
                    [$"Dependency '{dependencyId}' requires preparation."]);
            }

            dependencyFidelity = Weakest(dependencyFidelity, dependency.Fidelity);
        }

        if (!TryGetBinding(context.Representation, out var artifactRootId, out var pluginId, out var diagnostic))
        {
            return Blocked(context.Representation, diagnostic);
        }

        var probe = await _backend.ProbeAsync(artifactRootId, pluginId, cancellationToken).ConfigureAwait(false);
        if (!probe.PluginAvailable)
        {
            return Blocked(context.Representation, string.IsNullOrWhiteSpace(probe.Diagnostic)
                ? "Required plugin is unavailable."
                : probe.Diagnostic);
        }
        if (!probe.ArtifactAvailable)
        {
            var replicas = context.Environment.GetActiveSharedReplicas(context.Representation.RepresentationId)
                .Where(r => context.Environment.GetSharedReplicaObservation(r.ReplicaId) is not
                    { Availability: ReplicaAvailabilityObservation.Missing } and not
                    { Integrity: ReplicaIntegrityObservation.Corrupt }).ToArray();
            if (replicas.Length > 0)
            {
                return new RepresentationAssessment(context.Representation.RepresentationId,
                    HistoryReadiness.PreparationRequired,
                    Weakest(context.Representation.Fidelity, dependencyFidelity),
                    replicas.Select(r => new RepresentationEvidence(RepresentationEvidenceKind.SharedReplica, r.ObjectKey,
                        DateTimeOffset.UtcNow, context.Environment.GetSharedReplicaObservation(r.ReplicaId)?.Availability ?? ReplicaAvailabilityObservation.Unknown,
                        context.Environment.GetSharedReplicaObservation(r.ReplicaId)?.Integrity ?? ReplicaIntegrityObservation.Unknown)),
                    ["A shared Native closure must be prepared before materialization."]);
            }
            return new RepresentationAssessment(
                context.Representation.RepresentationId,
                HistoryReadiness.Unavailable,
                Weakest(context.Representation.Fidelity, Weakest(probe.Fidelity, dependencyFidelity)),
                [new RepresentationEvidence(
                    RepresentationEvidenceKind.Plugin,
                    probe.Diagnostic,
                    DateTimeOffset.UtcNow,
                    ReplicaAvailabilityObservation.Missing,
                    ReplicaIntegrityObservation.Unknown)],
                ["Plugin Artifact payload is unavailable."]);
        }

        if (context.Depth == AssessmentDepth.Deep)
        {
            var verification = _backend is NativePluginArtifactBackend native && context.RestoreVerification is { } protectedContext
                ? await native.VerifyAsync(artifactRootId, pluginId, context.Representation, protectedContext, cancellationToken).ConfigureAwait(false)
                : await _backend.VerifyAsync(artifactRootId, pluginId, cancellationToken).ConfigureAwait(false);
            if (!verification.Success)
            {
                return new RepresentationAssessment(
                    context.Representation.RepresentationId,
                    HistoryReadiness.Unavailable,
                    Weakest(context.Representation.Fidelity, Weakest(probe.Fidelity, dependencyFidelity)),
                    [new RepresentationEvidence(
                        RepresentationEvidenceKind.DeepVerification,
                        verification.Diagnostic,
                        DateTimeOffset.UtcNow,
                        ReplicaAvailabilityObservation.Available,
                        ReplicaIntegrityObservation.Corrupt)],
                    ["Plugin Artifact failed closure verification."]);
            }
        }

        return new RepresentationAssessment(
            context.Representation.RepresentationId,
            HistoryReadiness.Ready,
            Weakest(context.Representation.Fidelity, Weakest(probe.Fidelity, dependencyFidelity)),
            [new RepresentationEvidence(
                RepresentationEvidenceKind.Plugin,
                probe.Diagnostic,
                DateTimeOffset.UtcNow,
                ReplicaAvailabilityObservation.Available,
                context.Depth == AssessmentDepth.Deep
                    ? ReplicaIntegrityObservation.Verified
                    : ReplicaIntegrityObservation.Unknown)],
            [])
        {
            VerifiedNativeRootPath = context.Depth == AssessmentDepth.Deep ? probe.NativeRootPath : null
        };
    }

    public async ValueTask MaterializeAsync(
        RepresentationMaterializationContext context,
        CancellationToken cancellationToken)
    {
        if (!TryGetBinding(context.Representation, out var artifactRootId, out var pluginId, out var diagnostic))
        {
            throw new InvalidOperationException(diagnostic);
        }
        await _backend.MaterializeAsync(
            artifactRootId,
            pluginId,
            context.StagingDirectory,
            cancellationToken).ConfigureAwait(false);
    }

    private static bool TryGetBinding(
        VersionRepresentation representation,
        out Guid artifactRootId,
        out string pluginId,
        out string diagnostic)
    {
        representation.RepresentationSpecificMetadata.TryGetValue(ArtifactRootIdMetadataKey, out var rootText);
        representation.RepresentationSpecificMetadata.TryGetValue(PluginIdMetadataKey, out pluginId!);
        if (!Guid.TryParse(rootText, out artifactRootId)
            || artifactRootId == Guid.Empty
            || string.IsNullOrWhiteSpace(pluginId))
        {
            diagnostic = "Plugin Artifact representation binding is incomplete.";
            pluginId = string.Empty;
            return false;
        }

        diagnostic = string.Empty;
        return true;
    }

    private static RepresentationAssessment Blocked(VersionRepresentation representation, string diagnostic)
        => new(
            representation.RepresentationId,
            HistoryReadiness.Blocked,
            MaterializationFidelity.Unknown,
            [],
            [diagnostic]);

    private static MaterializationFidelity Weakest(
        MaterializationFidelity left,
        MaterializationFidelity right)
        => (MaterializationFidelity)Math.Max((int)left, (int)right);
}
