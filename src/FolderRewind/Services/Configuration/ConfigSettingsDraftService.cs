using FolderRewind.Models;
using FolderRewind.History.Storage;
using FolderRewind.History.Domain;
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
    // Imported, impossible schedules stay visible for repair without blocking unrelated edits.
    internal bool HasNewInvalidSchedule()
    {
        var existing = _original.Automation.ScheduleEntries.Select(entry => entry.ToCandidate()).ToList();
        return Draft.Automation.ScheduleEntries.Select(entry => entry.ToCandidate())
            .Any(entry => !entry.IsValid && !existing.Remove(entry));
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
        // Opening History may initialize its format marker while this settings page is open.
        // Accept only the first supported marker. Changing an established binding still conflicts.
        bool initialized = expected.HistoryRepositoryBinding is null
            && current.HistoryRepositoryBinding?.FormatVersion == HistoryRepositoryDescriptor.CurrentFormatVersion;
        if (initialized) comparison.HistoryRepositoryBinding = null;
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
        if (initialized)
        {
            Draft.HistoryRepositoryBinding = ConfigSnapshotMapper.Copy(current.HistoryRepositoryBinding);
            baseline.HistoryRepositoryBinding = ConfigSnapshotMapper.Copy(current.HistoryRepositoryBinding);
        }
        CopyCloudRuntime(current.Cloud, Draft.Cloud);
        CopyCloudRuntime(current.Cloud, baseline.Cloud);
        _baseline = Serialize(baseline);
    }
    private static void CopyCloudRuntime(CloudSettings source, CloudSettings target)
    { target.LastRunUtc = source.LastRunUtc; target.LastExitCode = source.LastExitCode; target.LastErrorMessage = source.LastErrorMessage; }
    private static string Serialize(BackupConfig config) => JsonSerializer.Serialize(config, AppJsonContext.Default.BackupConfig);
    internal RecipeCommit? RecipeChange { get; set; }
    public Task<ConfigSaveResult> CommitAsync() => CommitAsync(default);
    public Task<ConfigSaveResult> CommitAsync(System.Threading.CancellationToken token, Action? validateBeforeApply = null)
        => CommitCoreAsync(token, validateBeforeApply, null, null);

    internal Task<ConfigSaveResult> CommitHandoffSourceAsync(ConfirmedHandoffSourceBinding confirmed,
        NativeHistoryConfigurationOperationGate.Lease operation, System.Threading.CancellationToken token)
        => CommitCoreAsync(token, confirmed.ValidatePath, operation, confirmed);

    private async Task<ConfigSaveResult> CommitCoreAsync(System.Threading.CancellationToken token, Action? validateBeforeApply,
        NativeHistoryConfigurationOperationGate.Lease? operation, ConfirmedHandoffSourceBinding? confirmedHandoff)
    {
        ConflictSections = [];
        var submitted = BackupConfigCloneService.CloneForRuntimeMutation(Draft, I18n.GetString("Common_Failed"));
#if NATIVE_ARTIFACT_ACCEPTANCE
        await Development.NativeArtifactAcceptance.PauseUiFixtureAsync("settings-save", token);
#endif
        await using var gate = operation is null ? await NativeHistoryConfigurationOperationGate.EnterAsync(_original.Id, token) : null;
        operation?.Require(new(_original.Id));
        RefreshBackupTimesAfterOperation();
        var configs = ConfigService.CurrentConfig.BackupConfigs;
        var current = configs.FirstOrDefault(c => c.Id == _original.Id);
        if (confirmedHandoff is null && HistoryHandoffNewLocationState.HasPending(_original.Id))
            return Failed(ConfigProjectSaveFailureKind.StaleRevision, I18n.GetString("HistoryHandoff_NewBindingPending"));
        if (confirmedHandoff is { } confirmed && (!confirmed.Intent.Receipt.ConfigId.Matches(_original.Id)
            || HistoryHandoffNewLocationState.Read(_original.Id)?.IntentId != confirmed.Intent.IntentId
            || submitted.SourceFolders.Count(confirmed.IsSource) != 1))
            return Failed(ConfigProjectSaveFailureKind.StaleRevision, I18n.GetString("HistoryHandoff_Changed"));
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
        if (submitted.Name != current.Name)
        {
            if (string.IsNullOrWhiteSpace(submitted.Name))
                return Failed(ConfigProjectSaveFailureKind.InvalidName, I18n.GetString("Setup_InvalidName"));
            var sameName = configs.FirstOrDefault(c => c.Id != submitted.Id
                && string.Equals(c.Name.Trim(), submitted.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (sameName is not null)
                return Failed(ConfigProjectSaveFailureKind.ConflictingName, I18n.GetString("Setup_InvalidName"), conflictId: sameName.Id, conflictName: sameName.Name);
        }
        var selectedParent = submitted.DestinationPath;
        if (submitted.StorageMode != current.StorageMode || !Enum.IsDefined(submitted.StorageMode))
            return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("FolderCopy_InvalidMode"));
        var folderCopy = submitted.StorageMode == BackupStorageMode.FolderCopy;
        var destinationChanged = !StringComparer.OrdinalIgnoreCase.Equals(FolderNameConflictService.NormalizeDestinationPath(selectedParent),
            FolderNameConflictService.NormalizeDestinationPath(current.DestinationPath));
        if (destinationChanged && !Path.IsPathFullyQualified(selectedParent))
            return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("Setup_InvalidDestination"), selectedParent);
        var configDirectory = ConfigService.ConfigDirectory;
        if (destinationChanged && !folderCopy && await ProjectArchiveStorage.HasRetainedStorageAsync(current, configDirectory, token))
            return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("BackupStorage_MoveRequired"), selectedParent);
        ProjectBackupRootReservation? chosenRoot = null;
        try
        {
            if (destinationChanged && !folderCopy)
                chosenRoot = await Task.Run(() => ProjectBackupRootReservation.Reserve(selectedParent, new(submitted.Id)), token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("BackupStorage_OwnershipUnavailable"), selectedParent); }
        using var rootReservation = chosenRoot;
        submitted.DestinationPath = rootReservation?.Root ?? (folderCopy ? selectedParent : current.DestinationPath);
        if (folderCopy)
        {
            var existingSlots = current.SourceFolders.ToDictionary(f => f.Id, StringComparer.Ordinal);
            foreach (var folder in submitted.SourceFolders)
            {
                if (!BackupSetupCoordinator.TryGetCopySlot(folder, out var slot)
                    || existingSlots.TryGetValue(folder.Id, out var prior) && prior.CopyFolderName is { } existingSlot
                        && !StringComparer.OrdinalIgnoreCase.Equals(existingSlot, slot))
                    return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("FolderCopy_InvalidSlot"));
                folder.CopyFolderName = slot;
            }
            var peers = configs.ToArray();
            var layoutError = await Task.Run(() => FolderCopyProjectLayout.Validate(submitted, peers, destinationChanged), token);
            if (layoutError.Length != 0) return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, layoutError, selectedParent);
        }
        var scopeChanged = JsonSerializer.Serialize(submitted.BackupScope, AppJsonContext.Default.BackupScopeSettings)
            != JsonSerializer.Serialize(current.BackupScope, AppJsonContext.Default.BackupScopeSettings)
            || submitted.ConsistencyIntent != current.ConsistencyIntent
            || submitted.Kind.OwnerId != current.Kind.OwnerId || submitted.Kind.KindId != current.Kind.KindId;
        var changedSources = submitted.SourceFolders.Where(source => destinationChanged || scopeChanged
            || current.SourceFolders.FirstOrDefault(prior => prior.Id == source.Id) is not { } previous
            || previous.Path != source.Path || previous.DisplayName != source.DisplayName
            || JsonSerializer.Serialize(previous.SourceScope, AppJsonContext.Default.BackupSourceScope)
                != JsonSerializer.Serialize(source.SourceScope, AppJsonContext.Default.BackupSourceScope)
            || JsonSerializer.Serialize(previous.BackupScopeOverride, AppJsonContext.Default.BackupScopeSettings)
                != JsonSerializer.Serialize(source.BackupScopeOverride, AppJsonContext.Default.BackupScopeSettings)).ToArray();
        var bindingChanged = submitted.Cloud.ConnectionProfileId != current.Cloud.ConnectionProfileId
            || submitted.Cloud.RemotePathSuffix != current.Cloud.RemotePathSuffix;
        try
        {
            if (changedSources.Length > 0)
            {
                var peers = configs.ToArray();
                if (!await Task.Run(() => FolderCopyProjectLayout.SourcesOutsideOtherCopies(submitted.Id, changedSources, peers), token))
                    return Failed(ConfigProjectSaveFailureKind.SourcePathOverlap, I18n.GetString("Setup_PathOverlap"), submitted.DestinationPath);
                var problem = await Task.Run(() => BackupSetupCoordinator.ValidateSources(submitted, changedSources,
                    submitted.SourceFolders.Except(changedSources), confirmedHandoff: confirmedHandoff), token);
                if (problem.Length != 0)
                    return Failed(ConfigProjectSaveFailureKind.SourcePathOverlap, problem, submitted.DestinationPath);
            }
            if (!folderCopy && Path.IsPathFullyQualified(submitted.DestinationPath))
                foreach (var source in bindingChanged ? submitted.SourceFolders.ToArray() : changedSources)
                {
                    var slots = BackupSetupCoordinator.GetStorageSlots(submitted.DestinationPath, source).ToArray();
                    using var storage = await Task.Run(() => ProjectArchiveStorage.Ownership.PinAsync(new(submitted.Id), slots, token,
                        new SourceId(Guid.Parse(source.Id)), includeRegistrations: changedSources.Contains(source), includeOwnRegistrations: false), token);
                }
            if (rootReservation is not null)
                await Task.Run(() => rootReservation.Record(configDirectory), token);
        }
        catch (HistoryStorageConflictException error) when (!error.Conflict.OwnershipUnknown || changedSources.Length > 0)
        {
            var conflict = error.Conflict;
            return Failed(ConfigProjectSaveFailureKind.ConflictingBackupRoot,
                I18n.GetString("Setup_InvalidDestination"), conflict.Path, conflict.Project.StoredConfigId ?? conflict.Project.Id.Value, conflict.Project.Name);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (destinationChanged || changedSources.Length > 0)
                return Failed(ConfigProjectSaveFailureKind.InvalidBackupRoot, I18n.GetString("BackupStorage_OwnershipUnavailable"), submitted.DestinationPath);
        }
        ConfigMutationProtection.RequireWritable(current);
        validateBeforeApply?.Invoke();
        submitted.HistoryRepositoryBinding = ConfigSnapshotMapper.Copy(current.HistoryRepositoryBinding);
        CopyCloudRuntime(current.Cloud, submitted.Cloud);
        foreach (var source in submitted.SourceFolders)
            if (current.SourceFolders.FirstOrDefault(f => f.Id == source.Id) is { } savedSource) source.LastBackupTime = savedSource.LastBackupTime;
        var replacement = BackupConfigCloneService.CloneForRuntimeMutation(submitted, I18n.GetString("Common_Failed"));
        var cloudChanged = !folderCopy && (replacement.Cloud.Enabled != current.Cloud.Enabled || replacement.Cloud.PublishMetadataOnly != current.Cloud.PublishMetadataOnly
            || replacement.Cloud.RemotePathSuffix != current.Cloud.RemotePathSuffix
            || replacement.Cloud.ConnectionProfileId != current.Cloud.ConnectionProfileId
            || replacement.Cloud.WritableEvidence != current.Cloud.WritableEvidence);
        if (cloudChanged)
            await CloudSyncService.CloseCloudAdmissionAsync(current, token);
        var cloudRuntime = cloudChanged ? await History.Application.NativeHistoryCoreGateway.EnsureReadyAsync(current, token) : null;
        await using var cloudGate = cloudRuntime is not null ? await cloudRuntime.MutationGate.EnterAsync(token) : null;
        replacement.ConfigRevision = confirmedHandoff?.Revision ?? Guid.NewGuid().ToString("N");
        var index = configs.IndexOf(current);
        try { await ConfigEditTransaction.ApplyAsync(() =>
        {
            validateBeforeApply?.Invoke();
            CloudConnectionCatalog.ClearInlineConnection(replacement.Cloud);
            if (cloudRuntime is not null)
            {
                var admit = CloudSyncService.HasAutomaticCloudPermission(replacement);
                cloudRuntime.CloudJobs.ConfigureAdmission(admit
                    ? CloudSyncService.FreezeTarget(replacement) : null, replacement.Cloud.PublishMetadataOnly);
                cloudRuntime.Repository.CloudAdmissionExpected = admit;
            }
            RecipeChange?.Apply();
            configs[index] = replacement;
        }, () =>
        {
            RecipeChange?.Rollback();
            configs[index] = current;
            if (cloudRuntime is not null)
            {
                var admit = CloudSyncService.HasAutomaticCloudPermission(current);
                cloudRuntime.CloudJobs.ConfigureAdmission(admit ? CloudSyncService.FreezeTarget(current) : null,
                    current.Cloud.PublishMetadataOnly);
                cloudRuntime.Repository.CloudAdmissionExpected = admit;
            }
        }, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed")); }
        catch (ConfigEditRollbackException) { rootReservation?.Keep(); throw; }
        rootReservation?.Keep();
        _original = replacement;
        _expected = Serialize(replacement);
        if (Draft.DestinationPath == selectedParent) Draft.DestinationPath = replacement.DestinationPath;
        Draft.ConfigRevision = replacement.ConfigRevision;
        if (Draft.Cloud.ConnectionProfileId == submitted.Cloud.ConnectionProfileId) Draft.Cloud.ConnectionProfileId = replacement.Cloud.ConnectionProfileId;
        if (Draft.Cloud.RemotePathSuffix == submitted.Cloud.RemotePathSuffix) Draft.Cloud.RemotePathSuffix = replacement.Cloud.RemotePathSuffix;
        if (Draft.Cloud.BindingRevision == submitted.Cloud.BindingRevision) Draft.Cloud.BindingRevision = replacement.Cloud.BindingRevision;
        LastCommittedSnapshot = ConfigSnapshotMapper.Copy(replacement);
        LastCommittedHandoff = replacement.SourceFolders.Count == 0 ? null
            : new(replacement, replacement.Id, replacement.ConfigRevision, replacement.SourceFolders.Select(f => f.Id));
        _baseline = Serialize(LastCommittedSnapshot);
        if (!folderCopy)
        {
            CloudSyncService.ResumeCloudJobs(replacement);
            HistoryMaintenanceService.ConfigurationChanged(replacement.Id);
        }
        return new() { Success = true };

        ConfigSaveResult Failed(ConfigProjectSaveFailureKind kind, string message, string? backupRoot = null,
            string? conflictId = null, string? conflictName = null)
            => new()
            {
                ErrorMessage = message,
                ProjectFailure = new(kind, _original.Id, current?.Name ?? _original.Name, current?.ConfigRevision,
                    backupRoot, conflictId, conflictName)
            };
    }
    internal static string SectionLabel(string section) => I18n.GetString("SettingsConflict_" + (section switch
    {
        "Cloud" => "Cloud", "SourceFolders" => "Sources", "Archive" => "Archive", "Automation" => "Automation",
        "Filters" => "Filters", "BackupScope" or "MinecraftRegionBackupEnabled" => "Scope", "Deleted" => "Deleted", "Replaced" => "Replaced", _ => "General"
    }));
}
