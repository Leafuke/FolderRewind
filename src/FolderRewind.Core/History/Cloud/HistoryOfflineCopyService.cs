using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Index;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Cloud;

internal sealed record HistoryOfflineCopyPlan(SourceVersion Version, VersionRepresentation Selected,
    ImmutableArray<VersionRepresentation> Closure, ImmutableArray<RecoveryPayloadPreview> Missing)
{
    internal MaterializationFidelity Fidelity { get; init; } = HistoryRecoveryPreview.FidelityFor(Version);
    internal long? EstimatedBytes => Missing.Any(item => item.DownloadBytes is null)
        ? null : Missing.Aggregate(0L, (total, item) => checked(total + item.DownloadBytes!.Value));
}

internal sealed class HistoryOfflineCopyService(HistoryRuntime history, RepresentationRuntime representations,
    Func<CancellationToken, Task<IRepresentationEnvironment>> environmentFactory,
    Func<VersionRepresentation, string, bool, CancellationToken, Task<bool>>? verifyNativeStorage = null)
{
    internal async Task<HistoryOfflineCopyPlan?> PreviewAsync(VersionId versionId, CancellationToken token,
        RepresentationId? selectedId = null, MaterializationFidelity? requestedFidelity = null)
    {
        var version = await history.Query.GetVersionAsync(versionId, token).ConfigureAwait(false);
        if (version is null) return null;
        var graph = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
        var environment = await environmentFactory(token).ConfigureAwait(false);
        var fidelity = requestedFidelity ?? HistoryRecoveryPreview.FidelityFor(version);
        var assessment = await representations.AssessVersionAsync(versionId, graph.Values.ToArray(),
            environment, AssessmentDepth.Fast, fidelity, token).ConfigureAwait(false);
        var exactChoice = selectedId ?? history.Offline.Read().Pins.SingleOrDefault(pin => pin.VersionId == versionId)?.RepresentationId;
        var selected = assessment.Selected?.RepresentationId;
        // Native bytes remain useful when a matching plugin or password is unavailable on this device.
        var candidates = graph.Values.Where(value => value.VersionId == versionId && Satisfies(value.Fidelity, fidelity))
            .Where(value => exactChoice is { } id ? value.RepresentationId == id
                : value.Kind != RepresentationKind.PluginArtifact || NativePluginArtifactBackend.IsSupported(value))
            .OrderByDescending(value => value.RepresentationId == selected).ThenBy(value => value.RepresentationId.Value);
        foreach (var candidate in candidates)
        {
            var closure = HistoryRetentionGraph.DependencyFirst(graph, [candidate.RepresentationId]).Select(key => graph[key]).ToImmutableArray();
            var missing = ImmutableArray.CreateBuilder<RecoveryPayloadPreview>();
            bool retrievable = true;
            foreach (var item in closure)
            {
                if (await HasStorageAsync(item, environment, verifyHash: false, token).ConfigureAwait(false)) continue;
                if (!CloudReplicas(item, environment).Any()) { retrievable = false; break; }
                missing.Add(new(item.RepresentationId, Estimate(item, environment)));
            }
            if (retrievable) return new(version, candidate, closure, missing.ToImmutable()) { Fidelity = fidelity };
        }
        return null;
    }

    internal async Task<HistoryOfflineStatus> PrepareAsync(HistoryOfflineCopyPlan plan, bool? persistPin,
        Func<SourceId, VersionRepresentation, CancellationToken, Task> download, CancellationToken token)
    {
        using var held = await history.Offline.BeginPreparationAsync(plan.Version.SourceId, plan.Version.VersionId,
            plan.Selected.RepresentationId, plan.Closure.Select(value => value.RepresentationId).ToArray(), persistPin, token).ConfigureAwait(false);
        var environment = await environmentFactory(token).ConfigureAwait(false);
        foreach (var item in plan.Closure)
        {
            token.ThrowIfCancellationRequested();
            if (!await HasStorageAsync(item, environment, verifyHash: true, token).ConfigureAwait(false))
            {
                var version = await history.Query.GetVersionAsync(item.VersionId, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("A required version is missing.");
                await download(version.SourceId, item, token).ConfigureAwait(false);
            }
        }
        var current = await environmentFactory(token).ConfigureAwait(false);
        // Supply the exact closure to prevent a different alternate representation from certifying this pin.
        var assessed = await representations.AssessVersionAsync(plan.Version.VersionId, plan.Closure,
            current, AssessmentDepth.Deep, plan.Fidelity, token).ConfigureAwait(false);
        var status = assessed is { Readiness: HistoryReadiness.Ready, Selected: { } ok }
            && ok.RepresentationId == plan.Selected.RepresentationId ? HistoryOfflineStatus.Ready : HistoryOfflineStatus.FilesPresent;
        if (status == HistoryOfflineStatus.FilesPresent)
        {
            foreach (var item in plan.Closure)
                if (!await HasStorageAsync(item, current, verifyHash: true, token).ConfigureAwait(false))
                { status = HistoryOfflineStatus.Pending; break; }
            if (status == HistoryOfflineStatus.FilesPresent) status = DetermineVerificationBlocker(assessed);
        }
        if (persistPin.HasValue || history.Offline.Read().Pins.Any(pin => pin.VersionId == plan.Version.VersionId))
            await history.Offline.RecordStatusAsync(plan.Version.VersionId, plan.Selected.RepresentationId, status, token).ConfigureAwait(false);
        return status;
    }

    private static HistoryOfflineStatus DetermineVerificationBlocker(VersionAssessment assessed)
    {
        var details = assessed.Candidates.SelectMany(candidate => candidate.Diagnostics.Concat(candidate.Evidence.Select(item => item.Detail))).ToArray();
        if (details.Any(detail => detail.Contains("credential is unavailable", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("wrong password", StringComparison.OrdinalIgnoreCase))) return HistoryOfflineStatus.PasswordRequired;
        if (details.Any(detail => detail is "Required plugin is inactive." or "Required plugin is unavailable."
            or "Installed provider cannot read the protected format." or "Materializer unavailable.")) return HistoryOfflineStatus.PluginRequired;
        return HistoryOfflineStatus.FilesPresent;
    }

    private static bool Satisfies(MaterializationFidelity actual, MaterializationFidelity requested)
        => actual == MaterializationFidelity.Exact || actual == requested;

    private async Task<bool> HasStorageAsync(VersionRepresentation representation, IRepresentationEnvironment environment,
        bool verifyHash, CancellationToken token)
    {
        foreach (var candidate in environment.GetLocalCandidates(representation.RepresentationId)
            .Where(value => value.Availability == ReplicaAvailabilityObservation.Available && value.ResolvedPath is not null))
        {
            if (representation.Kind == RepresentationKind.PluginArtifact)
            {
                if (verifyNativeStorage is not null
                    && await verifyNativeStorage(representation, candidate.ResolvedPath!, verifyHash, token).ConfigureAwait(false)) return true;
                continue;
            }
            if (!File.Exists(candidate.ResolvedPath)) continue;
            var hash = representation.RepresentationSpecificMetadata.GetValueOrDefault("storageSha256") ?? candidate.Entry.OfflineCache?.StorageSha256;
            if (hash is null || !verifyHash) return true; // Deep assessment also covers legacy local payloads without storage facts.
            try
            {
                var facts = await HistoryReplicaRecoveryService.ReadFileFactsAsync(candidate.ResolvedPath!, token).ConfigureAwait(false);
                if (StringComparer.OrdinalIgnoreCase.Equals(facts.Hash, hash)) return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    private static IEnumerable<StorageReplica> CloudReplicas(VersionRepresentation representation, IRepresentationEnvironment environment)
        => environment.GetActiveSharedReplicas(representation.RepresentationId)
            .Where(item => item.ProviderKind == ReplicaProviderKind.Cloud && item.ExpectedSize is >= 0 && item.ExpectedStorageSha256 is { Length: 64 });

    private static long? Estimate(VersionRepresentation representation, IRepresentationEnvironment environment)
    {
        var size = CloudReplicas(representation, environment).FirstOrDefault()?.ExpectedSize;
        if (size is null || representation.Kind != RepresentationKind.PluginArtifact) return size;
        return representation.RepresentationSpecificMetadata.TryGetValue(BackupSizeMetadata.NativeClosureBytesKey, out var declared)
            && long.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
            && bytes is >= 0 and <= 16L * 1024 * 1024 * 1024 ? checked(size + bytes) : null;
    }
}
