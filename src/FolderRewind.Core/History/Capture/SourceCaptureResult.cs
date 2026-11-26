using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace FolderRewind.History.Capture;

public enum SourceCaptureOutcome
{
    Captured = 0,
    Reused = 1,
    NoChanges = 2,
    Unavailable = 3,
    Failed = 4,
    Canceled = 5,
    Blocked = 6
}

public enum CapturePayloadState
{
    Staged = 0,
    FinalUnverified = 1,
    VerifiedFinal = 2
}

public sealed record CapturePayloadCandidate(
    string AbsolutePath,
    CapturePayloadState State,
    long? ExpectedSize,
    string? ExpectedStorageSha256)
{
    public string FileName => Path.GetFileName(AbsolutePath);
}

public sealed record RepresentationCandidate
{
    public RepresentationCandidate(
        RepresentationId representationId,
        RepresentationKind kind,
        string format,
        IEnumerable<RepresentationId>? dependencyRepresentationIds,
        MaterializationFidelity fidelity,
        string? logicalSha256,
        string? stateFingerprint,
        IEnumerable<KeyValuePair<string, string>>? metadata,
        bool isLegacyBridgeCandidate = false)
    {
        RepresentationId = representationId;
        Kind = kind;
        Format = format;
        DependencyRepresentationIds = dependencyRepresentationIds is null ? [] : [.. dependencyRepresentationIds];
        Fidelity = fidelity;
        LogicalSha256 = logicalSha256;
        StateFingerprint = stateFingerprint;
        Metadata = metadata is null
            ? ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal)
            : metadata.ToImmutableSortedDictionary(StringComparer.Ordinal);
        IsLegacyBridgeCandidate = isLegacyBridgeCandidate;
    }

    public RepresentationId RepresentationId { get; }
    public RepresentationKind Kind { get; }
    public string Format { get; }
    public ImmutableArray<RepresentationId> DependencyRepresentationIds { get; }
    public MaterializationFidelity Fidelity { get; }
    public string? LogicalSha256 { get; }
    public string? StateFingerprint { get; }
    public ImmutableSortedDictionary<string, string> Metadata { get; }
    public bool IsLegacyBridgeCandidate { get; }

    public VersionRepresentation ToFact(VersionId versionId)
    {
        if (IsLegacyBridgeCandidate)
        {
            throw new InvalidOperationException("A Legacy runtime bridge candidate cannot enter Native History.");
        }

        return new VersionRepresentation(
            RepresentationId,
            versionId,
            Kind,
            Format,
            DependencyRepresentationIds,
            Fidelity,
            LogicalSha256,
            StateFingerprint,
            Metadata);
    }
}

public sealed record LocalReplicaCandidate(
    LocalReplicaId LocalReplicaId,
    RepresentationId RepresentationId,
    LocalReplicaLocator Locator,
    CapturePayloadState PayloadState,
    DateTimeOffset CapturedAtUtc);

public sealed record VersionMetadataCandidate
{
    public VersionMetadataCandidate(
        string producerPluginId,
        string schemaId,
        int schemaVersion,
        JsonElement payload)
    {
        ProducerPluginId = producerPluginId;
        SchemaId = schemaId;
        SchemaVersion = schemaVersion;
        Payload = payload.Clone();
    }

    public string ProducerPluginId { get; }
    public string SchemaId { get; }
    public int SchemaVersion { get; }
    public JsonElement Payload { get; }

    public VersionMetadataSnapshot ToSnapshot(SourceVersion version)
        => VersionMetadataSnapshot.Create(version.VersionId, ProducerPluginId, SchemaId, SchemaVersion,
            Payload, version.CreatedAtUtc);
}

public interface ICaptureCleanupHandle
{
    ValueTask CleanupAsync(CancellationToken cancellationToken);
}

// Only the commit authority may reopen cleanup after a publication attempt.
internal interface ICapturePublicationOwnership
{
    void BeginPublication();
    void ConfirmNotCommitted();
}

public interface ICaptureCommitParticipant
{
    Task PrepareCommitAsync(PackId packId, HistoryTransactionId transactionId, CancellationToken token);
    Task HistoryCommittedAsync(CancellationToken token);
    Task CompleteCommitAsync(CancellationToken token);
    Task AbortCommitAsync(CancellationToken token);
    // Ends in-process ownership even when a durable pack still needs replay.
    void EndOperation() { }
}

public sealed record CaptureConcurrencyFence(long WorkspaceRevision, VersionId? BaseVersionId,
    ImmutableArray<MaterializationPolicyUpdateId> PolicyTips);

public sealed record SourceCaptureResult
{
    public SourceCaptureResult(
        SourceId sourceId,
        SourceCaptureOutcome outcome,
        CaptureScope captureScope,
        string? stateFingerprint,
        VersionId? existingVersionId,
        RepresentationCandidate? representationCandidate,
        LocalReplicaCandidate? localReplicaCandidate,
        CapturePayloadCandidate? payloadCandidate,
        long expectedWorkspaceRevision,
        VersionId? expectedBaseVersionId,
        ICaptureCleanupHandle? cleanupHandle,
        IEnumerable<HistoryDiagnostic>? diagnostics,
        IEnumerable<MaterializationPolicyUpdateId>? expectedMaterializationPolicyTipIds = null,
        SourceCaptureBaselineCandidate? baselineCandidate = null,
        EffectiveSourceBoundarySnapshot? effectiveSourceBoundary = null,
        IEnumerable<VersionMetadataCandidate>? versionMetadataCandidates = null)
    {
        SourceId = sourceId;
        Outcome = outcome;
        CaptureScope = captureScope;
        StateFingerprint = stateFingerprint;
        ExistingVersionId = existingVersionId;
        RepresentationCandidate = representationCandidate;
        LocalReplicaCandidate = localReplicaCandidate;
        PayloadCandidate = payloadCandidate;
        ExpectedWorkspaceRevision = expectedWorkspaceRevision;
        ExpectedBaseVersionId = expectedBaseVersionId;
        CleanupHandle = cleanupHandle;
        Diagnostics = diagnostics is null ? [] : [.. diagnostics];
        ExpectedMaterializationPolicyTipIds = expectedMaterializationPolicyTipIds is null
            ? []
            : [.. expectedMaterializationPolicyTipIds];
        BaselineCandidate = baselineCandidate;
        EffectiveSourceBoundary = effectiveSourceBoundary ?? EffectiveSourceBoundarySnapshot.All;
        VersionMetadataCandidates = versionMetadataCandidates is null ? [] : [.. versionMetadataCandidates];
        ValidateShape();
    }

    public SourceId SourceId { get; }
    public SourceCaptureOutcome Outcome { get; }
    public CaptureScope CaptureScope { get; }
    public string? StateFingerprint { get; }
    public VersionId? ExistingVersionId { get; }
    public RepresentationCandidate? RepresentationCandidate { get; }
    public LocalReplicaCandidate? LocalReplicaCandidate { get; }
    public CapturePayloadCandidate? PayloadCandidate { get; }
    public long ExpectedWorkspaceRevision { get; }
    public VersionId? ExpectedBaseVersionId { get; }
    public ICaptureCleanupHandle? CleanupHandle { get; }
    public ImmutableArray<HistoryDiagnostic> Diagnostics { get; }
    public ImmutableArray<MaterializationPolicyUpdateId> ExpectedMaterializationPolicyTipIds { get; }
    public SourceCaptureBaselineCandidate? BaselineCandidate { get; }
    public EffectiveSourceBoundarySnapshot EffectiveSourceBoundary { get; }
    public ImmutableArray<VersionMetadataCandidate> VersionMetadataCandidates { get; }
    public VersionId? ReservedVersionId { get; init; }
    public ICaptureCommitParticipant? CommitParticipant { get; init; }
    public CaptureConcurrencyFence? ConcurrencyFence { get; init; }
    internal WorkspaceSourceDirectory? CapturedDirectory { get; init; }
    internal bool SourceEqualityUnconfirmed { get; init; }

    public SourceCaptureResult WithBaselineCandidate(SourceCaptureBaselineCandidate candidate)
        => new(SourceId, Outcome, CaptureScope, StateFingerprint, ExistingVersionId, RepresentationCandidate,
            LocalReplicaCandidate, PayloadCandidate, ExpectedWorkspaceRevision, ExpectedBaseVersionId, CleanupHandle,
            Diagnostics, ExpectedMaterializationPolicyTipIds, candidate, EffectiveSourceBoundary, VersionMetadataCandidates)
        { ReservedVersionId = ReservedVersionId, CommitParticipant = CommitParticipant, ConcurrencyFence = ConcurrencyFence,
            CapturedDirectory = CapturedDirectory, SourceEqualityUnconfirmed = SourceEqualityUnconfirmed };

    public SourceCaptureResult WithEffectiveSourceBoundary(EffectiveSourceBoundarySnapshot boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        return new SourceCaptureResult(
            SourceId,
            Outcome,
            CaptureScope,
            StateFingerprint,
            ExistingVersionId,
            RepresentationCandidate,
            LocalReplicaCandidate,
            PayloadCandidate,
            ExpectedWorkspaceRevision,
            ExpectedBaseVersionId,
            CleanupHandle,
            Diagnostics,
            ExpectedMaterializationPolicyTipIds,
            BaselineCandidate is null
                ? null
                : BaselineCandidate with { BoundaryFingerprint = boundary.Fingerprint },
            boundary,
            VersionMetadataCandidates) { ReservedVersionId = ReservedVersionId, CommitParticipant = CommitParticipant,
                ConcurrencyFence = ConcurrencyFence, CapturedDirectory = CapturedDirectory, SourceEqualityUnconfirmed = SourceEqualityUnconfirmed };
    }

    public SourceCaptureResult WithVersionMetadata(
        IEnumerable<VersionMetadataCandidate> candidates,
        IEnumerable<HistoryDiagnostic>? diagnostics = null)
        => new(
            SourceId,
            Outcome,
            CaptureScope,
            StateFingerprint,
            ExistingVersionId,
            RepresentationCandidate,
            LocalReplicaCandidate,
            PayloadCandidate,
            ExpectedWorkspaceRevision,
            ExpectedBaseVersionId,
            CleanupHandle,
            Diagnostics.Concat(diagnostics ?? []),
            ExpectedMaterializationPolicyTipIds,
            BaselineCandidate,
            EffectiveSourceBoundary,
            VersionMetadataCandidates.Where(item => CaptureRecaptureState.IsHostCaptureMetadata(item.ProducerPluginId, item.SchemaId))
                .Concat(candidates.Where(item => !CaptureRecaptureState.IsHostCaptureMetadata(item.ProducerPluginId, item.SchemaId))))
        { ReservedVersionId = ReservedVersionId, CommitParticipant = CommitParticipant, ConcurrencyFence = ConcurrencyFence,
            CapturedDirectory = CapturedDirectory, SourceEqualityUnconfirmed = SourceEqualityUnconfirmed };

    // Backup UI 只消费这些便捷投影；Native coordinator 仍以上面的结构化字段为准。
    public bool Success => Outcome is SourceCaptureOutcome.Captured
        or SourceCaptureOutcome.Reused
        or SourceCaptureOutcome.NoChanges
        or SourceCaptureOutcome.Unavailable;
    public bool IsUnavailable => Outcome == SourceCaptureOutcome.Unavailable;
    public string? FileName => PayloadCandidate?.FileName;

    public static SourceCaptureResult NoChanges(
        SourceId sourceId,
        CaptureScope scope,
        long expectedWorkspaceRevision = -1,
        VersionId? expectedBaseVersionId = null,
        string? stateFingerprint = null,
        IEnumerable<MaterializationPolicyUpdateId>? expectedMaterializationPolicyTipIds = null)
        => new(
            sourceId,
            SourceCaptureOutcome.NoChanges,
            scope,
            stateFingerprint,
            null,
            null,
            null,
            null,
            expectedWorkspaceRevision,
            expectedBaseVersionId,
            null,
            [],
            expectedMaterializationPolicyTipIds);

    public static SourceCaptureResult Reused(
        SourceId sourceId,
        CaptureScope scope,
        VersionId existingVersionId,
        long expectedWorkspaceRevision,
        VersionId? expectedBaseVersionId,
        string? stateFingerprint = null,
        IEnumerable<HistoryDiagnostic>? diagnostics = null,
        IEnumerable<MaterializationPolicyUpdateId>? expectedMaterializationPolicyTipIds = null)
        => new(
            sourceId,
            SourceCaptureOutcome.Reused,
            scope,
            stateFingerprint,
            existingVersionId,
            null,
            null,
            null,
            expectedWorkspaceRevision,
            expectedBaseVersionId,
            null,
            diagnostics,
            expectedMaterializationPolicyTipIds);

    public static SourceCaptureResult Unavailable(
        SourceId sourceId,
        CaptureScope scope,
        string? diagnostic = null,
        long expectedWorkspaceRevision = -1,
        VersionId? expectedBaseVersionId = null,
        IEnumerable<MaterializationPolicyUpdateId>? expectedMaterializationPolicyTipIds = null)
        => new(
            sourceId, SourceCaptureOutcome.Unavailable, scope, null, null, null, null, null,
            expectedWorkspaceRevision, expectedBaseVersionId, null,
            string.IsNullOrWhiteSpace(diagnostic)
                ? []
                : [new HistoryDiagnostic("capture.unavailable", HistoryDiagnosticSeverity.Warning, diagnostic)],
            expectedMaterializationPolicyTipIds);

    public static SourceCaptureResult Failed(
        SourceId sourceId,
        CaptureScope scope,
        string? diagnostic = null,
        long expectedWorkspaceRevision = -1,
        VersionId? expectedBaseVersionId = null,
        IEnumerable<MaterializationPolicyUpdateId>? expectedMaterializationPolicyTipIds = null)
        => new(
            sourceId, SourceCaptureOutcome.Failed, scope, null, null, null, null, null,
            expectedWorkspaceRevision, expectedBaseVersionId, null,
            string.IsNullOrWhiteSpace(diagnostic)
                ? []
                : [new HistoryDiagnostic("capture.failed", HistoryDiagnosticSeverity.Error, diagnostic)],
            expectedMaterializationPolicyTipIds);

    public static SourceCaptureResult Blocked(
        SourceId sourceId,
        CaptureScope scope,
        string diagnostic,
        long expectedWorkspaceRevision = -1,
        VersionId? expectedBaseVersionId = null)
        => new(
            sourceId, SourceCaptureOutcome.Blocked, scope, null, null, null, null, null,
            expectedWorkspaceRevision, expectedBaseVersionId, null,
            [new HistoryDiagnostic("capture.blocked_no_exact_baseline", HistoryDiagnosticSeverity.Error, diagnostic)]);

    private void ValidateShape()
    {
        if (Outcome == SourceCaptureOutcome.Captured
            && (RepresentationCandidate is null || LocalReplicaCandidate is null || PayloadCandidate is null))
        {
            throw new ArgumentException("Captured result requires Representation, LocalReplica, and payload candidates.");
        }
        if (Outcome == SourceCaptureOutcome.Reused && ExistingVersionId is null)
        {
            throw new ArgumentException("Reused result requires ExistingVersionId.");
        }
        if (LocalReplicaCandidate is not null
            && RepresentationCandidate is not null
            && LocalReplicaCandidate.RepresentationId != RepresentationCandidate.RepresentationId)
        {
            throw new ArgumentException("LocalReplica candidate must belong to the Representation candidate.");
        }
        if (Outcome != SourceCaptureOutcome.Captured && !VersionMetadataCandidates.IsEmpty)
            throw new ArgumentException("Only a newly captured Version can carry metadata candidates.");
        if (VersionMetadataCandidates
            .GroupBy(item => (item.ProducerPluginId, item.SchemaId, item.SchemaVersion))
            .Any(group => group.Count() > 1))
        {
            throw new ArgumentException("Version metadata candidates contain duplicate semantic identities.");
        }
    }
}
