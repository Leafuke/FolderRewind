using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using System.Linq;
using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Retention;

public sealed class HistoryChainRewriteRetentionService(HistoryRuntime history, RepresentationRuntime engine,
    IHistoryChainRewriteArchiveBackend archive, HistoryRetentionPlanner retention, string backupRoot)
{
    public async Task<HistoryChainRewriteResult> ExecuteAsync(int keepCount, int maximumDeltaDepth,
        CancellationToken token = default, ImmutableHashSet<SourceId>? sourceScope = null,
        HistoryRetentionBenefitPolicy benefitPolicy = HistoryRetentionBenefitPolicy.SpaceFirst,
        IProgress<HistoryChainRewriteProgress>? progress = null,
        HistoryCleanupExecutionMode mode = HistoryCleanupExecutionMode.ManualRewrite,
        HistoryRetentionPlan? evaluatedRoots = null, string? expectedState = null, int? maximumArchives = null)
    {
        if (keepCount <= 0) return new(false, false, 0, 0, 0, string.Empty);
        HistoryChainRewritePlan plan;
        var verification = mode == HistoryCleanupExecutionMode.AutomaticPruneOnly && retention.Verification is { ReuseRetentionWitnesses: true } shared
            ? shared : null;
        await using (var lease = await history.MutationGate.EnterAsync(token).ConfigureAwait(false))
        {
            var roots = evaluatedRoots is not null && expectedState is not null
                && expectedState == await HistoryChainRewritePlanner.FingerprintAsync(history, token).ConfigureAwait(false)
                ? evaluatedRoots
                : await retention.PlanAsync(new HistoryRetentionRequest(keepCount, HistoryRetentionOperationRoots.Empty, true) { SourceScope = sourceScope }, token).ConfigureAwait(false);
            if (!roots.CanExecute) return new(false, false, 0, 0, 0, string.Join(" ", roots.Blockers));
            var graph = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(r => r.RepresentationId);
            var versions = (await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false)).ToDictionary(v => v.VersionId);
            var catalog = (await history.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value!;
            if (sourceScope is not null && HistoryCleanupCoordinator.GroupSources(versions, graph, catalog)
                .Any(group => group.Overlaps(sourceScope) && !group.IsSubsetOf(sourceScope)))
                throw new InvalidOperationException("Source dependencies changed; restart cleanup.");
            var protectedVersions = roots.ProtectedVersions.Select(v => v.VersionId).ToHashSet();
            var protectedIds = roots.ProtectedOperationRepresentations.ToHashSet();
            protectedIds.UnionWith(history.MergeSessions.ProtectedRepresentations(graph.Values.ToArray()));
            if (mode == HistoryCleanupExecutionMode.AutomaticPruneOnly)
                protectedIds.UnionWith(roots.ProtectedClosures.SelectMany(c => c.DependencyFirstRepresentationIds));
            var eligible = catalog.Entries.Where(e => e.OfflineCache is null && e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
                && graph.TryGetValue(e.RepresentationId, out var r) && (sourceScope is null || sourceScope.Contains(versions[r.VersionId].SourceId))
                && !protectedVersions.Contains(r.VersionId) && r.Fidelity == MaterializationFidelity.Exact
                && r.Kind is RepresentationKind.CoreFull or RepresentationKind.CoreRolling or RepresentationKind.CoreSmartDelta
                && versions[r.VersionId].BoundaryConfidence == HistoricalBoundaryConfidence.Known).ToArray();
            var targets = eligible.Where(e => e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
                && !protectedIds.Contains(e.RepresentationId) && graph.TryGetValue(e.RepresentationId, out var r)
                && (sourceScope is null || sourceScope.Contains(versions[r.VersionId].SourceId))
                && !protectedVersions.Contains(r.VersionId) && r.Fidelity == MaterializationFidelity.Exact
                && r.Kind is RepresentationKind.CoreFull or RepresentationKind.CoreRolling or RepresentationKind.CoreSmartDelta
                && versions[r.VersionId].BoundaryConfidence == HistoricalBoundaryConfidence.Known).ToArray();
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
}
