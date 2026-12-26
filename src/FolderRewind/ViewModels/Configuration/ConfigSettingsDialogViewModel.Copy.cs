using CommunityToolkit.Mvvm.Input;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.KnotLink;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class ConfigSettingsDialogViewModel
{
    private readonly SourceReceiptLoader _copyReceipts = new();
    private BackupConfig? _copyReceiptProject;
    private ManagedFolder[] _copyReceiptSources = [];
    private readonly Dictionary<string, ManagedFolder> _receiptsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _copyRowById = new(StringComparer.Ordinal);
    private FolderCopyLockedFile? _lockedFile;
    private bool _lockedFileCanBeSuggested;
    private bool _lockedFileIsWorldData;

    public bool IsFolderCopy => Config.StorageMode == BackupStorageMode.FolderCopy;
    public bool IsVersionHistory => Config.StorageMode == BackupStorageMode.VersionHistory;
    public string StorageModeText => FolderCopyPresentation.StorageModeName(Config.StorageMode);
    public string DestinationTitle => I18n.GetString(IsFolderCopy ? "FolderCopy_DestinationTitle" : "SettingsCard_ConfigSettingsDialog_DestPath.Header");
    public string DestinationDescription => I18n.GetString(IsFolderCopy ? "FolderCopy_DestinationDescription" : "ConfigSettingsDialog_DestPathDesc.Text");
    public string CopyAwareScopeWarning => I18n.GetString(IsFolderCopy ? "FolderCopy_PartialScope" : "ConfigSettingsDialog_BackupScopePartialWarning.Text");
    public string NewOtherModeText => I18n.Format("FolderCopy_NewOtherMode", FolderCopyPresentation.StorageModeName(
        IsFolderCopy ? BackupStorageMode.VersionHistory : BackupStorageMode.FolderCopy));
    public BatchObservableCollection<ConfigCopySourceRow> CopySources { get; } = new();
    public IAsyncRelayCommand<ConfigCopySourceRow> VerifyCopyCommand { get; private set; } = null!;
    public bool CanUseSavedCopies => IsFolderCopy && !HasUnsavedChanges && CanStartSettingsOperation;
    public bool CanCreateOtherMode => (IsFolderCopy || IsVersionHistory) && !HasUnsavedChanges && CanStartSettingsOperation;
    public bool HasLockedFile => _lockedFile is not null;
    public string LockedFileHint
    {
        get
        {
            if (_lockedFile is not { } file) return string.Empty;
            var hint = I18n.Format(IsBackupWhitelistMode ? "FolderCopy_FilterWhitelistHint"
                : _lockedFileCanBeSuggested ? "FolderCopy_FilterBlacklistHint" : "FolderCopy_FilterReviewHint",
                file.SourceRoot, file.RelativePath);
            return _lockedFileIsWorldData ? hint + Environment.NewLine + I18n.GetString("FolderCopy_FilterWorldWarning") : hint;
        }
    }

    private void InitializeCopyActions()
    {
        VerifyCopyCommand = new AsyncRelayCommand<ConfigCopySourceRow>(async (row, token) =>
        {
            try
            {
                var project = RequireSavedCopyProject();
                var source = row is null ? null : RequireSavedCopySource(project, row.SourceId);
                await BackupService.VerifyFolderCopyAsync(project, source, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (NotificationService.WasExceptionReported(error)) { }
            catch (Exception error) { ReportSettingsError(error.Message); }
        }, _ => CanUseSavedCopies && Config.SourceFolders.Count != 0);
        VerifyCopyCommand.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(IAsyncRelayCommand.IsRunning)) return;
            RaiseCopyCommands();
            SaveCommand?.NotifyCanExecuteChanged();
            ActionCommand?.NotifyCanExecuteChanged();
        };
        _actionLifetime.StateChanged += RaiseCopyCommands;
    }

    private void RaiseCopyCommands()
    {
        OnPropertyChanged(nameof(CanUseSavedCopies));
        OnPropertyChanged(nameof(CanCreateOtherMode));
        VerifyCopyCommand?.NotifyCanExecuteChanged();
    }

    internal Task OpenCopyAsync(string sourceId) => _actionLifetime.RunAsync(token =>
    {
        var project = RequireSavedCopyProject();
        return FolderCopyPresentation.OpenAsync(project, RequireSavedCopySource(project, sourceId), token);
    });

    private BackupConfig RequireSavedCopyProject()
    {
        var project = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value => value.Id == Config.Id);
        if (project?.StorageMode != BackupStorageMode.FolderCopy || project.ConfigRevision != Config.ConfigRevision)
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        return project;
    }

    private static ManagedFolder RequireSavedCopySource(BackupConfig project, string id)
        => project.SourceFolders.FirstOrDefault(source => source.Id == id)
            ?? throw new InvalidOperationException(I18n.GetString("BackupService_Folder_SourceNotFound"));

    internal PathFilterRule? PrepareLockedCopyFile(FolderCopyLockedFile? lockedFile)
    {
        var source = lockedFile is null ? null : FolderCopyPresentation.FindLockedSource(Config, lockedFile);
        _lockedFile = source is null ? null : lockedFile;
        var rule = source is null || lockedFile is null ? null
            : FolderCopyPresentation.ExactLockedFileRule(Config, source, lockedFile.RelativePath);
        _lockedFileCanBeSuggested = rule is not null;
        _lockedFileIsWorldData = _lockedFile is { } file && FolderCopyPresentation.NeedsWorldDataWarning(Config, file.RelativePath);
        OnPropertyChanged(nameof(HasLockedFile));
        OnPropertyChanged(nameof(LockedFileHint));
        return rule;
    }

    private void RaiseCopyModeProperties()
    {
        OnPropertyChanged(nameof(IsFolderCopy));
        OnPropertyChanged(nameof(IsVersionHistory));
        OnPropertyChanged(nameof(StorageModeText));
        OnPropertyChanged(nameof(DestinationTitle));
        OnPropertyChanged(nameof(DestinationDescription));
        OnPropertyChanged(nameof(CopyAwareScopeWarning));
        OnPropertyChanged(nameof(NewOtherModeText));
        OnPropertyChanged(nameof(BackupWhitelistCleanWarningText));
        RaiseCopyCommands();
        if (IsFolderCopy && _editingDraft is not null) ObserveCopyReceipts();
        else
        {
            StopObservingCopyReceipts();
            RefreshCopySources();
        }
    }

    internal void ObserveCopyReceipts()
    {
        if (!IsFolderCopy) return;
        ConfigService.Saved -= RefreshCopyReceiptProject;
        ConfigService.Saved += RefreshCopyReceiptProject;
        RefreshCopyReceiptProject();
    }

    internal void StopObservingCopyReceipts()
    {
        ConfigService.Saved -= RefreshCopyReceiptProject;
        foreach (var source in _copyReceiptSources) source.PropertyChanged -= OnCopyReceiptChanged;
        _copyReceipts.Select(null);
        _copyReceiptSources = [];
        _receiptsById.Clear();
        _copyRowById.Clear();
        _copyReceiptProject = null;
    }

    private void RefreshCopyReceiptProject()
    {
        var project = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value => value.Id == Config.Id);
        if (ReferenceEquals(project, _copyReceiptProject) && project is not null &&
            project.SourceFolders.SequenceEqual(_copyReceiptSources)) return;

        foreach (var source in _copyReceiptSources) source.PropertyChanged -= OnCopyReceiptChanged;
        _copyReceiptProject = project;
        _copyReceiptSources = project?.SourceFolders.ToArray() ?? [];
        _receiptsById.Clear();
        foreach (var source in _copyReceiptSources)
        {
            _receiptsById.TryAdd(source.Id, source);
            source.PropertyChanged += OnCopyReceiptChanged;
        }
        _copyReceipts.Select(project);
        RefreshCopySources();
    }

    private void OnCopyReceiptChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ManagedFolder.LastResult) || sender is not ManagedFolder source
            || !ReferenceEquals(_receiptsById.GetValueOrDefault(source.Id), source)
            || !_copyRowById.TryGetValue(source.Id, out var row)
            || row >= Config.SourceFolders.Count || row >= CopySources.Count
            || Config.SourceFolders[row].Id != source.Id) return;

        var replacement = CreateCopyRow(Config.SourceFolders[row]);
        if (CopySources[row] != replacement) CopySources[row] = replacement;
    }

    private void RefreshCopySources()
    {
        _copyRowById.Clear();
        if (!IsFolderCopy) { CopySources.ReplaceAll([]); return; }
        var rows = new ConfigCopySourceRow[Config.SourceFolders.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            var source = Config.SourceFolders[i];
            _copyRowById.TryAdd(source.Id, i);
            rows[i] = CreateCopyRow(source);
        }
        CopySources.ReplaceAll(rows);
    }

    private ConfigCopySourceRow CreateCopyRow(ManagedFolder source)
    {
        var target = FolderCopyPresentation.TargetPath(Config, source);
        var receipt = _receiptsById.GetValueOrDefault(source.Id)?.LastResult is { } last
            && FolderCopyPresentation.PathsMatch(target, last.CopyDestination) ? last : null;
        var complete = receipt?.LastCompleteCopyUpdate is { } date
            ? UserDisplayFormatter.LongDateTime(date.LocalDateTime) : I18n.GetString("FolderCopy_NoCompleteUpdate");
        var binding = Config.Kind.OwnerId == "com.folderrewind.minerewind"
            ? I18n.GetString(MinecraftInteropService.GetFolderCopyBindingStatusKey(Config.Id, source.Id)) : string.Empty;
        return new ConfigCopySourceRow(source.Id, source.DisplayName, source.Path, target,
            I18n.Format("FolderCopy_LastComplete", complete), receipt?.CopySummary ?? string.Empty, binding);
    }
}

public sealed record ConfigCopySourceRow(string SourceId, string Name, string SourcePath, string TargetPath,
    string LastComplete, string LatestResult, string BindingStatus);
