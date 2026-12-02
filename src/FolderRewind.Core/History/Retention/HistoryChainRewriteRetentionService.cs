using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using System.Linq;
using System;
using System.Collections.Immutable;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Retention;

public sealed class HistoryChainRewriteRetentionService(HistoryRuntime history, RepresentationRuntime engine,
    IHistoryChainRewriteArchiveBackend archive, HistoryRetentionPlanner retention, string backupRoot)
{
    public async Task<HistoryChainRewriteResult> ExecuteAsync(int keepCount, int maximumDeltaDepth,
        HistoryCleanupExecutionMode mode, CancellationToken token = default, ImmutableHashSet<SourceId>? sourceScope = null,
        HistoryRetentionBenefitPolicy benefitPolicy = HistoryRetentionBenefitPolicy.SpaceFirst,
        IProgress<HistoryChainRewriteProgress>? progress = null,
        int? maximumArchives = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (keepCount <= 0) return new(false, false, 0, 0, 0, string.Empty);
        HistoryChainRewritePlan plan;
        var verification = mode == HistoryCleanupExecutionMode.AutomaticPruneOnly && retention.Verification is { ReuseRetentionWitnesses: true } shared
            ? shared : null;
        await using (var lease = await history.MutationGate.EnterAsync(token).ConfigureAwait(false))
        {
            var inventory = await HistoryRetentionInventory.ReadAsync(history, token).ConfigureAwait(false);
            var roots = await retention.PlanAsync(new HistoryRetentionRequest(keepCount, HistoryRetentionOperationRoots.Empty, true) { SourceScope = sourceScope }, inventory, token).ConfigureAwait(false);
            if (!roots.CanExecute) return new(false, false, 0, 0, 0, string.Join(" ", roots.Blockers));
            var graph = inventory.RepresentationById;
            var versions = inventory.VersionById;
            var catalog = inventory.Catalog.Value!;
            if (sourceScope is not null && HistoryCleanupCoordinator.GroupSources(versions, graph, catalog)
                .Any(group => group.Overlaps(sourceScope) && !group.IsSubsetOf(sourceScope)))
                return new(false, false, 0, 0, 0, string.Empty) { ReasonCode = "Deferred" };
            var protectedVersions = roots.ProtectedVersions.Select(v => v.VersionId).ToHashSet();
            var inUse = roots.ProtectedOperationRepresentations.ToHashSet();
            var mergeProtected = history.MergeSessions.ProtectedRepresentations(graph.Values);
            inUse.UnionWith(mergeProtected);
            var dependencies = roots.ProtectedClosures.SelectMany(c => c.DependencyFirstRepresentationIds).ToHashSet();
            var eligible = catalog.Entries.Where(e => IsEligible(e, graph, versions, protectedVersions)
                && (sourceScope is null || sourceScope.Contains(versions[graph[e.RepresentationId].VersionId].SourceId))
                && !inUse.Contains(e.RepresentationId)).ToArray();
            var targets = mode == HistoryCleanupExecutionMode.AutomaticPruneOnly
                ? eligible.Where(e => !dependencies.Contains(e.RepresentationId)).ToArray() : eligible;
            if (targets.Length == 0) return new(false, false, 0, 0, 0, string.Empty)
                { ReasonCode = mode == HistoryCleanupExecutionMode.AutomaticPruneOnly && eligible.Length > 0 ? "NeedsCompaction" : "NoWork" };
            if (mode == HistoryCleanupExecutionMode.AutomaticPruneOnly)
            {
                // Delete descendants before their bases. An arbitrary prefix can leave
                // unselected old deltas referring to a removed base and force a rewrite.
                var order = HistoryRetentionGraph.DependencyFirst(graph, graph.Keys)
                    .Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
                var paths = targets.OrderByDescending(e => order[e.RepresentationId]).Select(e => e.Locator.AbsolutePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(Math.Max(1, maximumArchives ?? HistoryMaintenanceExecution.Current?.BatchSize ?? 64))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                targets = targets.Where(e => paths.Contains(e.Locator.AbsolutePath)).ToArray();
            }
            var request = new HistoryChainRewriteRequest(HistoryChainRewriteOrigin.Retention,
                [.. targets.Select(e => e.LocalReplicaId)], [.. targets.Select(e => graph[e.RepresentationId].VersionId).Distinct()],
                [.. protectedVersions], maximumDeltaDepth, BackupRoot: backupRoot, BenefitPolicy: benefitPolicy)
                { SourceScope = sourceScope, ExecutionMode = mode };
            plan = await new HistoryChainRewritePlanner(history, engine).PlanInsideGateAsync(request, token, verification).ConfigureAwait(false);
        }
        if (!plan.CanExecute) return new(false, false, 0, 0, 0, string.Join(" ", plan.Blockers));
        if (mode == HistoryCleanupExecutionMode.AutomaticPruneOnly && plan.Steps.Length != 0)
            return new(false, false, 0, 0, 0, string.Empty) { ReasonCode = "NeedsCompaction" };
        var executor = new HistoryChainRewriteExecutor(history, engine, archive);
        await using var prepared = await executor.PrepareAsync(plan, progress, token, verification).ConfigureAwait(false);
        return await executor.CommitAsync(prepared, token, progress).ConfigureAwait(false);
    }

    internal static bool IsEligible(LocalReplicaCatalogEntry entry,
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph,
        IReadOnlyDictionary<VersionId, SourceVersion> versions,
        IReadOnlySet<VersionId> protectedVersions)
        => entry.OfflineCache is null && entry.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
            && graph.TryGetValue(entry.RepresentationId, out var r) && !protectedVersions.Contains(r.VersionId)
            && r.Fidelity == MaterializationFidelity.Exact
            && r.Kind is RepresentationKind.CoreFull or RepresentationKind.CoreRolling or RepresentationKind.CoreSmartDelta
            && versions[r.VersionId].BoundaryConfidence == HistoricalBoundaryConfidence.Known;
}
