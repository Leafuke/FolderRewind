using FolderRewind.History.Domain;
using FolderRewind.History.Index;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Application;

public enum HistoryPresentationReadiness
{
    Ready = 0,
    PreparationRequired = 1,
    PluginOrCredentialRequired = 2,
    Unavailable = 3,
    PayloadReleased = 4,
    MetadataOnly = 5
}

public sealed record TimelineEntrySummary(
    VersionId VersionId,
    RepresentationId? RepresentationId,
    SourceId SourceId,
    DateTimeOffset CreatedAtUtc,
    string DisplayName,
    string? FileName,
    string? LocalPath,
    string Comment,
    bool IsPinned,
    bool IsSuppressed,
    bool IsReleased,
    CaptureScope CaptureScope,
    HistoryPresentationReadiness Readiness,
    MaterializationFidelity Fidelity,
    ImmutableArray<VersionId> ParentVersionIds,
    ImmutableArray<VersionId> ChildVersionIds,
    ImmutableArray<BranchId> BranchIds,
    CheckpointId? BranchableCheckpointId,
    int BranchableCheckpointCount,
    SourceVersionCreationKind CreationKind = SourceVersionCreationKind.Capture,
    CheckpointId? CheckpointId = null, bool IsLocalPayloadMissing = false,
    HistoricalBoundaryConfidence BoundaryConfidence = HistoricalBoundaryConfidence.Known,
    BackupSizeStatistics? SizeStatistics = null, HistoryBackupType BackupType = HistoryBackupType.Unknown);

public sealed record HistorySourceSizeSummary(RepresentationId? RepresentationId, BackupSizeStatistics Statistics,
    HistoryBackupType BackupType = HistoryBackupType.Unknown);

public sealed record CheckpointSummary(
    CheckpointId CheckpointId,
    DateTimeOffset CreatedAtUtc,
    bool IsStructurallyComplete,
    bool IsPinned,
    ImmutableArray<CheckpointSource> Sources);

public sealed record RunSummary(
    RunId RunId,
    DateTimeOffset CompletedAtUtc,
    BackupRunOutcome Outcome,
    bool IsImportant,
    string Comment,
    bool HasPartialCapture,
    ImmutableArray<BackupRunSourceResult> Sources,
    ImmutableArray<BranchId> BranchIds,
    IReadOnlyDictionary<BranchUpdateId, string>? HistoricalBranchNames = null, IReadOnlySet<CheckpointId>? BranchableCheckpointIds = null,
    IReadOnlyDictionary<SourceId, HistorySourceSizeSummary>? SourceSizeStatistics = null);

public sealed record BranchSummary(
    BranchId BranchId,
    string Name,
    ImmutableArray<BranchUpdate> Tips,
    bool IsUnborn,
    bool IsMultiTip,
    bool IsDeleted,
    bool HasNameCollision,
    bool IsActive,
    bool IsWorkspaceAnchoredAtTip,
    bool HasCheckoutTarget,
    bool CanRename,
    bool CanDelete, SourceId SourceId = default);

public sealed record HistoryPresentationSnapshot(
    ImmutableArray<TimelineEntrySummary> Timeline,
    ImmutableArray<CheckpointSummary> Checkpoints,
    ImmutableArray<RunSummary> Runs,
    ImmutableArray<BranchSummary> Branches,
    ImmutableArray<SafetySnapshotProjection> ActiveSafetySnapshots,
    BranchId? ActiveBranchId,
    BranchUpdateId? ActiveBranchUpdateId);

public sealed class HistoryPresentationQueryService
{
    private readonly HistoryRuntime _runtime;
    private readonly Action<string, TimeSpan>? _measure;

    public HistoryPresentationQueryService(HistoryRuntime runtime, Action<string, TimeSpan>? measure = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _measure = measure;
    }

    public Task<HistoryPresentationSnapshot> QueryAsync(SourceId? sourceId = null, bool includeSuppressed = false,
        CancellationToken cancellationToken = default)
        => Task.Run(async () => (await QueryCoreAsync(sourceId, includeSuppressed, cancellationToken).ConfigureAwait(false)).Snapshot, cancellationToken);

    internal async Task<ImmutableArray<TimelineEntrySummary>> QuerySourceCatalogAsync(SourceId source, CancellationToken token)
        => (await QueryCoreAsync(source, false, token, byRun: false, scoped: true, referencesOnly: true)
            .ConfigureAwait(false)).Snapshot.Timeline;

    // Use the same timeline/selection rules, without building unrelated Run/branch/safety views.
    internal Task<(IReadOnlyList<TimelineEntrySummary> Entries, IReadOnlyDictionary<VersionId, string> References)>
        QueryFileReferencesAsync(SourceId sourceId, CancellationToken token = default)
        => Task.Run(async () =>
        {
            var projection = await QueryCoreAsync(sourceId, true, token, byRun: false, scoped: true, referencesOnly: true).ConfigureAwait(false);
            var versions = projection.Versions.Values.Where(v => v.SourceId == sourceId && v.ConfigId == _runtime.ConfigId)
                .ToDictionary(v => v.VersionId);
            var entries = projection.Snapshot.Timeline.Where(e => versions.ContainsKey(e.VersionId))
                .GroupBy(e => e.VersionId).Select(g => g.First()).ToArray();
            return ((IReadOnlyList<TimelineEntrySummary>)entries,
                HistoryVersionFileSelector.CreateReferences(entries, versions, projection.Representations));
        }, token);

    private sealed record Projection(HistoryPresentationSnapshot Snapshot,
        IReadOnlyDictionary<VersionId, SourceVersion> Versions,
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> Representations);

    public Task<HistoryPresentationPage> QueryPageAsync(HistoryPageRequest request, CancellationToken token = default)
        => Task.Run(async () =>
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var revision = _runtime.ChangeFeed.CurrentSequence;
                var snapshot = (await QueryCoreAsync(request.SourceId, false, token, request.ByRun, scoped: true).ConfigureAwait(false)).Snapshot;
                if (revision != _runtime.ChangeFeed.CurrentSequence) continue;
                return HistoryPresentationPager.Page(snapshot, request, revision);
            }
        }, token);

    private async Task<Projection> QueryCoreAsync(
        SourceId? sourceId = null,
        bool includeSuppressed = false,
        CancellationToken cancellationToken = default, bool? byRun = null, bool scoped = false, bool referencesOnly = false)
    {
        // Only standalone profiling callers request timing; normal UI queries do not.
        var timer = _measure is null ? null : Stopwatch.StartNew();
        await _runtime.EnsureIndexCurrentAsync(cancellationToken).ConfigureAwait(false);
        _measure?.Invoke("index-current", timer!.Elapsed);
        timer?.Restart();
        var versions = scoped && sourceId is { } sourceForversions
            ? await _runtime.Index.ReadSourceFactsAsync<SourceVersion>(sourceForversions, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
        var allRepresentations = scoped && sourceId is { } sourceForallRepresentations
            ? await _runtime.Index.ReadSourceFactsAsync<VersionRepresentation>(sourceForallRepresentations, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllRepresentationsAsync(cancellationToken).ConfigureAwait(false);
        var checkpoints = scoped && sourceId is { } sourceForcheckpoints
            ? await _runtime.Index.ReadSourceFactsAsync<SourceCheckpoint>(sourceForcheckpoints, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllCheckpointsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<BackupRun> runs = byRun == false ? [] : await _runtime.Query.GetRunsAsync(cancellationToken).ConfigureAwait(false);
        var annotations = scoped && sourceId is { } sourceForannotations
            ? await _runtime.Index.ReadSourceFactsAsync<HistoryAnnotationUpdate>(sourceForannotations, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllAnnotationUpdatesAsync(cancellationToken).ConfigureAwait(false);
        var branchUpdates = scoped && sourceId is { } sourceForbranchUpdates
            ? await _runtime.Index.ReadSourceFactsAsync<BranchUpdate>(sourceForbranchUpdates, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllBranchUpdatesAsync(cancellationToken).ConfigureAwait(false);
        var migrations = await _runtime.Query.GetMigrationRecordsAsync(cancellationToken).ConfigureAwait(false);
        var policies = scoped && sourceId is { } sourceForpolicies
            ? await _runtime.Index.ReadSourceFactsAsync<MaterializationPolicyUpdate>(sourceForpolicies, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllMaterializationPolicyUpdatesAsync(cancellationToken).ConfigureAwait(false);
        var replicas = scoped && sourceId is { } sourceForreplicas
            ? await _runtime.Index.ReadSourceFactsAsync<StorageReplica>(sourceForreplicas, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllStorageReplicasAsync(cancellationToken).ConfigureAwait(false);
        var lifecycle = scoped && sourceId is { } sourceForlifecycle
            ? await _runtime.Index.ReadSourceFactsAsync<ReplicaLifecycleUpdate>(sourceForlifecycle, cancellationToken).ConfigureAwait(false)
            : await _runtime.Query.GetAllReplicaLifecycleUpdatesAsync(cancellationToken).ConfigureAwait(false);
        var catalog = (await _runtime.LocalReplicaCatalogStore.LoadAsync(cancellationToken).ConfigureAwait(false)).Value;
        var sizeSnapshots = referencesOnly ? [] : await _runtime.Index.GetBackupSizeSnapshotsAsync(sourceId, cancellationToken).ConfigureAwait(false);
        var captureSizes = sizeSnapshots.ToDictionary(item => item.VersionId, BackupSizeMetadata.ReadCapture);
        var captureSizeSnapshots = sizeSnapshots.ToDictionary(item => item.VersionId);
        var workspace = referencesOnly ? null : (await _runtime.WorkspaceStore.LoadAsync(cancellationToken).ConfigureAwait(false)).Value;
        var safetySnapshots = referencesOnly ? [] : await _runtime.Query.GetSafetySnapshotProjectionsAsync(
            activeOnly: true,
            cancellationToken).ConfigureAwait(false);
        _measure?.Invoke("index-query", timer!.Elapsed);
        timer?.Restart();
        var policyGroups = policies.ToLookup(item => item.VersionId);
        var replicaGroups = replicas.ToLookup(item => item.RepresentationId);
        var activeReplicas = lifecycle.GroupBy(item => item.ReplicaId).Where(group =>
        {
            var parents = group.SelectMany(item => item.ParentUpdateIds).ToHashSet();
            return group.Any(item => !parents.Contains(item.UpdateId) && item.State == ReplicaLifecycleState.Active);
        }).Select(group => group.Key).ToHashSet();
        var localPaths = (catalog?.Entries ?? []).Where(item => item.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath)
            .ToLookup(item => item.RepresentationId, item => item.Locator.AbsolutePath);
        var completeCheckpointIds = checkpoints.Where(item => item.IsStructurallyComplete).Select(item => item.CheckpointId).ToHashSet();
        var branchProjection = HistoryBranchProjection.Query(branchUpdates);
        var memberships = HistoryBranchMembershipProjection.Build(branchUpdates, checkpoints);
        var supportIds = migrations.Where(item => item.Visibility == LegacyMigrationVisibility.SupportOnly)
            .Select(item => item.VersionId).ToHashSet();
        var children = versions.SelectMany(item => item.ParentVersionIds.Select(parent => (parent, item.VersionId)))
            .GroupBy(item => item.parent)
            .ToDictionary(group => group.Key, group => group.Select(item => item.VersionId).ToImmutableArray());
        var annotationGroups = annotations.GroupBy(item => item.Target).ToDictionary(group => group.Key, group => group.AsEnumerable());
        var representationGroups = allRepresentations.GroupBy(item => item.VersionId).ToDictionary(group => group.Key, group => group.ToArray());
        var versionScopes = versions.ToDictionary(item => item.VersionId, item => item.CaptureScope);
        var versionMap = versions.ToDictionary(v => v.VersionId);
        var representationMap = allRepresentations.ToDictionary(r => r.RepresentationId);
        var admissionContext = new HistoryExactCheckpointAdmission.EvaluationContext(versionMap, representationMap, cancellationToken);
        var pathCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Exists(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pathCache.TryGetValue(path, out var exists)) pathCache[path] = exists = File.Exists(path) || Directory.Exists(path);
            return exists;
        }
        var availability = new AvailabilityContext(representationMap, (representation, allowRemote) =>
            localPaths[representation.RepresentationId].Any(Exists)
                || (allowRemote && replicaGroups[representation.RepresentationId].Any(r => activeReplicas.Contains(r.ReplicaId))));
        bool Available(VersionRepresentation representation, bool allowRemote)
            => availability.IsAvailable(representation, allowRemote, cancellationToken);
        var dependencySizes = new BackupSizeMetadata.DependencySizeContext(representationMap);
        var versionSizes = new Dictionary<VersionId, HistorySourceSizeSummary>();
        HistorySourceSizeSummary VersionSizes(VersionId id)
        {
            if (versionSizes.TryGetValue(id, out var cached)) return cached;
            var candidates = representationGroups.GetValueOrDefault(id) ?? [];
            var state = Assess(candidates, localPaths, MaterializationPolicyProjection.Project(id, policyGroups[id]), Exists,
                Available);
            var captured = captureSizes.GetValueOrDefault(id) ?? BackupSizeStatistics.Unknown;
            var added = versionMap.TryGetValue(id, out var version) && version.CreationKind == SourceVersionCreationKind.Capture
                ? captured.AddedStoredBytes ?? LocalArchiveSize(state.Representation) : null;
            return versionSizes[id] = new(state.Representation?.RepresentationId,
                new(added, captured.LogicalContentBytes, dependencySizes.GetBytes(state.Representation, cancellationToken)),
                HistoryBackupTypePolicy.Resolve(captureSizeSnapshots.GetValueOrDefault(id), state.Representation));
        }
        long? LocalArchiveSize(VersionRepresentation? representation)
        {
            if (representation?.Kind is not (RepresentationKind.CoreFull or RepresentationKind.CoreSmartDelta
                or RepresentationKind.CoreRolling or RepresentationKind.LegacyArchive)) return null;
            // Display-only fallback for old archives; never publish the current length as a capture fact.
            foreach (var path in localPaths[representation.RepresentationId])
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { return new FileInfo(path).Length; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }
            return null;
        }
        var timeline = new List<TimelineEntrySummary>();
        foreach (var checkpoint in checkpoints.Where(c => byRun != true && c.CreationKind != CheckpointCreationKind.SafetySnapshot
                     && (sourceId is null || c.SourceId == sourceId)))
        {
            if (!versionMap.TryGetValue(checkpoint.VersionId, out var version) || supportIds.Contains(version.VersionId)) continue;
            var target = new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Version, version.VersionId.Value);
            var annotation = HistoryAnnotationProjection.Project(
                target,
                annotationGroups.GetValueOrDefault(target) ?? []);
            if (annotation.IsSuppressed && !includeSuppressed) continue;
            cancellationToken.ThrowIfCancellationRequested();
            var policy = MaterializationPolicyProjection.Project(version.VersionId, policyGroups[version.VersionId]);
            var reps = representationGroups.GetValueOrDefault(version.VersionId) ?? [];
            var state = Assess(reps, localPaths, policy, Exists,
                Available);
            var selected = state.Representation;
            var localPath = state.LocalPath;
            var fileName = selected?.RepresentationSpecificMetadata.GetValueOrDefault("fileName")
                ?? selected?.RepresentationSpecificMetadata.GetValueOrDefault("legacyFileName")
                ?? (localPath is null ? null : Path.GetFileName(localPath));
            var admission = admissionContext.Evaluate(checkpoint, cancellationToken);
            var sizes = referencesOnly ? BackupSizeStatistics.Unknown : VersionSizes(version.VersionId).Statistics;
            if (checkpoint.CreationKind == CheckpointCreationKind.Capture && checkpoint.CreatedByRunId is not null
                && checkpoint.CreatedByRunId != version.CreatedByRunId)
                sizes = new(0, sizes.LogicalContentBytes, sizes.RestoreDependencyBytes);
            timeline.Add(new(
                version.VersionId, selected?.RepresentationId, version.SourceId, checkpoint.CreatedAtUtc,
                version.SourceDescriptorSnapshot.DisplayName, fileName, localPath,
                annotation.EffectiveComment ?? string.Empty, annotation.IsPinned, annotation.IsSuppressed,
                policy.HasExplicitPolicy && policy.EffectiveState == MaterializationPolicyState.Released,
                version.CaptureScope, state.Readiness, state.Fidelity, version.ParentVersionIds,
                children.GetValueOrDefault(version.VersionId, []),
                memberships.CheckpointBranches.GetValueOrDefault(checkpoint.CheckpointId, []),
                admission.IsReady ? checkpoint.CheckpointId : null,
                admission.IsReady ? 1 : 0, checkpoint.CreationKind == CheckpointCreationKind.Merge ? SourceVersionCreationKind.Merge : version.CreationKind, checkpoint.CheckpointId,
                reps.SelectMany(rep => localPaths[rep.RepresentationId]).Any()
                && !reps.SelectMany(rep => localPaths[rep.RepresentationId]).Any(Exists), version.BoundaryConfidence, sizes,
                referencesOnly ? HistoryBackupType.Unknown : VersionSizes(version.VersionId).BackupType));
        }

        if (referencesOnly)
        {
            var entries = timeline.OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.VersionId.ToString(), StringComparer.Ordinal).ToImmutableArray();
            return new(new(entries, [], [], [], [], null, null), versionMap, representationMap);
        }

        var checkpointSummaries = new List<CheckpointSummary>();
        foreach (var checkpoint in checkpoints)
        {
            var target = new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Checkpoint, checkpoint.CheckpointId.Value);
            var projection = HistoryAnnotationProjection.Project(target, annotationGroups.GetValueOrDefault(target) ?? []);
            checkpointSummaries.Add(new(checkpoint.CheckpointId, checkpoint.CreatedAtUtc, checkpoint.IsStructurallyComplete,
                projection.IsPinned, [new(checkpoint.SourceId, checkpoint.SourceDescriptorSnapshot, checkpoint.VersionId,
                    CheckpointSourceDisposition.CarriedForward, checkpoint.EffectiveSourceBoundary)]));
        }
        var historicalBranchNames = branchUpdates.ToDictionary(u => u.UpdateId, u => u.Name);
        var branchableIds = byRun == false ? new HashSet<CheckpointId>()
            : checkpoints.Where(c => admissionContext.Evaluate(c, cancellationToken).IsReady).Select(c => c.CheckpointId).ToHashSet();
        var branchMap = branchUpdates.ToDictionary(item => item.UpdateId);
        var runSummaries = runs.Select(run =>
        {
            var target = new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Run, run.RunId.Value);
            var projection = HistoryAnnotationProjection.Project(target, annotationGroups.GetValueOrDefault(target) ?? []);
            var hasPartialCapture = run.SourceResults.Any(item => item.VersionId is { } versionId
                    && versionScopes.GetValueOrDefault(versionId) == CaptureScope.PartialSource);
            var branchIds = run.SourceResults.Where(r => r.BranchUpdateId is not null)
                .Select(r => branchMap.GetValueOrDefault(r.BranchUpdateId!.Value)?.BranchId)
                .OfType<BranchId>().Distinct().ToImmutableArray();
            var sourceSizes = run.SourceResults.ToDictionary(item => item.SourceId, item =>
            {
                var summary = item.VersionId is { } id ? VersionSizes(id) : new HistorySourceSizeSummary(null, BackupSizeStatistics.Unknown);
                var sizes = summary.Statistics;
                return summary with { Statistics = new(
                    item.Outcome is BackupRunSourceOutcome.Reused or BackupRunSourceOutcome.CarriedForward ? 0
                        : item.Outcome == BackupRunSourceOutcome.Captured ? sizes.AddedStoredBytes : null,
                    sizes.LogicalContentBytes, sizes.RestoreDependencyBytes) };
            });
            return new RunSummary(run.RunId, run.CompletedAtUtc, run.Outcome,
                projection.IsRunImportant, projection.EffectiveComment ?? string.Empty,
                hasPartialCapture, run.SourceResults, branchIds, historicalBranchNames, branchableIds, sourceSizes);
        }).ToImmutableArray();
        var branchSummaries = branchProjection.Branches.Where(branch => !branch.IsDeleted && (sourceId is null || branch.Tips[0].SourceId == sourceId)).Select(branch =>
        {
            var name = branch.Tips.Where(item => !item.IsDeleted).Select(item => item.Name)
                .OrderBy(item => item, StringComparer.Ordinal).FirstOrDefault()
                ?? branch.Tips.FirstOrDefault()?.Name ?? string.Empty;
            bool unborn = branch.Tips.All(item => item.IsUnborn);
            bool canMutate = !branch.IsMultiTip && !branch.IsDeleted;
            bool isActive = workspace?.GetSourceState(branch.Tips[0].SourceId).ActiveBranchId == branch.BranchId;
            bool isWorkspaceAnchoredAtTip = isActive
                && branch.Tips.Length == 1
                && workspace?.GetSourceState(branch.Tips[0].SourceId).ActiveBranchUpdateId == branch.Tips[0].UpdateId;
            return new BranchSummary(branch.BranchId, name, branch.Tips, unborn, branch.IsMultiTip,
                branch.IsDeleted, branch.HasNameCollision,
                isActive,
                isWorkspaceAnchoredAtTip,
                !branch.IsDeleted && !unborn && branch.Tips.Any(item => item.TargetCheckpointId is not null),
                canMutate, canMutate && !isActive, branch.Tips[0].SourceId);
        }).OrderByDescending(branch => branch.IsActive)
            .ThenBy(branch => branch.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(branch => branch.BranchId.ToString(), StringComparer.Ordinal)
            .ToImmutableArray();
        var snapshot = new HistoryPresentationSnapshot(
            timeline.OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.VersionId.ToString(), StringComparer.Ordinal).ToImmutableArray(),
            checkpointSummaries.OrderByDescending(item => item.CreatedAtUtc).ToImmutableArray(),
            runSummaries.OrderByDescending(item => item.CompletedAtUtc).ToImmutableArray(),
            branchSummaries,
            safetySnapshots.ToImmutableArray(),
            sourceId is { } activeSource ? workspace?.GetSourceState(activeSource).ActiveBranchId : null,
            sourceId is { } updateSource ? workspace?.GetSourceState(updateSource).ActiveBranchUpdateId : null);
        _measure?.Invoke("metadata-projection", timer!.Elapsed);
        return new(snapshot, versionMap, representationMap);
    }

    // Query-local facts and completed results only. Remote permission is part of the
    // key: a remote dependency must never make the local-only pass appear ready.
    internal sealed class AvailabilityContext(
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph,
        Func<VersionRepresentation, bool, bool> isPresent)
    {
        private readonly Dictionary<(RepresentationId, bool), bool> _completed = [];
        private sealed class Frame(VersionRepresentation representation, bool present)
        {
            internal VersionRepresentation Representation { get; } = representation;
            internal int NextDependency;
            internal bool Available = present;
        }

        internal bool IsAvailable(VersionRepresentation root, bool allowRemote, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (_completed.TryGetValue((root.RepresentationId, allowRemote), out var known)) return known;
            var present = isPresent(root, allowRemote);
            token.ThrowIfCancellationRequested();
            if (!present || root.DependencyRepresentationIds.IsEmpty)
            {
                _completed.Add((root.RepresentationId, allowRemote), present);
                return present;
            }
            var visiting = new HashSet<RepresentationId> { root.RepresentationId };
            var pending = new Stack<Frame>();
            pending.Push(new(root, present));
            while (pending.TryPeek(out var frame))
            {
                token.ThrowIfCancellationRequested();
                var current = frame.Representation;
                if (!frame.Available || frame.NextDependency == current.DependencyRepresentationIds.Length)
                {
                    pending.Pop();
                    visiting.Remove(current.RepresentationId);
                    _completed.Add((current.RepresentationId, allowRemote), frame.Available);
                    continue;
                }
                var id = current.DependencyRepresentationIds[frame.NextDependency];
                if (!graph.TryGetValue(id, out var dependency)) frame.Available = false;
                else if (_completed.TryGetValue((id, allowRemote), out var available))
                {
                    frame.Available = available;
                    frame.NextDependency++;
                }
                else if (!visiting.Add(id)) frame.Available = false;
                else pending.Push(new(dependency, isPresent(dependency, allowRemote)));
            }
            return _completed[(root.RepresentationId, allowRemote)];
        }
    }

    private static (
        HistoryPresentationReadiness Readiness,
        MaterializationFidelity Fidelity,
        VersionRepresentation? Representation,
        string? LocalPath) Assess(
        IReadOnlyList<VersionRepresentation> representations,
        ILookup<RepresentationId, string> localPaths,
        MaterializationPolicyProjectionResult policy, Func<string, bool> exists,
        Func<VersionRepresentation, bool, bool> available)
    {
        if (representations.Count == 0)
            return (HistoryPresentationReadiness.MetadataOnly, MaterializationFidelity.Unknown, null, null);
        var ordered = representations
            .OrderBy(item => item.Fidelity == MaterializationFidelity.Exact ? 0 : 1)
            .ThenBy(item => item.RepresentationId.ToString(), StringComparer.Ordinal)
            .ToArray();
        foreach (var representation in ordered)
        {
            var localPath = localPaths[representation.RepresentationId].FirstOrDefault(exists);
            if (localPath is not null && available(representation, false))
                return (HistoryPresentationReadiness.Ready, Fidelity(representation), representation, localPath);
        }
        foreach (var representation in ordered)
        {
            if (available(representation, true))
                return (HistoryPresentationReadiness.PreparationRequired, Fidelity(representation), representation,
                    localPaths[representation.RepresentationId].FirstOrDefault(exists));
        }
        var fallback = ordered[0];
        if (ordered.Any(item => item.Kind == RepresentationKind.PluginArtifact))
            return (HistoryPresentationReadiness.PluginOrCredentialRequired, MaterializationFidelity.Unknown, fallback, null);
        if (policy.HasExplicitPolicy && policy.EffectiveState == MaterializationPolicyState.Released)
            return (HistoryPresentationReadiness.PayloadReleased, MaterializationFidelity.Unknown, fallback, null);
        return (HistoryPresentationReadiness.Unavailable,
            representations.Any(item => item.Fidelity == MaterializationFidelity.Partial)
                ? MaterializationFidelity.Partial : MaterializationFidelity.Unknown,
            fallback,
            null);
    }

    private static MaterializationFidelity Fidelity(VersionRepresentation representation)
        => representation.Fidelity;
}

public sealed record HistoryPageCursor(long Revision, string QueryKey, DateTimeOffset Time, string Id);
public sealed record HistoryPageRequest(SourceId? SourceId, bool ByRun, bool Advanced, BranchId? BranchId,
    string Keyword, int PageSize = 100, HistoryPageCursor? Cursor = null,
    IReadOnlyDictionary<BackupRunOutcome, string>? OutcomeNames = null);
public sealed record HistoryPresentationPage(HistoryPresentationSnapshot Snapshot, HistoryPageCursor? Next,
    int TotalCount, int MissingCount, long Revision, bool CursorInvalidated)
{
    public bool HasHistoryInScope { get; init; }
}

public static class HistoryPresentationPager
{
    public static HistoryPresentationPage Page(HistoryPresentationSnapshot snapshot, HistoryPageRequest request, long revision)
    {
        var branch = Services.HistoryPresentationPolicy.ResolveBranch(request.Advanced
            ? Models.HistoryPresentationMode.Advanced : Models.HistoryPresentationMode.Normal, snapshot.Branches, request.BranchId);
        var needle = request.Keyword.Trim();
        var key = $"{request.SourceId}|{request.ByRun}|{request.Advanced}|{branch}|{needle}";
        var invalid = request.Cursor is { } previous && (previous.Revision != revision || previous.QueryKey != key);
        var cursor = invalid ? null : request.Cursor;
        bool Matches(string? value) => value?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true;
        bool After(DateTimeOffset time, string id) => cursor is null || time < cursor.Time
            || (time == cursor.Time && StringComparer.Ordinal.Compare(id, cursor.Id) < 0);
        var size = Math.Clamp(request.PageSize, 1, 100);
        if (request.ByRun)
        {
            var all = snapshot.Runs.Where(r => needle.Length == 0 || Matches(r.Comment)
                || (string.IsNullOrWhiteSpace(r.Comment) && Matches(request.OutcomeNames?.GetValueOrDefault(r.Outcome) ?? r.Outcome.ToString())))
                .OrderByDescending(r => r.CompletedAtUtc).ThenByDescending(r => r.RunId.ToString(), StringComparer.Ordinal).ToArray();
            var rows = all.Where(r => After(r.CompletedAtUtc, r.RunId.ToString())).Take(size + 1).ToArray();
            var page = rows.Take(size).ToImmutableArray();
            var next = rows.Length > size ? new HistoryPageCursor(revision, key, page[^1].CompletedAtUtc, page[^1].RunId.ToString()) : null;
            return new(snapshot with { Timeline = [], Runs = page }, next, all.Length, 0, revision, invalid) { HasHistoryInScope = !snapshot.Runs.IsEmpty };
        }
        string Id(TimelineEntrySummary item) => item.CheckpointId?.ToString() ?? item.VersionId.ToString();
        var names = snapshot.Branches.ToDictionary(b => b.BranchId, b => b.Name);
        var versions = snapshot.Timeline.Where(v => (branch is null || v.BranchIds.Contains(branch.Value))
            && (needle.Length == 0 || Matches(v.Comment) || Matches(string.IsNullOrWhiteSpace(v.Comment) ? v.DisplayName : v.Comment)
                || Matches(v.FileName ?? v.DisplayName) || Matches(string.Join(" · ", v.BranchIds.Select(id => names.GetValueOrDefault(id)).Where(n => !string.IsNullOrWhiteSpace(n))))))
            .OrderByDescending(v => v.CreatedAtUtc).ThenByDescending(Id, StringComparer.Ordinal).ToArray();
        var selected = versions.Where(v => After(v.CreatedAtUtc, Id(v))).Take(size + 1).ToArray();
        var entries = selected.Take(size).ToImmutableArray();
        var continuation = selected.Length > size ? new HistoryPageCursor(revision, key, entries[^1].CreatedAtUtc, Id(entries[^1])) : null;
        return new(snapshot with { Timeline = entries, Runs = [] }, continuation, versions.Length,
            versions.Count(v => v.IsLocalPayloadMissing), revision, invalid)
        { HasHistoryInScope = versions.Length > 0 || snapshot.Timeline.Any(v => branch is null || v.BranchIds.Contains(branch.Value)) };
    }
}
