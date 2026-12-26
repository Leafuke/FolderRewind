using FolderRewind.History.Domain;

namespace FolderRewind.History.Representation;

internal readonly record struct RepresentationDependencies(
    MaterializationFidelity Fidelity, RepresentationAssessment? Failure)
{
    internal static RepresentationDependencies Evaluate(RepresentationAssessmentContext context, CancellationToken token = default)
    {
        var root = context.Representation;
        var fidelity = root.Fidelity;
        RepresentationAssessment? blocked = null, pending = null;
        // Keep the first cause of each severity in declaration order. Even a later
        // dependency can block preparation or weaken the fidelity of the closure.
        foreach (var id in root.DependencyRepresentationIds)
        {
            token.ThrowIfCancellationRequested();
            if (!context.DependencyAssessments.TryGetValue(id, out var dependency))
            {
                blocked ??= new(id, HistoryReadiness.Blocked, MaterializationFidelity.Unknown, [],
                    [$"Dependency '{id}' is missing from the assessment graph."]);
                fidelity = MaterializationFidelity.Unknown;
                continue;
            }

            fidelity = Weakest(fidelity, dependency.Fidelity);
            if (dependency.Readiness == HistoryReadiness.PreparationRequired) pending ??= dependency;
            else if (dependency.Readiness != HistoryReadiness.Ready) blocked ??= dependency;
        }

        if ((blocked ?? pending) is not { } cause) return new(fidelity, null);
        var reason = blocked is null ? "requires preparation" : "is not materializable";
        return new(fidelity, RepresentationAssessment.FromDependency(root.RepresentationId,
            blocked is null ? HistoryReadiness.PreparationRequired : HistoryReadiness.Blocked,
            fidelity, $"Dependency '{cause.RepresentationId}' {reason}.", cause));
    }

    internal static MaterializationFidelity Weakest(MaterializationFidelity left, MaterializationFidelity right)
        => (MaterializationFidelity)Math.Max((int)left, (int)right);
}
