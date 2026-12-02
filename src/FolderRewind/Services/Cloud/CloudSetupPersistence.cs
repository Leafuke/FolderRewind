using FolderRewind.Models;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed class CloudSetupPersistence(Action? validateProfileCommit = null, CloudSettings? projectDraft = null) : ICloudSetupPersistence
{
    public CloudConnectionProfile? FindProfile(string id) => ConfigService.CurrentConfig.CloudConnections.SingleOrDefault(p => p.Id == id);
    public async Task ConfirmPersistenceAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await ConfigService.SaveAsync();
        if (!result.Success) throw new InvalidOperationException(result.ErrorMessage, result.Exception);
    }
    public Task SaveProfileAsync(CloudConnectionProfile profile, CloudConnectionProfile? expected, CancellationToken token)
        => CloudConnectionCatalog.SaveProfileAsync(profile, expected?.ProfileRevision, token, expected, validateProfileCommit);
    public async Task<CloudSetupBindingResult> BindProjectAsync(CloudSetupSaveRequest request, CancellationToken token)
    {
        var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(p => p.Id == request.ProjectId);
        if (current is null || request.ExpectedProjectRevision is not null && current.ConfigRevision != request.ExpectedProjectRevision)
            return new(current?.ConfigRevision, new(current is null ? ConfigProjectSaveFailureKind.ProjectMissing : ConfigProjectSaveFailureKind.StaleRevision,
                request.ProjectId ?? "", current?.Name, current?.ConfigRevision), new InvalidOperationException(I18n.GetString("SettingsProject_Stale")));
        var profile = request.Profile;
        var (remote, suffix) = CloudRemotePath.Split(request.RemoteRoot);
        void RequireSavedConnection()
        {
            token.ThrowIfCancellationRequested();
            var saved = FindProfile(profile.Id);
            if (saved is null || !CloudConnectionEditPolicy.SameSnapshot(saved, profile)
                || !StringComparer.Ordinal.Equals(saved.RemoteName, remote))
                throw new InvalidOperationException("[cloud.connection-conflict]");
            CloudConnectionEditPolicy.ValidateScope(saved, [current.Id]);
        }
        RequireSavedConnection();
        var draft = new ConfigSettingsDraftService(current);
        var cloud = projectDraft ?? draft.Draft.Cloud;
        var changed = cloud.ConnectionProfileId != profile.Id || cloud.RemotePathSuffix != suffix;
        if (changed && current.Cloud.ConnectionProfileId is not null && request.ReadableEvidence.Length == 0 && request.WritableEvidence.Length == 0)
            throw new InvalidOperationException(I18n.GetString("CloudWizard_VerificationRequired"));
        cloud.CommandMode = CloudCommandMode.Rclone; cloud.LegacyConversionRequired = false;
        cloud.ReadableEvidence = request.ReadableEvidence; cloud.WritableEvidence = request.WritableEvidence;
        cloud.ConnectionProfileId = profile.Id; cloud.RemotePathSuffix = suffix;
        if (changed || cloud.BindingRevision.Length == 0) cloud.BindingRevision = Guid.NewGuid().ToString("N");
        CloudConnectionCatalog.ClearInlineConnection(cloud);
        if (changed || request.WritableEvidence.Length == 0) cloud.Enabled = false;
        if (projectDraft is not null) return new(current.ConfigRevision);
        if (!draft.IsDirty) return new(current.ConfigRevision);
        var result = await draft.CommitAsync(token, RequireSavedConnection);
        if (!result.Success) return new(result.ProjectFailure?.ProjectRevision, result.ProjectFailure,
            new InvalidOperationException(result.ErrorMessage, result.Exception));
        ConfigService.ConfirmRcloneCredentialPath(profile.CredentialReference);
        return new(draft.LastCommittedSnapshot!.ConfigRevision);
    }
}
