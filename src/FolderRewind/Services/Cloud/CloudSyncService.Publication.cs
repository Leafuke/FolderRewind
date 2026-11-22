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
internal sealed record CloudPublicationPlan(CloudJobTarget Target, string ProjectRevision,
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

    private static BackupConfig RecheckPublicationTarget(CloudJobTarget expected)
    {
        if (!IsFrozenTargetCurrent(expected, out var current) || current is null)
            throw RcloneConnectionDiagnostics.InvalidFailure("cloud.target-changed", "CloudJob_TargetChanged");
        RequirePublicationTarget(current);
        return current;
    }

    internal static async Task InitializePublicationTargetAsync(CloudJobTarget expected, CancellationToken token)
    {
        await CommandSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = RecheckPublicationTarget(expected);
            using var dependency = await AcquireHistoryDependencyAsync(current, token).ConfigureAwait(false);
            var config = await PrepareConnectionAsync(current, token).ConfigureAwait(false);
            using var context = CreateBoundConnection(config) ?? throw new InvalidOperationException(I18n.GetString("CloudSetup_ExplicitConfigRequired"));
            context.TargetGuard = () => RecheckPublicationTarget(expected);
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, token).ConfigureAwait(false);
            var transport = new RcloneNativeHistoryTransport(context, config.Cloud.TimeoutSeconds);
            await new HistoryCloudPublicationService(runtime, transport, context.IsDirectWebDav).InitializeAsync(expected, async ct =>
            {
                try { return await transport.ListPacksAsync(runtime.ConfigId, ct).ConfigureAwait(false); }
                catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return []; }
            }, token).ConfigureAwait(false);
        }
        finally { CommandSemaphore.Release(); }
    }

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
        return new(target, config.ConfigRevision, ready, unavailable, closure.Count, bytes);
    }

    internal static async Task<IReadOnlyList<string>> QueueBackupPublicationAsync(CloudPublicationPlan plan, CancellationToken token)
    {
        var current = RecheckPublicationTarget(plan.Target);
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, token).ConfigureAwait(false);
        var queued = new List<string>();
        try
        {
            await using var gate = await runtime.MutationGate.EnterAsync(token).ConfigureAwait(false);
            if (RecheckPublicationTarget(plan.Target).ConfigRevision != plan.ProjectRevision)
                throw RcloneConnectionDiagnostics.InvalidFailure("cloud.target-changed", "CloudJob_TargetChanged");
            var packs = (await runtime.Repository.ReadAllPacksAsync(token).ConfigureAwait(false)).ToDictionary(p => p.Pack.PackId);
            foreach (var item in plan.Versions)
            {
                token.ThrowIfCancellationRequested();
                var representation = await runtime.Query.GetRepresentationAsync(item.RepresentationId, token).ConfigureAwait(false);
                if (representation?.VersionId != item.VersionId || !packs.TryGetValue(item.PackId, out var pack))
                    throw new InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
                queued.Add(runtime.CloudJobs.RegisterManual(pack.Pack, plan.Target, [item.RepresentationId]).JobId);
            }
            return queued;
        }
        finally { if (queued.Count > 0) ResumeCloudJobs(current); }
    }
}
