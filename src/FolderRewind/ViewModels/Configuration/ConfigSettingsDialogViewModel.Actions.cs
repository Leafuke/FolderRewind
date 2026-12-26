using CommunityToolkit.Mvvm.Input;
using FolderRewind.Models;
using FolderRewind.History.Application;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;

namespace FolderRewind.ViewModels;

public sealed partial class ConfigSettingsDialogViewModel
{
    private readonly SettingsSaveController _saveController = new();
    private IConfigSettingsActions? _actions;
    private readonly AsyncCommandLifetime _actionLifetime = new(ex => ReportSettingsError(ex.Message));
    internal IAsyncRelayCommand<ConfigSettingsAction> ActionCommand { get; private set; } = null!;
    internal IRelayCommand<ConfigSettingsEditRequest> EditCommand { get; private set; } = null!;
    public IAsyncRelayCommand SaveCommand { get; private set; } = null!;
    public bool LastSaveSucceeded { get; private set; }
    internal Func<Task<ConfigSaveResult>>? SaveDraft { get; set; }
    private bool CanStartSettingsOperation => _actionLifetime.CanExecute && !_savingDraft && !_saveController.IsSaving
        && !_semanticCheckpointRunning && VerifyCopyCommand?.IsRunning != true;
    private void InitializeActions(IConfigSettingsActions actions)
    {
        _actions = actions;
        InitializeSemanticCommands();
        InitializeCopyActions();
        EditCommand = new RelayCommand<ConfigSettingsEditRequest>(ApplyDraftEdit);
        ActionCommand = new AsyncRelayCommand<ConfigSettingsAction>(
            (action, token) => _actionLifetime.RunAsync(ct => _actions.ExecuteAsync(action, ct), token),
            _ => CanStartSettingsOperation);
        SaveCommand = new AsyncRelayCommand(async () =>
        {
            _savingDraft = true;
            RefreshDraftState();
            RefreshCleanupActions();
            try
            {
                LastSaveSucceeded = await _saveController.SaveAsync(ValidateForSave, SaveDraft ?? (() => ConfigService.SaveAsync()), ReportSettingsError);
                _draftSaveResult = LastSaveSucceeded;
                RefreshCleanupActions();
            }
            finally { _savingDraft = false; RefreshDraftState(); RefreshCleanupActions(); }
        }, () => CanStartSettingsOperation && (_editingDraft is null || HasUnsavedChanges));
    }

    private static void ReportSettingsError(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) message = I18n.GetString("Common_Failed");
        LogService.LogError(message, nameof(ConfigSettingsDialogViewModel));
        NotificationService.ShowError(message, I18n.GetString("Common_Failed"));
    }

    private string? ValidateForSave()
    {
        if (_automation.ScheduleEntries.Any(entry => !entry.ToCandidate().IsValid)
            && (_editingDraft is null || _editingDraft.HasNewInvalidSchedule()))
            return I18n.GetString("Schedule_InvalidDate");
        try { FolderTransferService.OrdinaryPath("check:", FolderTransferDirectory); }
        catch (Exception) { return I18n.GetString("ProjectCloud_InvalidDirectory"); }
        RefreshSemanticAvailability();
        if (IsVersionHistory && ExperimentalSemanticBackupEnabled && _semanticUnavailableReason is not null)
            return I18n.GetString(_semanticUnavailableReason);
        foreach (var folder in _editingDraft is null && IsVersionHistory ? Config.SourceFolders ?? new ObservableCollection<ManagedFolder>() : [])
        {
            if (!BackupStoragePathService.TryResolveBackupStoragePaths(
                    Config.DestinationPath,
                    folder.DisplayName,
                    folder.Path,
                    out _,
                    out var backupSubDir,
                    out var metadataDir))
            {
                return I18n.GetString("BackupService_Log_InvalidStorageFolderName");
            }

            var overlap = BackupPathOverlapPolicy.Validate(folder.Path, backupSubDir, metadataDir);
            if (!overlap.IsSafe)
            {
                return I18n.Format(
                    "BackupService_Folder_SourceDestinationOverlap",
                    overlap.SourcePath,
                    overlap.TargetPath);
            }
        }

        string errorMessage;
        if (IsVersionHistory && !TryValidateAndNormalizeAdditionalSevenZipArguments(out errorMessage))
        {
            return errorMessage;
        }

        if (!TryValidateFilters(out errorMessage))
        {
            return errorMessage;
        }

        if (!TryValidateBackupScope(out errorMessage))
        {
            return errorMessage;
        }


        return null;
    }

    public string ConfigFilePath => ConfigService.ConfigFilePath;
    internal void SelectConfigKind(PluginConfigKindOption option)
    {
        PluginService.ApplyConfigKind(Config, option, applyEncryption: false);
        RefreshBackupScopeOptions();
        RefreshDraftState(edited: true);
    }
    internal System.Collections.Generic.IReadOnlyList<PluginConfigKindOption> GetConfigKindOptions() => PluginService.GetAllSupportedConfigKinds();
    internal PluginConfigKindOption ResolveConfigKind() => PluginService.ResolveConfigKindOption(Config);

    internal void ActivateActions() => _actionLifetime.Activate();
    internal void CancelActions() => _actionLifetime.Deactivate();
}
