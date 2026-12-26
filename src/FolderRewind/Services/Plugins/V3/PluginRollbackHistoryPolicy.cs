using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Retention;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins.V3;

internal static class PluginRollbackHistoryPolicy
{
    // History keeps immutable representation records even after a confirmed deletion. An
    // absent ledger entry alone never proves deletion, especially on a cloud-only device.
    internal static async Task<bool> HasCompleteEvidenceAsync(
        HistoryRuntime history, PluginId plugin, IReadOnlySet<Guid> verifiedRoots, CancellationToken token)
    {
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        await history.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
        var graph = await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var missing = new Dictionary<RepresentationId, VersionId>();
        var roots = new HashSet<Guid>();
        foreach (var representation in graph)
        {
            token.ThrowIfCancellationRequested();
            if (representation.Kind != RepresentationKind.PluginArtifact) continue;
            if (!representation.RepresentationSpecificMetadata.TryGetValue("pluginId", out var owner)
                || string.IsNullOrWhiteSpace(owner)) return false;
            if (owner != plugin.Value) continue;
            if (HistoryCloudReplicaValidity.ArtifactRoot(representation) is not { } root || root == Guid.Empty) return false;
            if (verifiedRoots.Contains(root)) continue;
            missing.Add(representation.RepresentationId, representation.VersionId);
            roots.Add(root);
        }
        if (missing.Count == 0) return true;

        var policies = (await history.Query.GetAllMaterializationPolicyUpdatesAsync(token).ConfigureAwait(false))
            .ToLookup(p => p.VersionId);
        var versions = missing.Values.Distinct().ToArray();
        if (versions.Any(version => MaterializationPolicyProjection.Project(version, policies[version])
                .EffectiveState != MaterializationPolicyState.Released)) return false;
        var catalog = await history.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false);
        if (catalog.Status != DeviceLocalStateStatus.Valid || catalog.Value is null
            || catalog.Value.Entries.Any(entry => missing.ContainsKey(entry.RepresentationId))
            || graph.Any(r => r.DependencyRepresentationIds.Any(missing.ContainsKey))) return false;

        history.CloudJobs.RequireKnownProtection();
        if (history.CloudJobs.ProtectedRoots().Any(missing.ContainsKey)
            || history.MergeSessions.ProtectedRepresentations(graph).Any(missing.ContainsKey)
            || HistoryChainRewriteJournalStore.ProtectedNativeRoots(history.Repository.Paths.LocalStateRoot).Any(id => roots.Contains(id.Value))
            || (await history.Offline.ProtectedAsync(graph, token).ConfigureAwait(false)).Any(missing.ContainsKey)) return false;

        var replicas = (await history.Query.GetAllStorageReplicasAsync(token).ConfigureAwait(false))
            .Where(replica => missing.ContainsKey(replica.RepresentationId)).ToArray();
        if (replicas.Length != 0)
        {
            var lifecycle = (await history.Query.GetAllReplicaLifecycleUpdatesAsync(token).ConfigureAwait(false))
                .ToLookup(update => update.ReplicaId);
            foreach (var replica in replicas)
            {
                var updates = lifecycle[replica.ReplicaId];
                var parents = updates.SelectMany(u => u.ParentUpdateIds).ToHashSet();
                var tips = updates.Where(u => !parents.Contains(u.UpdateId)).ToArray();
                if (tips.Length == 0 || tips.Any(t => t.State != ReplicaLifecycleState.Retired)) return false;
            }
        }
        // A later pin, branch tip, workspace baseline or safety snapshot can protect a
        // previously released version again. Reuse the same guard as local deletion.
        try
        {
            foreach (var version in versions)
                await history.MaterializationPolicies.EnsureCanReleaseAsync(version, token).ConfigureAwait(false);
        }
        catch (MaterializationPolicyCommandException) { return false; }
        return true;
    }
}
