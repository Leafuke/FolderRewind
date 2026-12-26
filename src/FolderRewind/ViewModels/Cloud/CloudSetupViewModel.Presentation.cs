using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class CloudSetupViewModel
{
    public string ConnectionCheckSummary { get; private set; } = I18n.GetString("CloudStatus_CheckUnknown");
    public string LatestJobSummary { get; private set; } = I18n.GetString("CloudStatus_NoJobs");
    public string PendingJobSummary { get; private set; } = "";
    public string FailureKind { get; private set; } = "Unknown";
    public bool HasRepair => MessageState == OnboardingCheckState.NeedsInput;
    public bool ShowConnectionRepair => HasRepair && FailureKind != "LocalIndex" && FailureKind != "Repository";
    public string? RequestedJobId { get; set; }
    public int MessageSeverity => MessageState == OnboardingCheckState.NeedsInput ? 2 : MessageState == OnboardingCheckState.Ready ? 1 : 0;
    private static string ObservationKey(RcloneExecutionContext context) => CloudConnectionObservationStore.Key(context.ExecutablePath,
        context.ConfigPath, context.WorkingDirectory, context.RemoteRoot, context.TargetRevisionEvidence);
    private async Task ObserveConnectionAsync(RcloneExecutionContext context, bool writable, bool succeeded, string failureKind = "Unknown")
    {
        var observation = new CloudConnectionObservation(ObservationKey(context), writable, succeeded, DateTimeOffset.UtcNow, failureKind);
        DisplayObservation(observation);
        try { await CloudConnectionObservationStore.SaveAsync(ConfigService.ConfigDirectory, observation); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(CloudSetupViewModel)); }
    }
    private void DisplayObservation(CloudConnectionObservation observation)
    {
        ConnectionCheckSummary = I18n.Format("CloudStatus_CheckedAt", UserDisplayFormatter.LongDateTime(observation.CheckedAtUtc.LocalDateTime),
            observation.Succeeded ? I18n.GetString(observation.Writable ? "CloudStatus_WriteVerified" : "CloudStatus_ReadVerified")
                : CloudFailurePresentation.Message(observation.FailureKind));
        OnPropertyChanged(nameof(ConnectionCheckSummary));
    }
    private async Task RestoreConnectionObservationAsync(RcloneExecutionContext context, CancellationToken token)
    {
        var key = ObservationKey(context);
        var observation = await Task.Run(() => CloudConnectionObservationStore.Load(ConfigService.ConfigDirectory, key), token);
        if (_disposed) return;
        if (observation is not null) DisplayObservation(observation);
        else
        {
            var evidence = context.TargetRevisionEvidence + "|" + context.RemoteRoot;
            ConnectionCheckSummary = I18n.GetString(_config?.Cloud.WritableEvidence == evidence ? "CloudStatus_LegacyVerified" : "CloudStatus_CheckUnknown");
            OnPropertyChanged(nameof(ConnectionCheckSummary));
        }
    }
    private static bool CurrentTarget(HistoryCloudJob job, CloudJobTarget target)
    {
        return job.Target.ProfileId == target.ProfileId && job.Target.ProfileRevision == target.ProfileRevision
            && job.Target.BindingRevision == target.BindingRevision && job.Target.RemoteRoot == target.RemoteRoot
            && job.Target.CredentialTargetRevision == target.CredentialTargetRevision;
    }
    private static string JobTime(HistoryCloudJob job) => job.CompletedUtc is { } completed
        ? UserDisplayFormatter.LongDateTime(completed.LocalDateTime) : I18n.GetString("CloudStatus_TimeUnrecorded");
    internal static string JobExplanation(HistoryCloudJob job)
    {
        if (job.Phase == CloudJobPhase.Succeeded)
            return job.MetadataOnly ? I18n.GetString("CloudPublication_CatalogPublished") : CloudPayloadEvidence(job);
        var protection = I18n.GetString(job.Protection == CloudProtectionDisposition.Held ? "CloudJob_ProtectionHeld"
            : job.Protection == CloudProtectionDisposition.Abandoned ? "CloudJob_ProtectionAbandoned"
            : "CloudJob_ProtectionReleased");
        var failed = job.Phase is CloudJobPhase.NeedsAttention or CloudJobPhase.RetryableFailure;
        if (!failed) return protection;
        var phase = job.FailedPhase is { } step
            ? "\n" + I18n.Format("CloudPublication_FailedStep", I18n.GetString("CloudJob_Phase_" + step)) : "";
        return CloudFailurePresentation.Message(CloudFailurePresentation.Kind("", job.Diagnostic)) + phase + "\n" + protection;
    }

    internal static string JobPhase(HistoryCloudJob job) => I18n.GetString(job.MetadataOnly && job.Phase == CloudJobPhase.Succeeded
        ? "CloudPublication_CatalogPublished" : "CloudJob_Phase_" + job.Phase);

}
