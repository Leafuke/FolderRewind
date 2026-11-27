using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class CloudSetupViewModel
{
    public int AutomaticPublicationMode => ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(project => project.Id == ProjectId)?.Cloud
        is { Enabled: true } cloud ? cloud.PublishMetadataOnly ? 1 : 2 : 0;
    public string PublicationCatalogSummary { get; private set; } = I18n.GetString("CloudPublication_NoCatalog");
    public string LocalWorkspaceSummary { get; private set; } = I18n.GetString("CloudPublication_WorkspaceUnknown");

    internal async Task SetAutomaticPublicationAsync(int mode, CancellationToken token)
    {
        if (_config is null) return;
        if (mode is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(mode));
        var current = ConfigService.CurrentConfig.BackupConfigs.Single(project => project.Id == _config.Id);
        if (mode != 0) CloudSyncService.RequirePublicationTarget(current);
        var draft = new ConfigSettingsDraftService(current);
        draft.Draft.Cloud.Enabled = mode != 0;
        draft.Draft.Cloud.PublishMetadataOnly = mode == 1;
        if (draft.IsDirty)
        {
            var result = await draft.CommitAsync(token);
            if (!result.Success) throw new InvalidOperationException(result.ErrorMessage, result.Exception);
        }
        _config = ConfigService.CurrentConfig.BackupConfigs.Single(project => project.Id == current.Id);
        OnPropertyChanged(nameof(AutomaticSummary));
        OnPropertyChanged(nameof(AutomaticPublicationMode));
    }

    internal CloudJobTarget FreezePublicationTarget()
        => CloudSyncService.RequirePublicationTarget(ConfigService.CurrentConfig.BackupConfigs.Single(project => project.Id == ProjectId));

    internal async Task InitializePublicationAsync(CloudJobTarget target, CancellationToken token)
    {
        await CloudSyncService.PreparePublicationTargetAsync(target, allowCreate: true, token);
        Message = I18n.GetString("CloudPublication_Initialized");
    }

    internal async Task PublishCatalogAsync(CloudJobTarget target, CancellationToken token)
    {
        var job = await CloudSyncService.QueueCatalogPublicationAsync(target, token);
        Message = I18n.Format("CloudWizard_JobRegistered", job);
        await RefreshJobsAsync(token);
    }

    internal Task<CloudPublicationPlan> PreviewBackupPublicationAsync(bool allVersions, CancellationToken token)
    {
        VersionId? selected = null;
        if (!allVersions)
        {
            if (SelectedVersionIndex < 0 || SelectedVersionIndex >= _versions.Count)
                throw new InvalidOperationException(I18n.GetString("CloudSetup_SelectVersion"));
            selected = _versions[SelectedVersionIndex];
        }
        return CloudSyncService.PreviewBackupPublicationAsync(ConfigService.CurrentConfig.BackupConfigs.Single(project => project.Id == ProjectId),
            selected, token);
    }

    internal async Task QueueBackupPublicationAsync(CloudPublicationPlan plan, CancellationToken token)
    {
        var jobs = await CloudSyncService.QueueBackupPublicationAsync(plan, token);
        ManualJobId = jobs.LastOrDefault();
        Message = I18n.Format("CloudPublication_BackfillQueued", jobs.Count);
        await RefreshJobsAsync(token);
    }

    internal Task ReviewAndPublishAsync(bool allVersions, Func<string, string, Task<bool>> confirm)
        => RunCheckAsync(async token =>
        {
            var plan = await PreviewBackupPublicationAsync(allVersions, token);
            if (plan.Versions.Count == 0) { Message = I18n.GetString("CloudWizard_NoVersions.Text"); return; }
            var create = await CloudSyncService.NeedsPublicationInitializationAsync(plan.Target, token);
            var index = allVersions ? -1 : _versions.IndexOf(plan.Versions[0].VersionId);
            var selection = index >= 0 ? Versions[index] : null;
            var summary = string.Join(Environment.NewLine, new[] { ProjectName, selection, DescribeBackupPublication(plan, LocationSummary) }
                .Where(line => !string.IsNullOrWhiteSpace(line)));
            var action = I18n.GetString(create ? "CloudPublication_CreateUpload" : "CloudSetup_Upload.Content");
            if (create) summary += Environment.NewLine + I18n.GetString("CloudPublication_CreateNotice");
            if (!await confirm(summary, action)) return;
            token.ThrowIfCancellationRequested();
            await CloudSyncService.PreparePublicationTargetAsync(plan.Target, create, token);
            await QueueBackupPublicationAsync(plan, token);
        });

    internal static string DescribeBackupPublication(CloudPublicationPlan plan, string location)
    {
        var summary = I18n.Format("CloudPublication_BackfillPreview", plan.Versions.Count, plan.UnavailableVersions, plan.Representations,
            location);
        return summary + "\n" + (plan.EstimatedBytes is { } bytes
            ? I18n.Format("CloudPublication_BackfillSize", UserDisplayFormatter.Number(bytes / 1024d / 1024d, 1))
            : I18n.GetString("CloudPublication_BackfillSizeUnknown"));
    }

    private static string CloudPayloadEvidence(HistoryCloudJob job)
    {
        if (job.PublishedRepresentations.IsEmpty) return I18n.GetString("CloudPublication_CheckUnrecorded");
        var minimum = job.PublishedRepresentations.Min(item => item.Check);
        return I18n.GetString("CloudPublication_Check" + minimum);
    }
}
