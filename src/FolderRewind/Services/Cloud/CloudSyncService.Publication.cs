using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record CloudPublicationPlanItem(VersionId VersionId, RepresentationId RepresentationId, PackId PackId);
internal sealed record CloudPublicationPlan(CloudJobTarget Target, string ProjectRevision, DateTimeOffset ReviewedFromUtc,
    IReadOnlyList<CloudPublicationPlanItem> Versions, int UnavailableVersions, int Representations, long? EstimatedBytes);

public static partial class CloudSyncService
{
    internal static CloudJobTarget RequirePublicationTarget(BackupConfig config)
    {
        RequireMigrationCloudPermission(config);
        if (config.Cloud.LegacyConversionRequired || config.Cloud.WritableEvidence.Length == 0)
            throw RcloneConnectionDiagnostics.InvalidFailure("connection.write-verification-required", "CloudJob_WriteVerificationRequired");
        var target = FreezeTarget(config);
        if (target.CredentialTargetRevision.Length == 0 || config.Cloud.WritableEvidence != target.CredentialTargetRevision + "|" + target.RemoteRoot)
            throw RcloneConnectionDiagnostics.InvalidFailure("connection.write-verification-required", "CloudJob_WriteVerificationRequired");
        return target;
    }

    internal static async Task<bool> PrepareDraftRepositoryAsync(BackupConfig pending, CloudJobTarget expected, bool initialize, CancellationToken token)
    {
        void Validate()
        {
            var live = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(c => c.Id == pending.Id);
            if (live is null || live.ConfigRevision != pending.ConfigRevision || RequirePublicationTarget(pending) != expected)
                throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
        }
        Validate();
        var project = await PrepareConnectionAsync(pending, token);
        using var dependency = await AcquireHistoryDependencyAsync(pending, token);
        using var context = CreateBoundConnection(project) ?? throw new InvalidOperationException(I18n.GetString("CloudSetup_ExplicitConfigRequired"));
        context.TargetGuard = Validate;
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(pending.Id, token);
        var transport = new RcloneNativeHistoryTransport(context, project.Cloud.TimeoutSeconds);
        var publication = new HistoryCloudPublicationService(runtime, transport, context.IsDirectWebDav);
        async Task<IReadOnlyList<PackId>> List(CancellationToken ct)
        {
            try { return await transport.ListPacksAsync(runtime.ConfigId, ct); }
            catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return []; }
        }
        if (!initialize) return await publication.NeedsInitializationAsync(expected, List, token);
        await publication.PrepareConfirmedAsync(expected, List, true, token);
        return false;
    }
    private static BackupConfig RecheckPublicationTarget(CloudJobTarget expected, string? expectedProjectRevision = null)
    {
        if (!IsFrozenTargetCurrent(expected, out var current) || current is null
            || expectedProjectRevision is not null && current.ConfigRevision != expectedProjectRevision)
            throw RcloneConnectionDiagnostics.InvalidFailure("cloud.target-changed", "CloudJob_TargetChanged");
        RequirePublicationTarget(current);
        return current;
    }

    private enum TargetAction { Inspect, PrepareExisting, Initialize }

    internal static Task<bool> NeedsPublicationInitializationAsync(CloudJobTarget expected, CancellationToken token)
        => CheckPublicationTargetAsync(expected, TargetAction.Inspect, token);

    internal static Task PreparePublicationTargetAsync(CloudJobTarget expected, bool allowCreate, CancellationToken token, bool resumeBlockedJobs = true)
        => CheckPublicationTargetAsync(expected, allowCreate ? TargetAction.Initialize : TargetAction.PrepareExisting, token, resumeBlockedJobs);

    private static async Task<bool> CheckPublicationTargetAsync(CloudJobTarget expected, TargetAction action, CancellationToken token,
        bool resumeBlockedJobs = true, string? expectedProjectRevision = null)
    {
        await CommandSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = RecheckPublicationTarget(expected, expectedProjectRevision);
            using var dependency = await AcquireHistoryDependencyAsync(current, token).ConfigureAwait(false);
            var config = await PrepareConnectionAsync(current, token).ConfigureAwait(false);
            using var context = CreateBoundConnection(config) ?? throw new InvalidOperationException(I18n.GetString("CloudSetup_ExplicitConfigRequired"));
            context.TargetGuard = () => RecheckPublicationTarget(expected, expectedProjectRevision);
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, token).ConfigureAwait(false);
            var transport = new RcloneNativeHistoryTransport(context, config.Cloud.TimeoutSeconds);
            var publication = new HistoryCloudPublicationService(runtime, transport, context.IsDirectWebDav);
            async Task<IReadOnlyList<PackId>> ListPacks(CancellationToken ct)
            {
                try { return await transport.ListPacksAsync(runtime.ConfigId, ct).ConfigureAwait(false); }
                catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return []; }
            }
            if (action == TargetAction.Inspect) return await publication.NeedsInitializationAsync(expected, ListPacks, token).ConfigureAwait(false);
            await publication.PrepareConfirmedAsync(expected, ListPacks, action == TargetAction.Initialize, token).ConfigureAwait(false);
            if (!resumeBlockedJobs) return false;
            await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
            {
                RecheckPublicationTarget(expected, expectedProjectRevision);
                foreach (var job in runtime.CloudJobs.Read().Jobs.Where(job => job.Target == expected && CanResumeAfterInitialization(job)))
                    CloudJobAttempt.RequestRetry(runtime.CloudJobs, job, NotificationOrigins, DateTimeOffset.UtcNow);
            }
            ResumeCloudJobs(current);
            return false;
        }
        finally { CommandSemaphore.Release(); }
    }

    private static bool CanResumeAfterInitialization(HistoryCloudJob job)
        => !job.IsHandoff && job.Protection == CloudProtectionDisposition.Held && job.Phase == CloudJobPhase.NeedsAttention
            && (job.Diagnostic.Contains("[cloud.publication-descriptor-missing]", StringComparison.Ordinal)
                || job.Diagnostic.Contains("[cloud.publication-initialization-required]", StringComparison.Ordinal));

    internal static async Task<string> QueueCatalogPublicationAsync(CloudJobTarget expected, CancellationToken token)
    {
        var current = RecheckPublicationTarget(expected);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, token).ConfigureAwait(false);
        HistoryCloudJob job;
        await using (var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false))
        {
            RecheckPublicationTarget(expected);
            var packs = await runtime.Repository.ReadAllPacksAsync(token).ConfigureAwait(false);
            var latest = packs.LastOrDefault(pack => pack.Pack.Objects.Any(value => value.Kind == HistoryObjectKinds.SourceVersion))
                ?? throw new InvalidOperationException(I18n.GetString("CloudPublication_NothingToPublish"));
            job = runtime.CloudJobs.RegisterCatalogPublication(latest.Pack, expected);
        }
        ResumeCloudJobs(current);
        return job.JobId;
    }

    internal static async Task<CloudPublicationPlan> PreviewBackupPublicationAsync(BackupConfig config,
        VersionId? selected, CancellationToken token)
    {
        var reviewedFrom = DateTimeOffset.UtcNow;
        var target = RequirePublicationTarget(config);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        var versions = await runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false);
        var packs = await runtime.Repository.ReadAllPacksAsync(token).ConfigureAwait(false);
        var packByRepresentation = packs.SelectMany(p => p.Pack.Objects
            .Where(o => o.Kind == HistoryObjectKinds.VersionRepresentation).Select(o => (o.Id, p.Pack.PackId)))
            .DistinctBy(item => item.Id).ToDictionary(item => item.Id, item => item.PackId, StringComparer.Ordinal);
        var graph = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(p => p.RepresentationId);
        var replicas = (await runtime.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value?.Entries ?? [];
        var ready = new List<CloudPublicationPlanItem>();
        var closure = new HashSet<RepresentationId>();
        var unavailable = 0;
        foreach (var version in versions.Where(v => selected is null || v.VersionId == selected.Value))
        {
            token.ThrowIfCancellationRequested();
            var assessment = await NativeHistoryApplicationService.PreviewExportAsync(config, version.VersionId, token).ConfigureAwait(false);
            if (assessment.Readiness != HistoryReadiness.Ready || assessment.Selected is not { } candidate
                || !graph.ContainsKey(candidate.RepresentationId) || !packByRepresentation.TryGetValue(candidate.RepresentationId.ToString(), out var pack))
            {
                unavailable++;
                continue;
            }
            closure.UnionWith(ExactReplicaPreparation.Closure(graph[candidate.RepresentationId], graph).Select(item => item.RepresentationId));
            ready.Add(new(version.VersionId, candidate.RepresentationId, pack));
        }
        long? bytes = 0;
        foreach (var id in closure)
        {
            var path = replicas.Where(entry => entry.RepresentationId == id && entry.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath)
                .Select(entry => entry.Locator.AbsolutePath).FirstOrDefault(File.Exists);
            if (graph[id].Kind == RepresentationKind.PluginArtifact || path is null)
            {
                bytes = null;
                break;
            }
            bytes += new FileInfo(path).Length;
        }
        return new(target, config.ConfigRevision, reviewedFrom, ready, unavailable, closure.Count, bytes);
    }

    internal static async Task<IReadOnlyList<string>> QueueConfirmedBackupPublicationAsync(CloudPublicationPlan plan, CancellationToken token)
    {
        await CheckPublicationTargetAsync(plan.Target, TargetAction.Initialize, token, expectedProjectRevision: plan.ProjectRevision).ConfigureAwait(false);
        var current = RecheckPublicationTarget(plan.Target, plan.ProjectRevision);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, token).ConfigureAwait(false);
        var queued = new List<string>();
        try
        {
            await using var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
            RecheckPublicationTarget(plan.Target, plan.ProjectRevision);
            var packs = (await runtime.Repository.ReadAllPacksAsync(token).ConfigureAwait(false)).ToDictionary(p => p.Pack.PackId);
            var completedDuringReview = runtime.CloudJobs.Read().Jobs
                .Where(j => !j.Automatic && !j.IsHandoff && !j.MetadataOnly && j.Target == plan.Target
                    && j.Phase == CloudJobPhase.Succeeded && j.CompletedUtc >= plan.ReviewedFromUtc && j.Representations.Length == 1)
                .ToLookup(j => (j.PackId, j.Representations[0]));
            foreach (var item in plan.Versions)
            {
                token.ThrowIfCancellationRequested();
                var representation = await runtime.Query.GetRepresentationAsync(item.RepresentationId, token).ConfigureAwait(false);
                if (representation?.VersionId != item.VersionId || !packs.TryGetValue(item.PackId, out var pack))
                    throw new InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
                var job = completedDuringReview[(item.PackId, item.RepresentationId)].FirstOrDefault()
                    ?? runtime.CloudJobs.RegisterManual(pack.Pack, plan.Target, [item.RepresentationId]);
                if (CanResumeAfterInitialization(job))
                    CloudJobAttempt.RequestRetry(runtime.CloudJobs, job, NotificationOrigins, DateTimeOffset.UtcNow);
                queued.Add(job.JobId);
            }
            return queued;
        }
        finally { if (queued.Count > 0) ResumeCloudJobs(current); }
    }
}
