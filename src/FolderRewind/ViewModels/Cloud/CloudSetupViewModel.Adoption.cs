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
    internal sealed record AdoptionPreview(CloudAdoptionHistory History, long Revision, string? ExistingName, string? ExistingRevision,
        CloudAdoptionIntent? Pending);

    internal async Task<AdoptionPreview?> PreviewAdoptionAsync(CancellationToken token)
    {
        try
        {
            var repository = SelectedRecoveryRepository ?? throw new InvalidOperationException(I18n.GetString("CloudAdoption_CurrentHistoryRequired"));
            var revision = _revision;
            using var connection = CreateDiscoveryContext();
            var target = CurrentDiscoveryTarget(connection);
            if (target != _discoveryTarget) throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
            var history = await CloudAdoptionHistoryReader.ReadAsync(target, repository, GetDiscoveryReader(connection), token);
            if (_disposed || revision != _revision || target != CurrentDiscoveryTarget(connection)) return null;
            var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(config => repository.ConfigId.Matches(config.Id));
            var pending = current is null ? CloudAdoptionStateStore.Load(ConfigService.ConfigDirectory, repository.ConfigId) : null;
            return new(history, revision, current?.Name, current?.ConfigRevision, pending?.Target.Key == target.Key ? pending : null);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ReportAdoptionFailure(error);
            return null;
        }
    }

    internal async Task<CloudAdoptionResult?> AdoptAsync(AdoptionPreview preview, CloudAdoptionSelection selection, CancellationToken token)
    {
        try
        {
            using var connection = CreateDiscoveryContext();
            var target = CurrentDiscoveryTarget(connection);
            if (_disposed || preview.Revision != _revision || preview.History.Target != target
                || SelectedRecoveryRepository?.ConfigId != preview.History.Repository.ConfigId)
                throw new InvalidOperationException(I18n.GetString("CloudAdoption_HistoryChanged"));
            var result = await CloudAdoptionService.BeginAsync(preview.History, selection, GetDiscoveryReader(connection), connection, token);
            if (result.ExistingProject)
            {
                Message = I18n.GetString("CloudAdoption_Reconnected");
                RecordCheck("cloud.adoption-reconnected", OnboardingCheckState.Ready, Message);
            }
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ReportAdoptionFailure(error);
            return null;
        }
    }

    private void ReportAdoptionFailure(Exception error)
    {
        if (error is IOException && RcloneConnectionDiagnostics.Code(error, "") is { Length: > 0 }
            || error is RcloneProcessException) { ReportConnectionFailure(error); return; }
        RcloneCredentialDiagnosticReporter.Report(error, nameof(CloudSetupViewModel));
        Message = error.Message.StartsWith("CloudAdoption_", StringComparison.Ordinal)
            ? I18n.GetString(error.Message) : CloudCommandSecurity.Redact(error.Message);
        RecordCheck("cloud.adoption-needs-input", OnboardingCheckState.NeedsInput, Message);
    }
}
