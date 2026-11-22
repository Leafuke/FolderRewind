using FolderRewind.Models;
using System;
using System.Linq;
using System.Text.Json;
using System.IO;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed class ConfigSettingsDraftService
{
    private BackupConfig _original;
    private string _expected;
    private string _baseline;
    public BackupConfig Draft { get; }
    internal BackupConfig? LastCommittedSnapshot { get; private set; }
    internal BackupConfigurationHandoff? LastCommittedHandoff { get; private set; }
    internal string[] ConflictSections { get; private set; } = [];
    public ConfigSettingsDraftService(BackupConfig original)
    {
        _original = original;
        _expected = Serialize(original);
        Draft = BackupConfigCloneService.CloneForRuntimeMutation(original, I18n.GetString("Common_Failed"));
        _baseline = Serialize(Draft);
    }
    public bool IsDirty => Serialize(Draft) != _baseline;
    internal string[] UnsavedSections => ConfigDraftComparison.ChangedSections(_baseline, Serialize(Draft));
    public void AcceptInitialNormalization() => _baseline = Serialize(Draft);
    // A backup updates timestamps in the saved configuration. Rebase only those known
    // runtime facts; unrelated configuration edits must still produce a stale-draft error.
    internal void RefreshBackupTimesAfterOperation()
    {
        var current = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(c => c.Id == _original.Id);
        if (current is null || !ReferenceEquals(current, _original)) return;
        var expected = JsonSerializer.Deserialize(_expected, AppJsonContext.Default.BackupConfig)!;
        var comparison = ConfigSnapshotMapper.Copy(current);
        foreach (var folder in comparison.SourceFolders)
        {
            var prior = expected.SourceFolders.FirstOrDefault(f => f.Id == folder.Id);
            if (prior is not null) folder.LastBackupTime = prior.LastBackupTime;
        }
        if (!ConfigDraftComparison.OnlyRuntimeFactsChanged(_expected, Serialize(comparison))) return;
        var baseline = JsonSerializer.Deserialize(_baseline, AppJsonContext.Default.BackupConfig)!;
        foreach (var saved in current.SourceFolders)
        {
            var draftFolder = Draft.SourceFolders.FirstOrDefault(f => f.Id == saved.Id);
            var baselineFolder = baseline.SourceFolders.FirstOrDefault(f => f.Id == saved.Id);
            if (draftFolder is not null) draftFolder.LastBackupTime = saved.LastBackupTime;
            if (baselineFolder is not null) baselineFolder.LastBackupTime = saved.LastBackupTime;
        }
        _expected = Serialize(current);
        CopyCloudRuntime(current.Cloud, Draft.Cloud);
        CopyCloudRuntime(current.Cloud, baseline.Cloud);
        _baseline = Serialize(baseline);
    }
    private static void CopyCloudRuntime(CloudSettings source, CloudSettings target)
    { target.LastRunUtc = source.LastRunUtc; target.LastExitCode = source.LastExitCode; target.LastErrorMessage = source.LastErrorMessage; }
    private static string Serialize(BackupConfig config) => JsonSerializer.Serialize(config, AppJsonContext.Default.BackupConfig);
    public Task<ConfigSaveResult> CommitAsync() => CommitAsync(default);
    public async Task<ConfigSaveResult> CommitAsync(System.Threading.CancellationToken token, Action? validateBeforeApply = null)
    {
        ConflictSections = [];
        var submitted = BackupConfigCloneService.CloneForRuntimeMutation(Draft, I18n.GetString("Common_Failed"));
#if NATIVE_ARTIFACT_ACCEPTANCE
        await Development.NativeArtifactAcceptance.PauseUiFixtureAsync("settings-save", token);
#endif
        await using var gate = await NativeHistoryConfigurationOperationGate.EnterAsync(_original.Id, token);
        RefreshBackupTimesAfterOperation();
        var configs = ConfigService.CurrentConfig.BackupConfigs;
        var current = configs.FirstOrDefault(c => c.Id == _original.Id);
        if (current is null || !ReferenceEquals(current, _original) || Serialize(current) != _expected)
        {
            ConflictSections = current is null ? ["Deleted"] : ConfigDraftComparison.ChangedSections(_expected, Serialize(current));
            if (ConflictSections.Length == 0) ConflictSections = ["Replaced"];
            using var expectedDocument = JsonDocument.Parse(_expected);
            var expectedRevision = expectedDocument.RootElement.GetProperty("ConfigRevision").GetString();
            LogService.LogWarning($"Settings commit conflict: Project={_original.Id}; ExpectedRevision={expectedRevision}; CurrentRevision={current?.ConfigRevision}; Replaced={!ReferenceEquals(current, _original)}; Sections={string.Join(',', ConflictSections)}", nameof(ConfigSettingsDraftService));
            return Failed(current is null ? ConfigProjectSaveFailureKind.ProjectMissing : ConfigProjectSaveFailureKind.StaleRevision,
                I18n.Format("SettingsProject_Conflict", string.Join(", ", ConflictSections.Select(SectionLabel))));
        }
        if (string.IsNullOrWhiteSpace(submitted.Name))
            return Failed(ConfigProjectSaveFailureKind.InvalidName, I18n.GetString("Setup_InvalidName"));
        var sameName = configs.FirstOrDefault(c => c.Id != submitted.Id
            && string.Equals(c.Name.Trim(), submitted.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (sameName is not null)
            return Failed(ConfigProjectSaveFailureKind.ConflictingName, I18n.GetString("Setup_InvalidName"), conflict: sameName);
        if (string.IsNullOrWhiteSpace(submitted.DestinationPath))
            return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("Setup_InvalidDestination"), submitted.DestinationPath);
        var sameRoot = configs.FirstOrDefault(c => c.Id != submitted.Id && string.Equals(
            FolderNameConflictService.NormalizeDestinationPath(c.DestinationPath),
            FolderNameConflictService.NormalizeDestinationPath(submitted.DestinationPath), StringComparison.OrdinalIgnoreCase));
        if (sameRoot is not null)
            return Failed(ConfigProjectSaveFailureKind.ConflictingBackupRoot, I18n.GetString("Setup_InvalidDestination"), submitted.DestinationPath, sameRoot);
        if (submitted.DestinationPath != current.DestinationPath)
        {
            if (!Path.IsPathFullyQualified(submitted.DestinationPath))
                return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("Setup_InvalidDestination"), submitted.DestinationPath);
            foreach (var source in submitted.SourceFolders)
            {
                if (!BackupStoragePathService.TryResolveBackupStoragePaths(submitted.DestinationPath, source.DisplayName, source.Path,
                    out _, out var archivePath, out var metadataPath)
                    || !BackupPathOverlapPolicy.Validate(source.Path, submitted.DestinationPath, archivePath, metadataPath).IsSafe)
                    return Failed(ConfigProjectSaveFailureKind.SourcePathOverlap, I18n.GetString("Setup_PathOverlap"), submitted.DestinationPath);
            }
        }
        ConfigMutationProtection.RequireWritable(current);
        validateBeforeApply?.Invoke();
        CopyCloudRuntime(current.Cloud, submitted.Cloud);
        foreach (var source in submitted.SourceFolders)
            if (current.SourceFolders.FirstOrDefault(f => f.Id == source.Id) is { } savedSource) source.LastBackupTime = savedSource.LastBackupTime;
        var replacement = BackupConfigCloneService.CloneForRuntimeMutation(submitted, I18n.GetString("Common_Failed"));
        var cloudChanged = replacement.Cloud.Enabled != current.Cloud.Enabled || replacement.Cloud.RemotePathSuffix != current.Cloud.RemotePathSuffix
            || replacement.Cloud.ConnectionProfileId != current.Cloud.ConnectionProfileId
            || replacement.Cloud.WritableEvidence != current.Cloud.WritableEvidence;
        if (cloudChanged)
            await CloudSyncService.CloseCloudAdmissionAsync(current, token);
        var cloudRuntime = cloudChanged ? await History.Application.NativeHistoryCoreGateway.EnsureReadyAsync(current, token) : null;
        await using var cloudGate = cloudRuntime is not null ? await cloudRuntime.MutationGate.EnterAsync(token) : null;
        replacement.ConfigRevision = Guid.NewGuid().ToString("N");
        var index = configs.IndexOf(current);
        await ConfigEditTransaction.ApplyAsync(() =>
        {
            validateBeforeApply?.Invoke();
            CloudConnectionCatalog.ClearInlineConnection(replacement.Cloud);
            if (cloudRuntime is not null)
            {
                cloudRuntime.CloudJobs.ConfigureAdmission(replacement.Cloud.Enabled && replacement.Cloud.WritableEvidence.Length != 0
                    ? CloudSyncService.FreezeTarget(replacement) : null);
                cloudRuntime.Repository.CloudAdmissionExpected = replacement.Cloud.Enabled && replacement.Cloud.WritableEvidence.Length != 0;
            }
            configs[index] = replacement;
        }, () =>
        {
            configs[index] = current;
            if (cloudRuntime is not null)
            {
                cloudRuntime.CloudJobs.ConfigureAdmission(current.Cloud.Enabled && current.Cloud.WritableEvidence.Length != 0 ? CloudSyncService.FreezeTarget(current) : null);
                cloudRuntime.Repository.CloudAdmissionExpected = current.Cloud.Enabled && current.Cloud.WritableEvidence.Length != 0;
            }
        }, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"));
        _original = replacement;
        _expected = Serialize(replacement);
        Draft.ConfigRevision = replacement.ConfigRevision;
        if (Draft.Cloud.ConnectionProfileId == submitted.Cloud.ConnectionProfileId) Draft.Cloud.ConnectionProfileId = replacement.Cloud.ConnectionProfileId;
        if (Draft.Cloud.RemotePathSuffix == submitted.Cloud.RemotePathSuffix) Draft.Cloud.RemotePathSuffix = replacement.Cloud.RemotePathSuffix;
        if (Draft.Cloud.BindingRevision == submitted.Cloud.BindingRevision) Draft.Cloud.BindingRevision = replacement.Cloud.BindingRevision;
        LastCommittedSnapshot = ConfigSnapshotMapper.Copy(replacement);
        LastCommittedHandoff = replacement.SourceFolders.Count == 0 ? null
            : new(replacement, replacement.Id, replacement.ConfigRevision, replacement.SourceFolders.Select(f => f.Id));
        _baseline = Serialize(LastCommittedSnapshot);
        CloudSyncService.ResumeCloudJobs(replacement);
        HistoryMaintenanceService.ConfigurationChanged(replacement.Id);
        return new() { Success = true };

        ConfigSaveResult Failed(ConfigProjectSaveFailureKind kind, string message, string? backupRoot = null, BackupConfig? conflict = null)
            => new()
            {
                ErrorMessage = message,
                ProjectFailure = new(kind, _original.Id, current?.Name ?? _original.Name, current?.ConfigRevision,
                    backupRoot, conflict?.Id, conflict?.Name)
            };
    }
    internal static string SectionLabel(string section) => I18n.GetString("SettingsConflict_" + (section switch
    {
        "Cloud" => "Cloud", "SourceFolders" => "Sources", "Archive" => "Archive", "Automation" => "Automation",
        "Filters" => "Filters", "BackupScope" => "Scope", "Deleted" => "Deleted", "Replaced" => "Replaced", _ => "General"
    }));
}
