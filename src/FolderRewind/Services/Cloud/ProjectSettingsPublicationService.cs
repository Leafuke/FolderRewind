using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class ProjectSettingsPublicationService
{
    private static readonly ConcurrentDictionary<HistoryConfigId, SemaphoreSlim> Gates = new();

    internal static async Task PrepareAsync(HistoryRuntime runtime, HistoryCloudJob job, BackupConfig frozenConfig,
        RcloneExecutionContext connection, CancellationToken token)
    {
        var gate = Gates.GetOrAdd(runtime.ConfigId, static _ => new(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var targetKey = TargetKey(frozenConfig, job.Target);
            var store = Store(runtime.ConfigId, targetKey);
            if (store.LoadConsent() is not { Fields: not ProjectSettingsFields.None } consent || store.Load(job.JobId) is not null) return;
            var preview = ProjectSettingsProjection.Read(frozenConfig, consent.Fields);
            if (preview.Content is not { } content) return;
            var latest = store.LoadAll().LastOrDefault();
            var reused = latest?.ConsentEpoch == consent.Epoch
                && ProjectSettingsSnapshotCodec.Fingerprint(latest.Content) == ProjectSettingsSnapshotCodec.Fingerprint(content) ? latest : null;
            var intent = new ProjectSettingsPublicationIntent(job.JobId, consent.Epoch, reused?.SnapshotId ?? Guid.NewGuid().ToString("N"),
                reused?.CreatedAtUtc ?? DateTimeOffset.UtcNow, content, reused?.Bytes, Sequence: checked((latest?.Sequence ?? 0) + 1));
            store.Save(intent);
            runtime.ChangeFeed.Publish(runtime.ConfigId, HistoryChangeKind.ProjectSettingsChanged);
            try
            {
                Guard(job, targetKey, consent.Epoch, connection, token);
                await PrepareBytesAsync(store, intent, new(connection, runtime.ConfigId), runtime.ConfigId, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                RecordFailure(store, job.JobId, error);
                runtime.ChangeFeed.Publish(runtime.ConfigId, HistoryChangeKind.ProjectSettingsChanged);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    internal static async Task CompleteAsync(HistoryRuntime runtime, HistoryCloudJob job, BackupConfig frozenConfig,
        RcloneExecutionContext connection, CancellationToken token)
    {
        var gate = Gates.GetOrAdd(runtime.ConfigId, static _ => new(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var targetKey = TargetKey(frozenConfig, job.Target);
            var store = Store(runtime.ConfigId, targetKey);
            if (store.Load(job.JobId) is not { Phase: not ProjectSettingsPublicationPhase.Verified } intent
                || store.LoadConsent()?.Epoch != intent.ConsentEpoch || !Succeeded(runtime, job)) return;
            var remote = new ProjectSettingsRemote(connection, runtime.ConfigId);
            try
            {
                void Validate() => Guard(job, targetKey, intent.ConsentEpoch, connection, token);
                Validate();
                intent = await PrepareBytesAsync(store, intent, remote, runtime.ConfigId, token).ConfigureAwait(false);
                var bytes = intent.Bytes!;
                var snapshot = ProjectSettingsSnapshotCodec.Decode(bytes, runtime.ConfigId, intent.SnapshotId);
                var catalog = await remote.ReadCatalogAsync(token).ConfigureAwait(false);
                if (snapshot.Parents.Any(parent => !catalog.All.Any(item => item.SnapshotId == parent)))
                    throw new InvalidDataException(I18n.GetString("CloudProjectSettings_RequireFresh"));
                await remote.WriteOnceAsync(snapshot, bytes, Validate, token).ConfigureAwait(false);
                store.Save(intent with { Phase = ProjectSettingsPublicationPhase.Verified, Diagnostic = null });
                runtime.ChangeFeed.Publish(runtime.ConfigId, HistoryChangeKind.ProjectSettingsChanged);
            }
            catch (Exception error)
            {
                RecordFailure(store, job.JobId, error);
                runtime.ChangeFeed.Publish(runtime.ConfigId, HistoryChangeKind.ProjectSettingsChanged);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    internal static async Task ResumeAsync(HistoryRuntime runtime, BackupConfig config, CancellationToken token)
    {
        if (config.Cloud.ConnectionProfileId is null || config.Cloud.WritableEvidence.Length == 0
            || CloudAdoptionCloudPermissionService.IsPending(config)) return;
        var target = CloudSyncService.RequirePublicationTarget(config);
        var store = Store(runtime.ConfigId, TargetKey(config, target));
        if (store.LoadConsent() is not { Fields: not ProjectSettingsFields.None } consent) return;
        var jobs = runtime.CloudJobs.Read().Jobs.Where(job => job.Phase == CloudJobPhase.Succeeded && job.Target.SameLocation(target))
            .ToDictionary(job => job.JobId, StringComparer.Ordinal);
        var pending = store.LoadAll().Where(intent => intent.ConsentEpoch == consent.Epoch && intent.Phase != ProjectSettingsPublicationPhase.Verified
            && jobs.ContainsKey(intent.JobId)).ToArray();
        if (pending.Length == 0) return;
        var profile = ConfigService.CurrentConfig.CloudConnections.Single(p => p.Id == target.ProfileId);
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(profile.DependsOnLocalOpenList, token).ConfigureAwait(false);
        using var connection = CloudSyncService.CreateBoundConnection(CloudConnectionCatalog.Resolve(config))
            ?? throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
        foreach (var intent in pending)
        {
            token.ThrowIfCancellationRequested();
            try { await CompleteAsync(runtime, jobs[intent.JobId], config, connection, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(ProjectSettingsPublicationService)); }
        }
    }

    internal static ProjectSettingsStateStore Store(HistoryConfigId id, string targetKey)
        => new(ConfigService.ConfigDirectory, id, targetKey);

    internal static string TargetKey(BackupConfig config, CloudJobTarget target)
    {
        var settings = CloudConnectionCatalog.Resolve(config);
        var bytes = RcloneExecutionContext.ReadConfigurationBytes(settings.RcloneConfigPath);
        if (!RcloneCredentialRefresh.AcceptsFrozenRevision(settings.RcloneConfigPath, target.CredentialRevision, bytes))
            throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
        var lineage = RcloneCredentialStore.GetTrustedOriginRevision(settings.RcloneConfigPath,
            CloudConnectionCatalog.IsManaged(settings.RcloneConfigPath), bytes) ?? target.CredentialRevision;
        return HistoryPackCodec.ComputeSha256(JsonSerializer.SerializeToUtf8Bytes(target with { CredentialRevision = lineage }));
    }

    internal static void SaveConsent(BackupConfig expected, ProjectSettingsFields fields, string? expectedTarget,
        string? expectedContent)
    {
        var current = ConfigService.CurrentConfig.BackupConfigs.Single(item => new HistoryConfigId(expected.Id).Matches(item.Id));
        if (current.ConfigRevision != expected.ConfigRevision)
            throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
        if (fields == ProjectSettingsFields.None)
        {
            ProjectSettingsStateStore.Revoke(ConfigService.ConfigDirectory, new(current.Id));
            return;
        }
        var target = CloudSyncService.RequirePublicationTarget(current);
        var targetKey = TargetKey(current, target);
        var projection = ProjectSettingsProjection.Read(current, fields);
        if (targetKey != expectedTarget || projection.Content is null
            || (projection.Content is null ? null : ProjectSettingsSnapshotCodec.Fingerprint(projection.Content)) != expectedContent)
            throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
        Store(new(current.Id), targetKey).SetConsent(fields);
    }

    private static async Task<ProjectSettingsPublicationIntent> PrepareBytesAsync(ProjectSettingsStateStore store,
        ProjectSettingsPublicationIntent intent, ProjectSettingsRemote remote, HistoryConfigId id, CancellationToken token)
    {
        if (intent.Bytes is not null) return intent;
        var shared = store.LoadAll().FirstOrDefault(item => item.JobId != intent.JobId && item.ConsentEpoch == intent.ConsentEpoch
            && item.SnapshotId == intent.SnapshotId && item.Bytes is not null);
        var bytes = shared?.Bytes;
        if (bytes is null)
        {
            var catalog = await remote.ReadCatalogAsync(token).ConfigureAwait(false);
            var snapshot = ProjectSettingsSnapshotCodec.Create(id, intent.SnapshotId, intent.CreatedAtUtc,
                catalog.Candidates.Select(item => item.SnapshotId), intent.Content);
            bytes = ProjectSettingsSnapshotCodec.Encode(snapshot);
        }
        intent = intent with { Bytes = bytes, Phase = ProjectSettingsPublicationPhase.Prepared, Diagnostic = null };
        store.Save(intent);
        return intent;
    }

    private static void Guard(HistoryCloudJob job, string targetKey, string consent, RcloneExecutionContext connection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        connection.RequireUnchanged();
        var id = new HistoryConfigId(job.ProjectId);
        var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(config => id.Matches(config.Id))
            ?? throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        var target = CloudSyncService.RequirePublicationTarget(current);
        if (!job.Target.SameLocation(target) || TargetKey(current, job.Target) != targetKey
            || connection.RemoteRoot != job.Target.RemoteRoot || connection.TargetRevisionEvidence != job.Target.CredentialTargetRevision
            || job.Automatic && (!current.Cloud.Enabled || current.Cloud.PublishMetadataOnly != job.MetadataOnly)
            || Store(id, targetKey).LoadConsent()?.Epoch != consent)
            throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
    }

    private static bool Succeeded(HistoryRuntime runtime, HistoryCloudJob job)
        => runtime.CloudJobs.Read().Jobs.Any(current => current.JobId == job.JobId && current.Target == job.Target && current.Phase == CloudJobPhase.Succeeded);

    private static void RecordFailure(ProjectSettingsStateStore store, string id, Exception error)
    {
        if (store.Load(id) is { } intent)
            store.Save(intent with { Phase = ProjectSettingsPublicationPhase.Failed, Diagnostic = CloudCommandSecurity.Redact(error.Message) });
    }
}
