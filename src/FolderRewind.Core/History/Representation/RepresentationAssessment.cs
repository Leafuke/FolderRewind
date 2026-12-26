using FolderRewind.History.Domain;
using FolderRewind.History.Index;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace FolderRewind.History.Representation;

public enum AssessmentDepth
{
    Fast = 0,
    Deep = 1
}

public enum HistoryReadiness
{
    Ready = 0,
    PreparationRequired = 1,
    Blocked = 2,
    Unavailable = 3
}

public enum RepresentationEvidenceKind
{
    LocalReplica = 0,
    SharedReplica = 1,
    DeepVerification = 2,
    Dependency = 3,
    Plugin = 4
}

public sealed record RepresentationEvidence(
    RepresentationEvidenceKind Kind,
    string Detail,
    DateTimeOffset ObservedAtUtc,
    ReplicaAvailabilityObservation Availability,
    ReplicaIntegrityObservation Integrity);

public sealed record RepresentationAssessment
{
    public RepresentationAssessment(
        RepresentationId representationId,
        HistoryReadiness readiness,
        MaterializationFidelity fidelity,
        IEnumerable<RepresentationEvidence>? evidence,
        IEnumerable<string>? diagnostics,
        string? selectedLocalPath = null)
    {
        RepresentationId = representationId;
        Readiness = readiness;
        Fidelity = fidelity;
        Evidence = evidence is ImmutableArray<RepresentationEvidence> { IsDefault: false } shared
            ? shared : evidence is null ? [] : [.. evidence];
        _diagnostics = diagnostics is null ? [] : [.. diagnostics];
        SelectedLocalPath = selectedLocalPath;
    }

    public RepresentationId RepresentationId { get; }
    public HistoryReadiness Readiness { get; }
    public MaterializationFidelity Fidelity { get; }
    public ImmutableArray<RepresentationEvidence> Evidence { get; }
    private readonly ImmutableArray<string> _diagnostics;
    // Preserve the public diagnostic path without retaining the graph or duplicating its
    // entire suffix at every parent. Only a consumer requesting the path pays to flatten it.
    private sealed class Cause(ImmutableArray<string> messages, Cause? next)
    {
        internal ImmutableArray<string> Messages { get; } = messages;
        internal Cause? Next { get; } = next;
    }
    private Cause? DependencyCause { get; init; }
    internal int DirectDiagnosticCount => _diagnostics.Length;

    internal static RepresentationAssessment FromDependency(RepresentationId id, HistoryReadiness readiness,
        MaterializationFidelity fidelity, string reason, RepresentationAssessment dependency)
        => new(id, readiness, fidelity, dependency.Evidence, [reason])
        { DependencyCause = new(dependency._diagnostics, dependency.DependencyCause) };

    public ImmutableArray<string> Diagnostics
    {
        get
        {
            if (DependencyCause is null) return _diagnostics;
            var messages = ImmutableArray.CreateBuilder<string>();
            messages.AddRange(_diagnostics);
            for (var cause = DependencyCause; cause is not null; cause = cause.Next)
                messages.AddRange(cause.Messages);
            return messages.ToImmutable();
        }
    }
    public string? SelectedLocalPath { get; }
    internal string? VerifiedNativeRootPath { get; init; }
}

public sealed record VersionAssessment(
    VersionId VersionId,
    AssessmentDepth Depth,
    MaterializationFidelity RequiredFidelity,
    HistoryReadiness Readiness,
    RepresentationAssessment? Selected,
    ImmutableArray<RepresentationAssessment> Candidates);
