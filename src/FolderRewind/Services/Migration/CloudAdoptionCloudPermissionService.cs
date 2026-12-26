using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class CloudAdoptionCloudPermissionService
{
    internal static bool IsPending(BackupConfig config)
    {
        var directory = ConfigService.ConfigDirectory;
        if (config.CloudAdoptionPermissionId is not { } token)
            return MigrationSetupStateStore.IsCloudPending(directory, config.Id);
        try { return MigrationSetupStateStore.IsCloudPending(directory, config.Id, token, Capture(config)); }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    internal static CloudAdoptionCloudPermission Capture(BackupConfig config)
    {
        var target = CloudSyncService.FreezeTarget(config);
        if (target.CredentialTargetRevision.Length == 0
            || config.Cloud.WritableEvidence != target.CredentialTargetRevision + "|" + target.RemoteRoot)
            throw new InvalidOperationException(I18n.GetString("CloudJob_WriteVerificationRequired"));
        var settings = CloudConnectionCatalog.Resolve(config);
        var bytes = RcloneExecutionContext.ReadConfigurationBytes(settings.RcloneConfigPath);
        var revision = Convert.ToHexString(SHA256.HashData(bytes));
        if (revision != target.CredentialRevision) throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        var origin = RcloneCredentialStore.GetTrustedOriginRevision(settings.RcloneConfigPath,
            CloudConnectionCatalog.IsManaged(settings.RcloneConfigPath), bytes);
        return new(target.ConfigId, target.DescriptorSha256, target.ProfileId, target.ProfileRevision, target.BindingRevision,
            target.RemoteRoot, target.CredentialTargetRevision, origin ?? revision, target.ExecutionWorkingDirectory);
    }

    internal static async Task<CloudAdoptionCloudPermission> VerifyAsync(BackupConfig config, CancellationToken token)
    {
        var proof = Capture(config);
        var profile = ConfigService.CurrentConfig.CloudConnections.Single(p => p.Id == proof.ProfileId);
        var settings = CloudConnectionCatalog.Resolve(config);
        using var connection = CloudSyncService.CreateBoundConnection(settings)
            ?? throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
        var current = CloudRepositoryDiscoveryTarget.FromConnection(connection, profile.Id, profile.ProfileRevision);
        if (current.CredentialRevision != proof.CredentialLineage || current.TargetRevision != proof.TargetRevision
            || current.RemoteRoot != proof.RemoteRoot || current.ProfileRevision != proof.ProfileRevision
            || connection.WorkingDirectory != proof.WorkingDirectory)
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        var id = new HistoryConfigId(config.Id);
        var repository = new DiscoveredCloudRepository(HistoryRepositoryPaths.EncodeConfigPathSegment(id), id, null, null);
        var reader = new RcloneCloudRepositoryDiscoveryReader(connection,
            ct => OpenListRuntimeService.AcquireForConnectionAsync(profile.DependsOnLocalOpenList, ct));
        var remote = await CloudAdoptionHistoryReader.ReadAsync(current, repository, reader, token).ConfigureAwait(false);
        var migration = DataMigrationStateStore.Load(ConfigService.ConfigDirectory, id);
        var original = migration?.Project.PackSha256;
        var known = remote.Packs.ToDictionary(pack => pack.Pack.PackId.ToString(), pack => HistoryPackCodec.ComputeSha256(pack.OriginalBytes));
        if (original is not { Count: > 0 } || original.Any(pack => !known.TryGetValue(pack.Key, out var actual) || pack.Value != actual))
            throw new InvalidDataException(I18n.GetString("CloudAdoption_HistoryChanged"));
        connection.RequireUnchanged();
        if (Capture(config) != proof) throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        return proof;
    }
}
