using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Retention;

internal sealed record HistoryRetentionInventory(IReadOnlyList<SourceVersion> Versions, IReadOnlyList<VersionRepresentation> Representations,
    DeviceLocalStateLoadResult<LocalReplicaCatalog> Catalog, DeviceLocalStateLoadResult<HistoryWorkspace> Workspace)
{
    internal Dictionary<VersionId, SourceVersion> VersionById { get; } = Versions.ToDictionary(v => v.VersionId);
    internal Dictionary<RepresentationId, VersionRepresentation> RepresentationById { get; } = Representations.ToDictionary(r => r.RepresentationId);

    internal static async Task<HistoryRetentionInventory> ReadAsync(HistoryRuntime history, CancellationToken token)
    {
        await history.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
        var versions = history.Query.GetAllVersionsAsync(token);
        var representations = history.Query.GetAllRepresentationsAsync(token);
        var catalog = history.LocalReplicaCatalogStore.LoadAsync(token);
        var workspace = history.WorkspaceStore.LoadAsync(token);
        await Task.WhenAll(versions, representations, catalog, workspace).ConfigureAwait(false);
        return new(await versions.ConfigureAwait(false), await representations.ConfigureAwait(false),
            await catalog.ConfigureAwait(false), await workspace.ConfigureAwait(false));
    }
}

public sealed class HistoryRetentionPlanner
{
    private readonly HistoryRuntime _history;
    private readonly RepresentationRuntime _representations;
    private readonly Func<CancellationToken, Task<IRepresentationEnvironment>> _environmentFactory;
    private readonly IHistoryLocalPayloadStore _payloads;
    private readonly ArchiveRestoreVerificationContext? _verification;
    internal ArchiveRestoreVerificationContext? Verification => _verification;
    internal HistoryRetentionPlanner WithVerification(ArchiveRestoreVerificationContext verification)
        => new(_history, _representations, _environmentFactory, _payloads, verification);

    public HistoryRetentionPlanner(
        HistoryRuntime history,
        RepresentationRuntime representations,
        Func<CancellationToken, Task<IRepresentationEnvironment>> environmentFactory,
        IHistoryLocalPayloadStore payloads,
        ArchiveRestoreVerificationContext? verification = null)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _representations = representations ?? throw new ArgumentNullException(nameof(representations));
        _environmentFactory = environmentFactory ?? throw new ArgumentNullException(nameof(environmentFactory));
        _payloads = payloads ?? throw new ArgumentNullException(nameof(payloads));
        _verification = verification;
    }

    public Task<HistoryRetentionPlan> PlanAsync(
        HistoryRetentionRequest request,
        CancellationToken cancellationToken = default)
        => PlanAsync(request, ImmutableDictionary<VersionId, RepresentationId>.Empty, cancellationToken);

    internal Task<HistoryRetentionPlan> PlanAsync(HistoryRetentionRequest request, HistoryRetentionInventory inventory, CancellationToken token)
        => PlanAsync(request, ImmutableDictionary<VersionId, RepresentationId>.Empty, token, inventory);

    internal async Task<HistoryRetentionPlan> PlanAsync(
        HistoryRetentionRequest request,
        IReadOnlyDictionary<VersionId, RepresentationId> preferredRepresentations,
        CancellationToken cancellationToken, HistoryRetentionInventory? inventory = null)
    {
        inventory ??= await HistoryRetentionInventory.ReadAsync(_history, cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(preferredRepresentations);
        // 每次规划都从 Journal 重建操作根，调用者传 Empty 也不能绕过云保护。
        var cloudRoots = _history.CloudJobs.ProtectedRoots()
            .Concat(HistoryChainRewriteJournalStore.ProtectedRepresentations(_history.Repository.Paths.LocalStateRoot,
                inventory.Catalog.Value));
        request = new HistoryRetentionRequest(request.KeepCount,
            new HistoryRetentionOperationRoots(request.ActiveOperations.Versions, request.ActiveOperations.RepresentationIds.Concat(cloudRoots)),
            request.AllowPostMigrationCleanup) { SourceScope = request.SourceScope };

        var checkpointsTask = _history.Query.GetAllCheckpointsAsync(cancellationToken);
        var runsTask = _history.Query.GetRunsAsync(cancellationToken);
        var branchUpdatesTask = _history.Query.GetAllBranchUpdatesAsync(cancellationToken);
        var annotationsTask = _history.Query.GetAllAnnotationUpdatesAsync(cancellationToken);
        var migrationsTask = _history.Query.GetMigrationRecordsAsync(cancellationToken);
        var safetySnapshotsTask = _history.Query.GetSafetySnapshotsAsync(cancellationToken);
        var safetyReleasesTask = _history.Query.GetSafetySnapshotReleasesAsync(null, cancellationToken);
        await Task.WhenAll(
            checkpointsTask,
            runsTask,
            branchUpdatesTask,
            annotationsTask,
            migrationsTask,
            safetySnapshotsTask,
            safetyReleasesTask).ConfigureAwait(false);

        var checkpoints = checkpointsTask.Result;
        var checkpointMap = checkpoints.ToDictionary(item => item.CheckpointId);
        var runs = runsTask.Result;
        var branchUpdates = branchUpdatesTask.Result;
        var annotations = annotationsTask.Result;
        var versions = inventory.Versions;
        var versionMap = inventory.VersionById;
        var allRepresentations = inventory.Representations;
        var representationMap = inventory.RepresentationById;
        var migrationRecords = migrationsTask.Result;
        var safetyReleases = safetyReleasesTask.Result;
        var catalogLoad = inventory.Catalog;
        var workspaceLoad = inventory.Workspace;
        var blockers = new List<string>();
        var diagnostics = new List<HistoryRetentionDiagnostic>();
        bool InScope(SourceId id) => request.SourceScope is null || request.SourceScope.Contains(id);
        void Block(string code, string detail, VersionId? version = null)
        {
            blockers.Add(detail);
            diagnostics.Add(new(code, detail, version is { } id && versionMap.TryGetValue(id, out var v) ? v.SourceId : null, version));
        }
        var catalog = catalogLoad.Value;
        if (catalogLoad.Status != DeviceLocalStateStatus.Valid)
            Block("CatalogUnavailable", "Local Replica Catalog requires recovery before retention can plan deletion.");
        if (workspaceLoad.Status != DeviceLocalStateStatus.Valid)
            Block("WorkspaceUnavailable", "Workspace must be valid before retention can prove its protection roots.");
        if (migrationRecords.Count > 0
            && !request.AllowPostMigrationCleanup
            && runs.All(run => run.Invocation == BackupInvocationKind.Migration))
        {
            Block("MigrationPending", "Automatic retention waits for a normal Native backup after Legacy migration.");
        }

        var policyTips = new Dictionary<VersionId, ImmutableArray<MaterializationPolicyUpdateId>>();
        var released = new HashSet<VersionId>();
        var updates = (await _history.Query.GetAllMaterializationPolicyUpdatesAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(u => u.VersionId);
        foreach (var version in versions.Where(v => InScope(v.SourceId)))
        {
            var projection = MaterializationPolicyProjection.Project(version.VersionId, updates[version.VersionId]);
            policyTips[version.VersionId] = projection.Tips
                .Select(item => item.UpdateId)
                .OrderBy(item => item.ToString(), StringComparer.Ordinal)
                .ToImmutableArray();
            if (projection.HasExplicitPolicy && projection.EffectiveState == MaterializationPolicyState.Released)
                released.Add(version.VersionId);
        }

        var environment = await _environmentFactory(cancellationToken).ConfigureAwait(false);
        var inspectionCache = new Dictionary<LocalReplicaId, HistoryLocalPayloadInspection>();
        if (catalog is not null)
        {
            foreach (var entry in catalog.Entries)
            {
                if (request.SourceScope is not null && representationMap.TryGetValue(entry.RepresentationId, out var rep)
                    && versionMap.TryGetValue(rep.VersionId, out var owner) && !InScope(owner.SourceId)) continue;
                inspectionCache[entry.LocalReplicaId] = await _payloads.InspectAsync(entry, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var selectionCache = new Dictionary<(VersionId, MaterializationFidelity), Selection?>();
        async Task<Selection?> SelectVersionAsync(
            VersionId versionId,
            MaterializationFidelity requiredFidelity)
        {
            var cacheKey = (versionId, requiredFidelity);
            if (selectionCache.TryGetValue(cacheKey, out var cached)) return cached;
            VersionAssessment assessment;
            try
            {
                assessment = await _representations.AssessVersionAsync(versionId, allRepresentations, environment,
                    AssessmentDepth.Deep, requiredFidelity, cancellationToken, _verification).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Block("AssessmentFailed", error.Message, versionId);
                selectionCache[cacheKey] = null;
                return null;
            }
            var ready = assessment.Candidates
                .Where(item => item.Readiness == HistoryReadiness.Ready
                    && Satisfies(item.Fidelity, requiredFidelity))
                .Select(item =>
                {
                    var representation = representationMap[item.RepresentationId];
                    var closure = BuildDependencyFirstClosure(representation, representationMap);
                    return new Selection(
                        representation,
                        item.Fidelity,
                        closure,
                        EstimateClosureBytes(closure, catalog, inspectionCache));
                })
                .ToArray();
            Selection? selected = null;
            if (preferredRepresentations.TryGetValue(versionId, out var preferredId))
                selected = ready.SingleOrDefault(item => item.Root.RepresentationId == preferredId);
            selected ??= ready
                .OrderBy(item => item.EstimatedBytes ?? long.MaxValue)
                .ThenBy(item => item.Closure.Length)
                .ThenBy(item => item.Root.RepresentationId.ToString(), StringComparer.Ordinal)
                .FirstOrDefault();
            selectionCache[cacheKey] = selected;
            return selected;
        }

        var checkpointReasons = new Dictionary<CheckpointId, HistoryProtectionReason>();
        var versionRoots = new Dictionary<VersionId, ProtectedRoot>();
        void ProtectVersion(
            VersionId versionId,
            HistoryProtectionReason reason,
            MaterializationFidelity requiredFidelity)
        {
            if (versionMap.TryGetValue(versionId, out var scopedVersion) && !InScope(scopedVersion.SourceId)) return;
            if (requiredFidelity == MaterializationFidelity.Unknown)
                throw new ArgumentException("A retention root requires a provable fidelity.", nameof(requiredFidelity));
            if (versionRoots.TryGetValue(versionId, out var existing))
            {
                versionRoots[versionId] = new ProtectedRoot(
                    existing.Reasons | reason,
                    Strongest(existing.RequiredFidelity, requiredFidelity));
            }
            else
            {
                versionRoots[versionId] = new ProtectedRoot(reason, requiredFidelity);
            }
        }
        void ProtectCheckpoint(
            SourceCheckpoint checkpoint,
            HistoryProtectionReason reason,
            MaterializationFidelity requiredFidelity)
        {
            if (!InScope(checkpoint.SourceId)) return;
            checkpointReasons[checkpoint.CheckpointId] = checkpointReasons.GetValueOrDefault(checkpoint.CheckpointId) | reason;
            ProtectVersion(checkpoint.VersionId, reason, requiredFidelity);
        }

        var validBackupRuns = runs
            .Where(run => run.Outcome is BackupRunOutcome.Completed or BackupRunOutcome.Partial)
            .ToDictionary(run => run.RunId);
        var vectors = new HashSet<string>(StringComparer.Ordinal);
        var retainedCheckpointCounts = new Dictionary<SourceId, int>();
        foreach (var checkpoint in checkpoints
                     .Where(item => InScope(item.SourceId) && item.CreatedByRunId is { } runId
                         && validBackupRuns.TryGetValue(runId, out var run)
                         && run.SourceResults.Any(r => r.CheckpointId == item.CheckpointId && r.Outcome == BackupRunSourceOutcome.Captured)
                         && item.IsStructurallyComplete)
                     .OrderByDescending(item => item.CreatedAtUtc)
                     .ThenByDescending(item => item.CheckpointId.ToString(), StringComparer.Ordinal))
        {
            if (retainedCheckpointCounts.GetValueOrDefault(checkpoint.SourceId) >= request.KeepCount) continue;
            var vector = StateVector(checkpoint);
            if (vectors.Contains(vector)) continue;
            if (await SelectVersionAsync(checkpoint.VersionId, MaterializationFidelity.Exact).ConfigureAwait(false) is null) continue;
            vectors.Add(vector);
            ProtectCheckpoint(checkpoint, HistoryProtectionReason.KeepCount, MaterializationFidelity.Exact);
            retainedCheckpointCounts[checkpoint.SourceId] = retainedCheckpointCounts.GetValueOrDefault(checkpoint.SourceId) + 1;
        }

        foreach (var branch in HistoryBranchProjection.Build(branchUpdates))
        {
            if (branch.Tips.Length == 1 && branch.Tips[0].IsDeleted) continue;
            foreach (var tip in branch.Tips)
            {
                if (tip.TargetCheckpointId is { } checkpointId
                    && checkpointMap.TryGetValue(checkpointId, out var checkpoint))
                {
                    ProtectCheckpoint(checkpoint, HistoryProtectionReason.BranchTip, MaterializationFidelity.Exact);
                }
            }
        }

        foreach (var snapshot in safetySnapshotsTask.Result)
        {
            if (safetyReleases.Any(release => release.SnapshotId == snapshot.SnapshotId)) continue;
            foreach (var protectedId in snapshot.CheckpointIds)
            if (checkpointMap.TryGetValue(protectedId, out var checkpoint))
            {
                ProtectCheckpoint(
                    checkpoint,
                    HistoryProtectionReason.SafetySnapshot,
                    MaterializationFidelity.Exact);
            }
            else
            {
                Block("SnapshotCheckpointMissing", $"Active SafetySnapshot {snapshot.SnapshotId} checkpoint is missing.");
            }
        }

        foreach (var group in annotations.GroupBy(item => item.Target))
        {
            if (!HistoryAnnotationProjection.Project(group.Key, group).IsPinned) continue;
            if (group.Key.Kind == HistoryAnnotationTargetKind.Version)
            {
                ProtectVersion(
                    new VersionId(group.Key.TargetId),
                    HistoryProtectionReason.Pin,
                    MaterializationFidelity.Exact);
            }
            else if (group.Key.Kind == HistoryAnnotationTargetKind.Checkpoint
                && checkpointMap.TryGetValue(new CheckpointId(group.Key.TargetId), out var checkpoint))
            {
                ProtectCheckpoint(checkpoint, HistoryProtectionReason.Pin, MaterializationFidelity.Exact);
            }
        }

        if (workspaceLoad.Value is { } workspace)
        {
            foreach (var baseline in workspace.SourceBaselines)
            {
                if (baseline.BaseVersionId is { } versionId)
                    ProtectVersion(versionId, HistoryProtectionReason.Workspace, MaterializationFidelity.Exact);
            }
        }
        foreach (var operation in request.ActiveOperations.Versions)
            ProtectVersion(operation.VersionId, HistoryProtectionReason.ActiveOperation, operation.RequiredFidelity);

        var closures = new List<HistoryRepresentationClosure>();
        foreach (var sessionRoot in _history.MergeSessions.ActiveRoots())
            ProtectVersion(sessionRoot, HistoryProtectionReason.ActiveOperation, MaterializationFidelity.Exact);
        var selections = new Dictionary<VersionId, Selection>();
        foreach (var protectedVersion in versionRoots.OrderBy(item => item.Key.ToString(), StringComparer.Ordinal))
        {
            if (!versionMap.ContainsKey(protectedVersion.Key))
            {
                Block("ProtectedVersionMissing", $"Protected Version {protectedVersion.Key} is missing.", protectedVersion.Key);
                continue;
            }
            var selection = await SelectVersionAsync(
                protectedVersion.Key,
                protectedVersion.Value.RequiredFidelity).ConfigureAwait(false);
            if (selection is null)
            {
                Block("ProtectedVersionUnavailable",
                    released.Contains(protectedVersion.Key)
                        ? $"Protected released Version {protectedVersion.Key} has no Ready local materialization; automatic rehydration is forbidden."
                        : $"Protected Version {protectedVersion.Key} has no Ready {protectedVersion.Value.RequiredFidelity} Representation.", protectedVersion.Key);
                continue;
            }
            selections.Add(protectedVersion.Key, selection);
            closures.Add(new HistoryRepresentationClosure(
                protectedVersion.Key,
                selection.Root.RepresentationId,
                selection.Closure.Select(item => item.RepresentationId).ToImmutableArray(),
                selection.Fidelity,
                released.Contains(protectedVersion.Key),
                selection.EstimatedBytes));
        }

        var operationClosure = new HashSet<RepresentationId>();
        var offline = await _history.Offline.ProtectedAsync(allRepresentations, cancellationToken).ConfigureAwait(false);
        foreach (var representationId in request.ActiveOperations.RepresentationIds)
        {
            if (!representationMap.TryGetValue(representationId, out var representation))
            {
                Block("OperationRepresentationMissing", $"Active operation Representation {representationId} is missing.");
                continue;
            }
            operationClosure.UnionWith(BuildDependencyFirstClosure(representation, representationMap)
                .Select(item => item.RepresentationId));
        }

        var active = operationClosure.ToImmutableHashSet();
        operationClosure.UnionWith(offline);
        var currentProtectedRepresentations = closures
            .SelectMany(item => item.DependencyFirstRepresentationIds)
            .Concat(operationClosure)
            .ToHashSet();
        var representationUseCounts = closures
            .SelectMany(item => item.DependencyFirstRepresentationIds.Distinct())
            .Concat(operationClosure)
            .GroupBy(item => item)
            .ToDictionary(group => group.Key, group => group.Count());
        var compactions = new List<HistoryCompactionPlan>();
        foreach (var pair in selections.OrderBy(item => item.Key.ToString(), StringComparer.Ordinal))
        {
            var selection = pair.Value;
            if (selection.Root.Kind != RepresentationKind.CoreSmartDelta
                || selection.Fidelity != MaterializationFidelity.Exact
                || selection.Closure.Length < 2
                || released.Contains(pair.Key))
            {
                continue;
            }
            long reclaimable = selection.Closure
                .Where(item => representationUseCounts.GetValueOrDefault(item.RepresentationId) == 1)
                .SelectMany(item => catalog?.Entries.Where(entry => entry.RepresentationId == item.RepresentationId && entry.OfflineCache is null) ?? [])
                .Select(entry => inspectionCache.GetValueOrDefault(entry.LocalReplicaId))
                .Where(info => info?.PayloadFileExists == true)
                .Sum(info => info!.Size);
            if (reclaimable <= 0) continue;
            compactions.Add(new HistoryCompactionPlan(
                pair.Key,
                versionMap[pair.Key].SourceId,
                selection.Root.RepresentationId,
                RepresentationId.New(),
                selection.Closure.Select(item => item.RepresentationId).ToImmutableArray(),
                reclaimable));
        }

        var compactedVersions = compactions.Select(item => item.VersionId).ToHashSet();
        var hypotheticalProtected = selections
            .Where(item => !compactedVersions.Contains(item.Key))
            .SelectMany(item => item.Value.Closure)
            .Select(item => item.RepresentationId)
            .Concat(operationClosure)
            .ToHashSet();
        var deletions = new List<HistoryLocalPayloadDeletion>();
        if (blockers.Count == 0 && catalog is not null)
        {
            foreach (var entry in catalog.Entries
                         .Where(item => item.OfflineCache is null && !hypotheticalProtected.Contains(item.RepresentationId))
                         .OrderBy(item => item.LocalReplicaId.ToString(), StringComparer.Ordinal))
            {
                if (representationMap.TryGetValue(entry.RepresentationId, out var experimental)
                    && experimental.Kind == RepresentationKind.PluginArtifact
                    && experimental.RepresentationSpecificMetadata.ContainsKey("nativeArtifactEnvelope")
                    && !NativePluginArtifactBackend.IsSupported(experimental))
                    continue; // Unsupported experiments are preserved for explicit disposition.
                if (representationMap.TryGetValue(entry.RepresentationId, out var legacyRepresentation)
                    && versionMap.TryGetValue(legacyRepresentation.VersionId, out var legacyVersion)
                    && legacyVersion.BoundaryConfidence == HistoricalBoundaryConfidence.Unknown)
                    continue; // Borrowed 1.8 archives stay outside automatic GC, even after the first native backup.
                if (request.SourceScope is not null && (!representationMap.TryGetValue(entry.RepresentationId, out var scopedRepresentation)
                    || !versionMap.TryGetValue(scopedRepresentation.VersionId, out var scopedVersion) || !InScope(scopedVersion.SourceId))) continue;
                var inspection = inspectionCache[entry.LocalReplicaId];
                if (!inspection.CanRemoveRegistration) continue;
                deletions.Add(new HistoryLocalPayloadDeletion(
                    entry.LocalReplicaId,
                    entry.RepresentationId,
                    inspection.ResolvedPath,
                    inspection.Size,
                    currentProtectedRepresentations.Contains(entry.RepresentationId)));
            }
        }

        var protectedArtifactRoots = currentProtectedRepresentations
            .Select(id => representationMap.GetValueOrDefault(id))
            .Where(item => item?.Kind == RepresentationKind.PluginArtifact)
            .Select(item => TryGetArtifactRoot(item!, out var root) ? root : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .OrderBy(id => id)
            .ToImmutableArray();
        var protectedCheckpoints = checkpointReasons
            .OrderBy(item => item.Key.ToString(), StringComparer.Ordinal)
            .Select(item => new HistoryProtectedCheckpoint(item.Key, item.Value))
            .ToImmutableArray();
        var protectedVersions = versionRoots
            .OrderBy(item => item.Key.ToString(), StringComparer.Ordinal)
            .Select(item => new HistoryProtectedVersion(
                item.Key,
                item.Value.Reasons,
                item.Value.RequiredFidelity))
            .ToImmutableArray();
        var fingerprint = Fingerprint(
            request,
            catalog?.CatalogRevision ?? LocalReplicaCatalogStore.MissingRevision,
            workspaceLoad.Value,
            protectedCheckpoints,
            protectedVersions,
            closures,
            operationClosure,
            branchUpdates,
            annotations,
            policyTips,
            allRepresentations,
            catalog) + ":" + _history.CloudJobs.ProtectionFingerprint();
        return new HistoryRetentionPlan(
            HistoryTransactionId.New(),
            request,
            fingerprint,
            catalog?.CatalogRevision ?? LocalReplicaCatalogStore.MissingRevision,
            protectedCheckpoints,
            protectedVersions,
            closures.OrderBy(item => item.VersionId.ToString(), StringComparer.Ordinal).ToImmutableArray(),
            operationClosure.OrderBy(item => item.ToString(), StringComparer.Ordinal).ToImmutableArray(),
            protectedArtifactRoots,
            compactions.ToImmutableArray(),
            deletions.ToImmutableArray(),
            deletions.Sum(item => item.EstimatedBytes),
            blockers.Distinct(StringComparer.Ordinal).ToImmutableArray()) { Diagnostics = [.. diagnostics], OfflineRepresentations = [.. offline], ActiveRepresentations = active };
    }

    private static string StateVector(SourceCheckpoint checkpoint)
        => $"{checkpoint.SourceId}:{checkpoint.VersionId}";

    private static bool Satisfies(MaterializationFidelity actual, MaterializationFidelity required)
        => required == MaterializationFidelity.Exact
            ? actual == MaterializationFidelity.Exact
            : actual is MaterializationFidelity.Exact or MaterializationFidelity.Partial;

    private static MaterializationFidelity Strongest(
        MaterializationFidelity left,
        MaterializationFidelity right)
        => (MaterializationFidelity)Math.Min((int)left, (int)right);

    private static ImmutableArray<VersionRepresentation> BuildDependencyFirstClosure(
        VersionRepresentation root,
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph)
        => HistoryRetentionGraph.DependencyFirst(graph, [root.RepresentationId]).Select(id => graph[id]).ToImmutableArray();

    private static long? EstimateClosureBytes(
        IEnumerable<VersionRepresentation> closure,
        LocalReplicaCatalog? catalog,
        IReadOnlyDictionary<LocalReplicaId, HistoryLocalPayloadInspection> inspections)
    {
        long total = 0;
        foreach (var representation in closure)
        {
            var sizes = (catalog?.Entries ?? [])
                .Where(entry => entry.RepresentationId == representation.RepresentationId)
                .Select(entry => inspections.GetValueOrDefault(entry.LocalReplicaId))
                .Where(info => info?.PayloadFileExists == true)
                .Select(info => info!.Size)
                .ToArray();
            if (sizes.Length > 0)
            {
                total = checked(total + sizes.Min());
                continue;
            }
            if (representation.RepresentationSpecificMetadata.TryGetValue("estimatedBytes", out var text)
                && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var estimate)
                && estimate >= 0)
            {
                total = checked(total + estimate);
                continue;
            }
            return null;
        }
        return total;
    }

    private static bool TryGetArtifactRoot(VersionRepresentation representation, out Guid root)
    {
        root = Guid.Empty;
        return representation.RepresentationSpecificMetadata.TryGetValue(
                PluginArtifactRepresentationHandler.ArtifactRootIdMetadataKey,
                out var value)
            && Guid.TryParse(value, out root)
            && root != Guid.Empty;
    }

    private static string Fingerprint(
        HistoryRetentionRequest request,
        long catalogRevision,
        HistoryWorkspace? workspace,
        IEnumerable<HistoryProtectedCheckpoint> checkpoints,
        IEnumerable<HistoryProtectedVersion> versions,
        IEnumerable<HistoryRepresentationClosure> closures,
        IEnumerable<RepresentationId> operationRepresentations,
        IEnumerable<BranchUpdate> branchUpdates,
        IEnumerable<HistoryAnnotationUpdate> annotations,
        IReadOnlyDictionary<VersionId, ImmutableArray<MaterializationPolicyUpdateId>> policyTips,
        IEnumerable<VersionRepresentation> representations,
        LocalReplicaCatalog? catalog)
    {
        var text = new StringBuilder()
            .Append(request.KeepCount).Append('|')
            .AppendJoin(',', (request.SourceScope?.Select(s => s.ToString()) ?? Enumerable.Empty<string>()).Order(StringComparer.Ordinal)).Append('|')
            .Append(request.AllowPostMigrationCleanup ? '1' : '0').Append('|')
            .Append(catalogRevision).Append('|')
            .Append(workspace?.StateRevision.ToString(CultureInfo.InvariantCulture) ?? "missing").AppendLine();
        foreach (var item in checkpoints) text.Append("c:").Append(item.CheckpointId).Append(':').Append((int)item.Reasons).AppendLine();
        foreach (var item in versions) text.Append("v:").Append(item.VersionId).Append(':')
            .Append((int)item.Reasons).Append(':').Append((int)item.RequiredFidelity).AppendLine();
        foreach (var item in closures.OrderBy(item => item.VersionId.ToString(), StringComparer.Ordinal))
        {
            text.Append("x:").Append(item.VersionId).Append(':').Append(item.SelectedRepresentationId).Append(':')
                .AppendJoin(',', item.DependencyFirstRepresentationIds).AppendLine();
        }
        foreach (var id in operationRepresentations.OrderBy(item => item.ToString(), StringComparer.Ordinal))
            text.Append("o:").Append(id).AppendLine();
        foreach (var tip in HistoryBranchProjection.FindLocalTips(branchUpdates)
                     .OrderBy(item => item.UpdateId.ToString(), StringComparer.Ordinal))
            text.Append("b:").Append(tip.UpdateId).AppendLine();
        foreach (var group in annotations
                     .Where(item => item.AnnotationKind == HistoryAnnotationKind.Pin)
                     .GroupBy(item => item.Target)
                     .OrderBy(item => item.Key.Kind)
                     .ThenBy(item => item.Key.TargetId))
        {
            foreach (var tip in HistoryAnnotationProjection.FindTips(group)
                         .OrderBy(item => item.UpdateId.ToString(), StringComparer.Ordinal))
                text.Append("a:").Append(tip.UpdateId).AppendLine();
        }
        foreach (var pair in policyTips.OrderBy(item => item.Key.ToString(), StringComparer.Ordinal))
            text.Append("p:").Append(pair.Key).Append(':').AppendJoin(',', pair.Value).AppendLine();
        foreach (var representation in representations.OrderBy(item => item.RepresentationId.ToString(), StringComparer.Ordinal))
            text.Append("r:").Append(representation.RepresentationId).AppendLine();
        foreach (var entry in (catalog?.Entries ?? []).OrderBy(item => item.LocalReplicaId.ToString(), StringComparer.Ordinal))
            text.Append("l:").Append(entry.LocalReplicaId).Append(':').Append(entry.RepresentationId).Append(':')
                .Append(entry.Locator.Kind).Append(':').Append(entry.Locator.AbsolutePath).Append(':')
                .Append(entry.Locator.StableRootId).Append(':').Append(entry.Locator.RelativePath).AppendLine();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    private sealed record Selection(
        VersionRepresentation Root,
        MaterializationFidelity Fidelity,
        ImmutableArray<VersionRepresentation> Closure,
        long? EstimatedBytes);

    private sealed record ProtectedRoot(
        HistoryProtectionReason Reasons,
        MaterializationFidelity RequiredFidelity);
}
