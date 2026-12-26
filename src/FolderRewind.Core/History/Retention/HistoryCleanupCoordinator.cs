using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Retention;

/// <summary>The caller owns the configuration operation lease for the complete run.</summary>
public sealed class HistoryCleanupCoordinator(HistoryRuntime history, RepresentationRuntime engine,
    IHistoryChainRewriteArchiveBackend archive, HistoryRetentionPlanner planner, string backupRoot,
    Func<IReadOnlySet<SourceId>, CancellationToken, Task<IReadOnlyList<NativeArtifactCollectionResult>>>? collectArtifacts = null)
{
    public async Task<HistoryCleanupReport?> ExecuteAsync(int keepCount, int maximumDepth,
        HistoryRetentionBenefitPolicy policy, HistoryCleanupExecutionMode mode,
        IProgress<HistoryChainRewriteProgress>? progress = null, CancellationToken token = default,
        IReadOnlyDictionary<string, HistoryCleanupGroupFault>? deferredFaults = null,
        IReadOnlyDictionary<SourceId, HistoryCleanupIssue>? pendingRecovery = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        bool automatic = mode == HistoryCleanupExecutionMode.AutomaticPruneOnly;
        if (keepCount <= 0)
            return await CollectUnlimitedAsync(policy, automatic, deferredFaults, pendingRecovery, token).ConfigureAwait(false);
        var store = new HistoryCleanupReportStore(history.Repository.Paths.LocalStateRoot);
        using var activeRun = store.BeginRun();
        store.RequireAccounting();
        var report = new HistoryCleanupReport { KeepCount = keepCount, Policy = policy, Trigger = automatic ? "Automatic" : "Manual" };
        void Persist()
        {
            try { store.Save(report); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!report.Issues.Any(i => i.Code == "ReportWriteFailed")) report.Issues.Add(new("ReportWriteFailed", ex.Message));
            }
        }
        ArchiveRestoreVerificationContext? verification = null;
        try
        {
            HistoryRetentionInventory inventory;
            HistoryRetentionPlan overview;
            List<ImmutableHashSet<SourceId>> groups;
            HistoryRetentionPlanner retention;
            await using (var lease = await history.MutationGate.EnterAsync(token).ConfigureAwait(false))
            {
                inventory = await HistoryRetentionInventory.ReadAsync(history, token).ConfigureAwait(false);
                if (inventory.Catalog.Status != DeviceLocalStateStatus.Valid || inventory.Workspace.Status != DeviceLocalStateStatus.Valid)
                    throw new InvalidDataException("Local catalog or workspace requires recovery.");
                groups = GroupSources(inventory.VersionById, inventory.RepresentationById, inventory.Catalog.Value!);
                var activeSources = groups.Where(g => deferredFaults?.ContainsKey(GroupId(g)) != true && !g.Any(s => pendingRecovery?.ContainsKey(s) == true))
                    .SelectMany(g => g).ToImmutableHashSet();
                if (automatic && planner.Verification is null)
                    verification = HistoryChainRewriteVerification.Create(inventory.Catalog.Value!.Entries
                        .Where(e => e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath)
                        .Select(e => e.Locator.AbsolutePath).Append(backupRoot), reuseRetentionWitnesses: true);
                retention = verification is null ? planner : planner.WithVerification(verification);
                overview = await retention.PlanAsync(new(keepCount, HistoryRetentionOperationRoots.Empty, true)
                    { SourceScope = activeSources }, inventory, token).ConfigureAwait(false);
            }
            var versions = inventory.VersionById;
            var graph = inventory.RepresentationById;
            var latestNames = inventory.Versions.GroupBy(v => v.SourceId).ToDictionary(g => g.Key,
                g => g.MaxBy(v => v.CreatedAtUtc)!.SourceDescriptorSnapshot.DisplayName);
            foreach (var group in groups)
            {
                string groupId = GroupId(group);
                var rows = group.OrderBy(s => s.ToString(), StringComparer.Ordinal).Select(source => new HistoryCleanupSourceReport
                {
                    SourceId = source.ToString(), GroupId = groupId,
                    Name = latestNames[source]
                }).ToArray();
                report.Sources.AddRange(rows);
            }
            if (!automatic) Persist();
            int completedSources = 0;
            int remainingArchives = Math.Max(1, HistoryMaintenanceExecution.Current?.BatchSize ?? 64);
            if (overview.Diagnostics.Any(d => d.SourceId is null))
                throw new InvalidDataException(string.Join(" ", overview.Diagnostics.Where(d => d.SourceId is null).Select(d => d.Detail)));
            var entriesBySource = inventory.Catalog.Value!.Entries.ToLookup(e => versions[graph[e.RepresentationId].VersionId].SourceId);
            var protectedVersions = overview.ProtectedVersions.Select(v => v.VersionId).ToHashSet();
            var inUse = overview.ProtectedOperationRepresentations.ToHashSet();
            var activeOperations = overview.ActiveRepresentations.Union(history.MergeSessions.ProtectedRepresentations(graph.Values));
            inUse.UnionWith(activeOperations);
            var dependencies = overview.ProtectedClosures.SelectMany(c => c.DependencyFirstRepresentationIds).ToHashSet();
            var reportsByGroup = report.Sources.ToLookup(r => r.GroupId);
            var protectedBySource = overview.ProtectedVersions.Where(v => versions.ContainsKey(v.VersionId)).ToLookup(v => versions[v.VersionId].SourceId);
            var issuesBySource = overview.Diagnostics.ToLookup(d => d.SourceId);
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                string groupId = GroupId(group);
                var rows = reportsByGroup[groupId].ToArray();
                if (deferredFaults?.TryGetValue(groupId, out var fault) == true)
                {
                    foreach (var row in rows) { row.Status = "Blocked"; row.Issues.AddRange(fault.Issues); row.DeferredFault = true; }
                    continue;
                }
                var recoveryIssues = group.Where(s => pendingRecovery?.ContainsKey(s) == true).Select(s => pendingRecovery![s]).Distinct().ToArray();
                if (recoveryIssues.Length > 0)
                {
                    foreach (var row in rows) { row.Status = "Blocked"; row.Issues.AddRange(recoveryIssues); }
                    continue;
                }
                if (automatic && remainingArchives <= 0)
                { foreach (var row in rows) row.Status = "Deferred"; continue; }
                bool stopAfterGroup = false;
                try
                {
                    progress?.Report(new("planning", completedSources, report.Sources.Count));
                    var issues = group.SelectMany(id => issuesBySource[id]).ToArray();
                    foreach (var row in rows)
                    {
                        var source = SourceId.Parse(row.SourceId);
                        row.Before = automatic ? null : await CountReadyAsync(source, token).ConfigureAwait(false);
                        row.After = row.Before;
                        var protectedForSource = protectedBySource[source];
                        row.Recent = protectedForSource.Count(v => v.Reasons.HasFlag(HistoryProtectionReason.KeepCount));
                        var recent = protectedForSource.Where(v => v.Reasons.HasFlag(HistoryProtectionReason.KeepCount)).Select(v => v.VersionId).ToHashSet();
                        var operationIds = entriesBySource[source].Where(e => inUse.Contains(e.RepresentationId)).Select(e => e.RepresentationId).Distinct().ToArray();
                        row.ExtraProtected = protectedForSource.Select(v => v.VersionId).Concat(operationIds.Select(id => graph[id].VersionId))
                            .Distinct().Count(id => !recent.Contains(id));
                        if (operationIds.Any(overview.OfflineRepresentations.Contains)) row.ProtectionReasons.Add("Offline");
                        if (operationIds.Any(activeOperations.Contains)) row.ProtectionReasons.Add("ActiveOperation");
                        if (automatic && entriesBySource[source].Any(e => dependencies.Contains(e.RepresentationId)
                            && !protectedVersions.Contains(graph[e.RepresentationId].VersionId)))
                            row.ProtectionReasons.Add("ChainDependency");
                    }
                    if (issues.Length > 0)
                    {
                        foreach (var row in rows)
                        {
                            row.Status = "Blocked";
                            row.Issues.AddRange(issues.Select(d => new HistoryCleanupIssue(d.Code, d.Detail, d.VersionId?.ToString())));
                        }
                        continue;
                    }
                    if (automatic)
                    {
                        var candidates = group.SelectMany(source => entriesBySource[source])
                            .Where(e => HistoryChainRewriteRetentionService.IsEligible(e, graph, versions, protectedVersions))
                            .Select(e => e.RepresentationId).Where(id => !inUse.Contains(id)).ToArray();
                        if (candidates.All(dependencies.Contains))
                        {
                            foreach (var row in rows)
                            {
                                var needsChain = candidates.Any(id => versions[graph[id].VersionId].SourceId.ToString() == row.SourceId);
                                row.Status = needsChain ? "NeedsCompaction" : "NoWork";
                            }
                            continue;
                        }
                    }
                    var result = await new HistoryChainRewriteRetentionService(history, engine, archive, retention, backupRoot)
                        .ExecuteAsync(keepCount, maximumDepth, mode, token, group, policy, progress, maximumArchives: remainingArchives).ConfigureAwait(false);
                    remainingArchives -= result.DeletedArchives;
                    // Record committed totals even if later optional counts are canceled.
                    rows[0].CreatedBytes = result.CreatedBytes;
                    rows[0].ReclaimedBytes = result.ReclaimedBytes;
                    rows[0].DeletedArchives = result.DeletedArchives;
                    foreach (var row in rows)
                    {
                        if (result.Committed) row.After = null;
                        row.Status = result.Committed ? result.CleanupPending ? "CleanupPending" : "Completed"
                            : result.ReasonCode is "Deferred" or "NeedsCompaction" ? result.ReasonCode
                            : result.ReasonCode == "NoSpaceBenefit" ? "NoSpaceBenefit" : string.IsNullOrEmpty(result.Diagnostic) ? "NoWork" : "Blocked";
                        if (!string.IsNullOrEmpty(result.Diagnostic)) row.Issues.Add(new(
                            result.ReasonCode.Length > 0 ? result.ReasonCode : "Blocked", result.Diagnostic));
                    }
                    Persist();
                    if (automatic && result.CleanupPending && !result.RecoveryRequired)
                        foreach (var row in rows)
                        {
                            row.Status = "Blocked";
                            row.Issues.Clear();
                            row.Issues.Add(new(result.ReasonCode == "SharedArchiveProtected" ? result.ReasonCode : "ReclamationBlocked"));
                        }
                    if (result.RecoveryRequired)
                    {
                        stopAfterGroup = true;
                        report.Issues.Add(new("RecoveryRequired", result.Diagnostic));
                        foreach (var pending in report.Sources.Where(r => r.Status == "Pending"))
                        {
                            pending.Status = "Blocked";
                            pending.Issues.Add(new("RecoveryRequired"));
                        }
                    }
                    foreach (var row in rows)
                    {
                        if (stopAfterGroup) { row.After = null; continue; }
                        if (automatic) continue;
                        row.After = null;
                        var source = SourceId.Parse(row.SourceId);
                        if (collectArtifacts is null) row.After = await CountReadyAsync(source, token).ConfigureAwait(false);
                        var local = (await history.LocalReplicaCatalogStore.LoadAsync().ConfigureAwait(false)).Value!;
                        var currentGraph = (await history.Query.GetAllRepresentationsAsync().ConfigureAwait(false)).ToDictionary(r => r.RepresentationId);
                        if (local.Entries.Any(e => currentGraph.TryGetValue(e.RepresentationId, out var r) && versions.TryGetValue(r.VersionId, out var v)
                            && v.SourceId == source && !protectedVersions.Contains(v.VersionId)
                            && (v.BoundaryConfidence != HistoricalBoundaryConfidence.Known || r.Fidelity != MaterializationFidelity.Exact
                                || (r.Kind is not (RepresentationKind.CoreFull or RepresentationKind.CoreRolling or RepresentationKind.CoreSmartDelta)
                                    && !NativePluginArtifactBackend.IsSupported(r))
                                || e.Locator.Kind != LocalReplicaLocatorKind.ControlledAbsolutePath)))
                        {
                            row.Issues.Add(new("UnsupportedArchive"));
                            if (row.Status is "NoWork" or "Completed") row.Status = "Incomplete";
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    foreach (var row in rows)
                    {
                        if (row.Status is "Completed" or "CleanupPending") row.Issues.Add(new("AssessmentFailed", ex.Message));
                        else
                        {
                            row.Status = "Blocked";
                            row.Issues.Add(new(ex is HistoryStorageConflictException ? "SharedArchiveProtected" : ex is IOException ? "StorageFailure" : "Blocked", ex.Message));
                        }
                    }
                }
                finally
                {
                    completedSources += rows.Length;
                    if (!automatic) Persist();
                }
                if (stopAfterGroup) break;
            }
            // Keep every registered root of a blocked group when collecting the shared Native store.
            if (collectArtifacts is not null && report.Issues.Count == 0)
            {
                var excluded = report.Sources.Where(s => s.Status is "Blocked" or "Incomplete" or "Deferred" or "CleanupPending")
                    .Select(s => SourceId.Parse(s.SourceId)).ToHashSet();
                foreach (var group in groups)
                    if (!group.SelectMany(id => entriesBySource[id]).Any(e => NativePluginArtifactBackend.IsSupported(graph[e.RepresentationId])
                        && !protectedVersions.Contains(graph[e.RepresentationId].VersionId) && !inUse.Contains(e.RepresentationId)
                        && !dependencies.Contains(e.RepresentationId)))
                        excluded.UnionWith(group);
                var collections = await collectArtifacts(excluded, token).ConfigureAwait(false);
                if (collections.Count > 0)
                {
                    (report, _) = await store.AccountCollectionsAsync(report, collections).ConfigureAwait(false);
                }
                if (!automatic)
                    foreach (var row in report.Sources)
                        row.After = await CountReadyAsync(SourceId.Parse(row.SourceId), token).ConfigureAwait(false);
            }
            report.Status = report.Sources.Any(r => r.Status is "Blocked" or "Incomplete" or "NoSpaceBenefit" or "CleanupPending")
                ? report.Sources.Any(r => r.Status == "Completed") ? "Partial" : "Incomplete"
                : report.Sources.Any(r => r.Status == "Deferred") ? "CleanupPending"
                : report.Sources.Any(r => r.Status == "NeedsCompaction") ? "NeedsCompaction"
                : report.Sources.Any(r => r.Status == "Completed") ? "Completed" : "NoWork";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { report.Status = "Canceled"; }
        catch (Exception ex)
        { report.Status = "Incomplete"; report.Issues.Add(new("GlobalStateUnavailable", ex.Message)); }
        finally { verification?.Dispose(); }
        foreach (var row in report.Sources.Where(r => r.Status == "Pending")) row.Status = report.Status == "Canceled" ? "Canceled" : "Interrupted";
        report.FinishedAtUtc = DateTimeOffset.UtcNow;
        Persist();
        return report;
    }

    private async Task<HistoryCleanupReport?> CollectUnlimitedAsync(HistoryRetentionBenefitPolicy policy, bool automatic,
        IReadOnlyDictionary<string, HistoryCleanupGroupFault>? deferredFaults,
        IReadOnlyDictionary<SourceId, HistoryCleanupIssue>? pendingRecovery, CancellationToken token)
    {
        var orphans = await CollectOrphansOnlyAsync(policy, automatic, token).ConfigureAwait(false);
        if (pendingRecovery?.Count is not > 0 && deferredFaults?.Count is not > 0) return orphans;
        // Unlimited retention can still have a committed reclamation to finish.
        var outstanding = HistoryChainRewriteJournalStore.PendingRetiredRepresentations(history.Repository.Paths.LocalStateRoot);
        var graph = await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var owners = (await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false)).ToDictionary(v => v.VersionId);
        var pending = graph.Where(r => outstanding.Contains(r.RepresentationId)).Select(r => owners[r.VersionId].SourceId).ToHashSet();
        if (pending.Count == 0) return orphans;
        orphans ??= new() { Trigger = automatic ? "Automatic" : "Manual", Policy = policy, FinishedAtUtc = DateTimeOffset.UtcNow };
        var catalog = (await history.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value
            ?? throw new InvalidDataException("Local catalog requires recovery.");
        foreach (var group in GroupSources(owners, graph.ToDictionary(r => r.RepresentationId), catalog).Where(g => g.Overlaps(pending)))
        {
            var id = GroupId(group);
            var issues = group.Where(s => pendingRecovery?.ContainsKey(s) == true).Select(s => pendingRecovery![s]).Distinct().ToList();
            var deferred = deferredFaults?.TryGetValue(id, out _) == true;
            if (deferred) issues.AddRange(deferredFaults![id].Issues);
            if (issues.Count == 0) continue;
            foreach (var source in group)
            {
                var row = orphans.Sources.FirstOrDefault(s => s.SourceId == source.ToString());
                if (row == null)
                {
                    row = new() { SourceId = source.ToString(), Name = owners.Values.First(v => v.SourceId == source).SourceDescriptorSnapshot.DisplayName };
                    orphans.Sources.Add(row);
                }
                row.GroupId = id; row.Status = "Blocked"; row.DeferredFault = deferred; row.Issues.AddRange(issues);
            }
        }
        orphans.Status = orphans.Sources.Any(s => s.Status == "Blocked") ? "Incomplete" : "Completed";
        new HistoryCleanupReportStore(history.Repository.Paths.LocalStateRoot).Save(orphans);
        return orphans;
    }

    private async Task<HistoryCleanupReport?> CollectOrphansOnlyAsync(HistoryRetentionBenefitPolicy policy, bool automatic, CancellationToken token)
    {
        if (collectArtifacts is null) return null;
        var reports = new HistoryCleanupReportStore(history.Repository.Paths.LocalStateRoot);
        reports.RequireAccounting();
        var collections = await collectArtifacts(ImmutableHashSet<SourceId>.Empty, token).ConfigureAwait(false);
        if (collections.Count == 0) return null;
        var report = new HistoryCleanupReport { KeepCount = 0, Policy = policy, Trigger = automatic ? "Automatic" : "Manual",
            Status = "Completed", FinishedAtUtc = DateTimeOffset.UtcNow };
        var versions = await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false);
        var result = await reports.AccountCollectionsAsync(report, collections, source =>
            versions.LastOrDefault(v => v.SourceId == source)?.SourceDescriptorSnapshot.DisplayName ?? source.ToString()).ConfigureAwait(false);
        return result.Report;
    }

    public static List<ImmutableHashSet<SourceId>> GroupSources(IReadOnlyDictionary<VersionId, SourceVersion> versions,
        IReadOnlyDictionary<RepresentationId, VersionRepresentation> graph, LocalReplicaCatalog catalog)
    {
        var parents = versions.Values.Select(v => v.SourceId).Distinct().ToDictionary(s => s, s => s);
        SourceId Find(SourceId s)
        {
            var root = s;
            while (parents[root] != root) root = parents[root];
            while (parents[s] != s) { var next = parents[s]; parents[s] = root; s = next; }
            return root;
        }
        SourceId Owner(RepresentationId id) => graph.TryGetValue(id, out var r) && versions.TryGetValue(r.VersionId, out var v)
            ? v.SourceId : throw new InvalidDataException("An archive dependency has no provable source owner.");
        void Union(SourceId a, SourceId b) => parents[Find(a)] = Find(b);
        _ = HistoryRetentionGraph.DependencyFirst(graph, graph.Keys);
        foreach (var r in graph.Values)
        {
            var owner = Owner(r.RepresentationId);
            // Validates missing references and cycles before allowing any scoped deletion.
            foreach (var id in r.DependencyRepresentationIds) Union(owner, Owner(id));
        }
        foreach (var entry in catalog.Entries) _ = Owner(entry.RepresentationId);
        foreach (var shared in catalog.Entries.GroupBy(e => e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
                     ? Path.GetFullPath(e.Locator.AbsolutePath) : $"{e.Locator.Kind}:{e.Locator.StableRootId}:{e.Locator.RelativePath}", StringComparer.OrdinalIgnoreCase))
            foreach (var entry in shared) Union(Owner(shared.First().RepresentationId), Owner(entry.RepresentationId));
        return parents.Keys.ToArray().GroupBy(Find).Select(g => g.ToImmutableHashSet()).OrderBy(g => g.Min(s => s.ToString()), StringComparer.Ordinal).ToList();
    }

    private async Task<int> CountReadyAsync(SourceId source, CancellationToken token)
    {
        var graph = await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var catalog = (await history.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value!;
        var environment = new RepresentationEnvironment(catalog.Entries, [], []);
        int count = 0;
        foreach (var version in (await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false)).Where(v => v.SourceId == source))
            if ((await engine.AssessVersionAsync(version.VersionId, graph, environment, AssessmentDepth.Deep, MaterializationFidelity.Exact, token).ConfigureAwait(false)).Readiness == HistoryReadiness.Ready) count++;
        return count;
    }

    internal static string GroupId(IEnumerable<SourceId> group)
        => string.Join(",", group.Select(s => s.ToString()).Order(StringComparer.Ordinal));

}
