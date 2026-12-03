using FolderRewind.History.Cloud;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class ConfigSettingsDialogViewModel
{
    private ProjectSettingsFields? _portableFields;
    private string? _portableTarget;
    private string? _portableContent;
    internal Func<string, Task<bool>>? ConfirmInitializeRepository { get; set; }

    internal (string Key, ProjectSettingsFields Fields) GetPortableFields()
    {
        var key = ProjectSettingsPublicationService.TargetKey(Config, CloudSyncService.RequirePublicationTarget(Config));
        return (key, _portableFields.HasValue && key == _portableTarget ? _portableFields.Value :
            ProjectSettingsPublicationService.Store(new(Config.Id), key).LoadConsent()?.Fields ?? ProjectSettingsFields.None);
    }

    internal void StagePortable(string target, ProjectSettingsFields fields)
    {
        _portableTarget = target;
        _portableContent = ProjectSettingsProjection.Read(Config, fields).Content is { } content ? ProjectSettingsSnapshotCodec.Fingerprint(content) : null;
        var stored = ProjectSettingsPublicationService.Store(new(Config.Id), target).LoadConsent()?.Fields ?? ProjectSettingsFields.None;
        _portableFields = stored == fields ? null : fields;
        RefreshDraftState(true);
    }

    private async Task<ConfigSaveResult> SaveCloudDraftAsync()
    {
        var draft = _editingDraft!;
        var current = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == Config.Id);
        CloudJobTarget? expected = null;
        if (IsVersionHistory && Config.Cloud.Enabled && (!current.Cloud.Enabled || current.Cloud.BindingRevision != Config.Cloud.BindingRevision))
        {
            expected = CloudSyncService.RequirePublicationTarget(Config);
            if (await CloudSyncService.PrepareDraftRepositoryAsync(Config, expected, false, default))
            {
                if (ConfirmInitializeRepository is null || !await ConfirmInitializeRepository(expected.RemoteRoot))
                    return new() { ErrorMessage = I18n.GetString("ProjectCloud_InitCanceled") };
                await CloudSyncService.PrepareDraftRepositoryAsync(Config, expected, true, default);
            }
        }
        void ValidateTarget()
        {
            if (Config.Cloud.ConnectionProfileId is not null && (Config.Cloud.BindingRevision != current.Cloud.BindingRevision
                || Config.Cloud.ConnectionProfileId != current.Cloud.ConnectionProfileId || Config.Cloud.RemotePathSuffix != current.Cloud.RemotePathSuffix))
            {
                var bound = CloudSyncService.FreezeTarget(Config);
                var verified = bound.CredentialTargetRevision + "|" + bound.RemoteRoot;
                if (bound.CredentialTargetRevision.Length == 0 || Config.Cloud.WritableEvidence != verified && Config.Cloud.ReadableEvidence != verified)
                    throw new InvalidOperationException(I18n.GetString("CloudWizard_VerificationRequired"));
            }
            if (expected is not null && CloudSyncService.RequirePublicationTarget(Config) != expected)
                throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
            if (_portableFields is { } selected)
            {
                var projected = ProjectSettingsProjection.Read(Config, selected).Content;
                if (GetPortableFields().Key != _portableTarget || (projected is null ? null : ProjectSettingsSnapshotCodec.Fingerprint(projected)) != _portableContent)
                    throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
            }
        }
        ValidateTarget();
        var result = await draft.CommitAsync(default, ValidateTarget);
        if (result.Success && _portableFields is { } fields)
        {
            var saved = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == Config.Id);
            var content = ProjectSettingsProjection.Read(saved, fields).Content;
            ProjectSettingsPublicationService.SaveConsent(saved, fields, _portableTarget,
                content is null ? null : ProjectSettingsSnapshotCodec.Fingerprint(content));
            _portableFields = null;
        }
        return result;
    }
}
