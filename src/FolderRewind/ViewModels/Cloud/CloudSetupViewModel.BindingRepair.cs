using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Linq;
using System.Text.Json;

namespace FolderRewind.ViewModels;

public sealed partial class CloudSetupViewModel
{
    private LocalBindingRepair? _localBindingRepair;

    internal bool HasPendingLocalBindingRepair => _localBindingRepair is not null;
    internal bool CanOpenLocalBindingRepair => LastSaveResult is
    {
        ConnectionSaved: true, PersistenceCertain: true,
        LocalFailure.Kind: ConfigProjectSaveFailureKind.ConflictingBackupRoot
            or ConfigProjectSaveFailureKind.InvalidBackupRoot or ConfigProjectSaveFailureKind.SourcePathOverlap
    };

    internal ConfigSettingsNavigationParameter? BeginLocalBindingRepair()
    {
        if (!CanEdit || !CanOpenLocalBindingRepair || LastSaveResult?.ProjectId is not { } projectId
            || _saveSession.Expected is not { } connection || connection.Id != LastSaveResult.ProfileId)
            return null;
        var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(project => project.Id == projectId);
        if (current is null)
        {
            Message = I18n.GetString("SettingsProject_Stale");
            return null;
        }
        _localBindingRepair = new(projectId, current.ConfigRevision, connection.Id, connection.ProfileRevision,
            RemoteRoot, BindingSettings(current.Cloud));
        return new(projectId, "General");
    }

    internal void CancelLocalBindingRepair() => _localBindingRepair = null;

    internal bool RefreshProjectAfterLocalBindingRepair()
    {
        if (_localBindingRepair is not { } repair) return false;
        _localBindingRepair = null;
        var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(project => project.Id == repair.ProjectId);
        if (current is null || _config?.Id != repair.ProjectId)
        {
            Message = I18n.GetString("SettingsProject_Stale");
            return false;
        }
        var connection = CloudConnectionNavigationPolicy.FindProfile(ConfigService.CurrentConfig.CloudConnections, repair.ProfileId);
        if (connection is null || connection.ProfileRevision != repair.ProfileRevision
            || !StringComparer.Ordinal.Equals(repair.RemoteRoot, RemoteRoot)
            || !StringComparer.Ordinal.Equals(repair.BindingSettings, BindingSettings(current.Cloud)))
        {
            Message = I18n.GetString("CloudSetup_ConnectionChanged");
            return false;
        }
        if (current.ConfigRevision == repair.ProjectRevision) return false;
        _config = current;
        return true;
    }

    private static string BindingSettings(CloudSettings cloud)
    {
        var snapshot = ConfigSnapshotMapper.Copy(cloud);
        snapshot.LastRunUtc = DateTime.MinValue;
        snapshot.LastExitCode = 0;
        snapshot.LastErrorMessage = "";
        return JsonSerializer.Serialize(snapshot, AppJsonContext.Default.CloudSettings);
    }

    private static string BindingSaveMessage(CloudSetupSaveResult result)
    {
        if (!result.PersistenceCertain) return I18n.GetString("CloudWizard_SaveUncertain");
        if (!result.ConnectionSaved) return I18n.GetString("CloudWizard_SaveFailed");
        var saved = I18n.GetString("CloudWizard_BindingFailed");
        return result.LocalFailure switch
        {
            { Kind: ConfigProjectSaveFailureKind.ConflictingBackupRoot,
                ProjectName: { } project, ConflictingProjectName: { } other, BackupRoot: { } path } =>
                I18n.Format("CloudWizard_LocalBackupConflict", project, other, path),
            { Kind: ConfigProjectSaveFailureKind.InvalidBackupRoot } => saved + "\n" + I18n.GetString("Setup_InvalidDestination"),
            { Kind: ConfigProjectSaveFailureKind.SourcePathOverlap } => saved + "\n" + I18n.GetString("Setup_PathOverlap"),
            { Kind: ConfigProjectSaveFailureKind.ProjectMissing or ConfigProjectSaveFailureKind.StaleRevision } =>
                saved + "\n" + I18n.GetString("SettingsProject_Stale"),
            { Kind: ConfigProjectSaveFailureKind.InvalidName or ConfigProjectSaveFailureKind.ConflictingName } =>
                saved + "\n" + I18n.GetString("Setup_InvalidName"),
            _ => saved
        };
    }

    private sealed record LocalBindingRepair(string ProjectId, string ProjectRevision, string ProfileId,
        string ProfileRevision, string RemoteRoot, string BindingSettings);
}
