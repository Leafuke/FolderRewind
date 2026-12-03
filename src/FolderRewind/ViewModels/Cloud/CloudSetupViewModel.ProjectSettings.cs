using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class CloudSetupViewModel
{
    private string _projectSettingsPublicationStatus = "";
    public string ProjectSettingsPublicationStatus
    {
        get => _projectSettingsPublicationStatus;
        private set => SetProperty(ref _projectSettingsPublicationStatus, value);
    }

    private static string ReadProjectSettingsStatus(BackupConfig? config, CloudJobTarget? target, IReadOnlyList<HistoryCloudJob> jobs)
    {
        if (config is null || target is null) return I18n.GetString("CloudProjectSettings_Off");
        try
        {
            var store = ProjectSettingsPublicationService.Store(new(config.Id), ProjectSettingsPublicationService.TargetKey(config, target));
            if (store.LoadConsent() is not { Fields: not ProjectSettingsFields.None } consent)
                return I18n.GetString("CloudProjectSettings_Off");
            foreach (var job in jobs)
            {
                if (job.Phase is CloudJobPhase.Aborted or CloudJobPhase.Canceled || store.Load(job.JobId) is not { } intent
                    || intent.ConsentEpoch != consent.Epoch) continue;
                return I18n.GetString(intent.Phase switch
                {
                    ProjectSettingsPublicationPhase.Verified => "CloudProjectSettings_Published",
                    ProjectSettingsPublicationPhase.Failed => "CloudProjectSettings_Failed",
                    _ when job.Phase == CloudJobPhase.Succeeded => "CloudProjectSettings_AwaitingReadback",
                    _ => "CloudProjectSettings_Pending"
                });
            }
            return I18n.GetString("CloudProjectSettings_On");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return I18n.GetString("CloudProjectSettings_RequireFresh");
        }
    }

    internal sealed record ProjectSettingsOptions(BackupConfig Project, string? TargetKey, ProjectSettingsFields Fields);

    internal ProjectSettingsOptions ReadProjectSettingsOptions()
    {
        var project = ConfigSnapshotMapper.Copy(CurrentSettingsProject());
        string? key = null;
        var fields = ProjectSettingsFields.None;
        try
        {
            key = ProjectSettingsPublicationService.TargetKey(project, CloudSyncService.RequirePublicationTarget(project));
            fields = ProjectSettingsPublicationService.Store(new(project.Id), key).LoadConsent()?.Fields ?? fields;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(CloudSetupViewModel));
            key = null;
        }
        return new(project, key, fields);
    }

    internal void SaveProjectSettings(ProjectSettingsOptions preview, ProjectSettingsFields fields, ProjectSettingsProjectionResult projection)
    {
        ProjectSettingsPublicationService.SaveConsent(preview.Project, fields, preview.TargetKey,
            projection.Content is { } content ? ProjectSettingsSnapshotCodec.Fingerprint(content) : null);
        Message = I18n.GetString(fields == ProjectSettingsFields.None ? "CloudProjectSettings_Off" : "CloudProjectSettings_On");
        ProjectSettingsPublicationStatus = Message;
        RecordCheck("cloud.project-settings-consent", OnboardingCheckState.Ready, Message);
    }

    internal async Task<ProjectSettingsCatalogObservation?> BrowseProjectSettingsAsync(bool selectedRepository, CancellationToken token)
    {
        try
        {
            if (!selectedRepository)
            {
                var project = ConfigSnapshotMapper.Copy(CurrentSettingsProject());
                using var connection = SettingsConnection(project, out var profile);
                var target = CloudRepositoryDiscoveryTarget.FromConnection(connection, profile.Id, profile.ProfileRevision);
                using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(profile.DependsOnLocalOpenList, token);
                return await ProjectSettingsReviewService.BrowseAsync(new(project.Id), target, connection, token);
            }
            var repository = SelectedRecoveryRepository ?? throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_RequireFresh"));
            var revision = _revision;
            using var discoveryConnection = CreateDiscoveryContext();
            var current = CurrentDiscoveryTarget(discoveryConnection);
            if (current != _discoveryTarget) throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
            using var access = await GetDiscoveryReader(discoveryConnection).AcquireAsync(token);
            var observation = await ProjectSettingsReviewService.BrowseAsync(repository.ConfigId, current, discoveryConnection, token);
            return _disposed || revision != _revision ? null : observation;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ReportProjectSettingsFailure(error);
            return null;
        }
    }

    internal ProjectSettingsReview ReviewProjectSettings(ProjectSettingsCatalogObservation observation, string snapshotId)
        => ProjectSettingsReviewService.Review(CurrentSettingsProject(), observation, snapshotId);

    internal async Task ApplyProjectSettingsAsync(ProjectSettingsReview review, IReadOnlyCollection<ProjectSettingsChoice> selected, CancellationToken token)
    {
        try
        {
            var config = CurrentSettingsProject();
            using var connection = SettingsConnection(config, out var profile);
            using var access = await OpenListRuntimeService.AcquireForConnectionAsync(profile.DependsOnLocalOpenList, token);
            await ProjectSettingsReviewService.ApplyAsync(review, selected, connection, token);
            _config = CurrentSettingsProject();
            Message = I18n.GetString("CloudProjectSettings_Applied");
            RecordCheck("cloud.project-settings-applied", OnboardingCheckState.Ready, Message);
        }
        catch (Exception error) when (error is not OperationCanceledException) { ReportProjectSettingsFailure(error); }
    }

    internal async Task RetryProjectSettingsAsync(CancellationToken token)
    {
        try
        {
            var config = CurrentSettingsProject();
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token);
            await ProjectSettingsPublicationService.ResumeAsync(runtime, config, token);
            await RefreshJobsAsync(token);
        }
        catch (Exception error) when (error is not OperationCanceledException) { ReportProjectSettingsFailure(error); }
    }

    internal void ReportProjectSettingsFailure(Exception error)
    {
        RcloneCredentialDiagnosticReporter.Report(error, nameof(CloudSetupViewModel));
        Message = CloudCommandSecurity.Redact(error.Message);
        RecordCheck("cloud.project-settings", OnboardingCheckState.NeedsInput, Message);
    }

    private BackupConfig CurrentSettingsProject()
    {
        if (_config is null)
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        var id = new HistoryConfigId(_config.Id);
        return ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(config => id.Matches(config.Id))
            ?? throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
    }

    internal static RcloneExecutionContext SettingsConnection(BackupConfig config, out CloudConnectionProfile profile)
    {
        profile = ConfigService.CurrentConfig.CloudConnections.SingleOrDefault(item => item.Id == config.Cloud.ConnectionProfileId)
            ?? throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
        return CloudSyncService.CreateBoundConnection(CloudConnectionCatalog.Resolve(config))
            ?? throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
    }
}
