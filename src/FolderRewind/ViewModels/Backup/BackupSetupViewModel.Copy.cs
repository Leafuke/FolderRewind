using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.ViewModels;

public sealed partial class BackupSetupViewModel
{
    public bool IsFolderCopy => Draft.StorageMode == BackupStorageMode.FolderCopy;
    public bool ShowStorageModePicker => _recipe == null && (IsContent || IsLocation);
    public bool ShowCopySlots => IsLocation && IsFolderCopy;
    public bool ShowCopyReview => IsReview && IsFolderCopy;
    public bool ShowVersionReview => IsReview && Draft.StorageMode == BackupStorageMode.VersionHistory;
    public string StorageModeDisplay => FolderCopyPresentation.StorageModeName(Draft.StorageMode);
    public string StorageModeDescription => I18n.GetString(IsFolderCopy ? "FolderCopy_RetainsDeleted" : "FolderCopy_VersionDescription");
    public IReadOnlyList<SetupCopySlotRow> CopySlots { get; private set; } = [];

    public int StorageModeIndex
    {
        get => Draft.StorageMode switch
        {
            BackupStorageMode.VersionHistory => 0,
            BackupStorageMode.FolderCopy => 1,
            _ => -1
        };
        set
        {
            if (_created || IsBusy || !ShowStorageModePicker || value is < 0 or > 1 || value == StorageModeIndex) return;
            Draft.StorageMode = value == 1 ? BackupStorageMode.FolderCopy : BackupStorageMode.VersionHistory;
            if (IsFolderCopy) Draft.IsEncrypted = false;
            RefreshKindChoices();
            RefreshCopySlots();
            NotifyStorageMode();
            Message = string.Empty;
        }
    }

    private void RefreshKindChoices()
    {
        _updatingKinds = true;
        try
        {
            _kinds = IsFolderCopy ? _availableKinds.Where(kind => !kind.IsEncrypted).ToArray() : _availableKinds;
            _selectedKind = Array.FindIndex(_kinds, kind => kind.Kind.OwnerId == Draft.Kind.OwnerId
                && kind.Kind.KindId == Draft.Kind.KindId && kind.IsEncrypted == Draft.IsEncrypted);
            KindNames = _kinds.Select(kind => kind.DisplayName).ToArray();
            OnPropertyChanged(nameof(KindNames));
            OnPropertyChanged(nameof(SelectedKindIndex));
            OnPropertyChanged(nameof(KindDisplay));
            OnPropertyChanged(nameof(EncryptionDisplay));
        }
        finally { _updatingKinds = false; }
    }

    private void NotifyStorageMode()
    {
        OnPropertyChanged(nameof(StorageModeIndex));
        OnPropertyChanged(nameof(StorageModeDisplay));
        OnPropertyChanged(nameof(StorageModeDescription));
        OnPropertyChanged(nameof(PlannedDestination));
        NotifyStorageModeVisibility();
    }

    private void NotifyStorageModeVisibility()
    {
        OnPropertyChanged(nameof(ShowStorageModePicker));
        OnPropertyChanged(nameof(ShowCopySlots));
        OnPropertyChanged(nameof(ShowCopyReview));
        OnPropertyChanged(nameof(ShowVersionReview));
    }

    private void RefreshCopySlots()
    {
        CopySlots = IsFolderCopy ? Draft.SourceFolders.Select(source => new SetupCopySlotRow(Draft, source)).ToArray() : [];
        OnPropertyChanged(nameof(CopySlots));
    }

    private static Dictionary<string, string> CaptureCopyFolderNames(BackupConfig project) =>
        project.SourceFolders.Where(source => !string.IsNullOrWhiteSpace(source.CopyFolderName))
            .ToDictionary(source => source.Path, source => source.CopyFolderName!, StringComparer.OrdinalIgnoreCase);
}

public sealed class SetupCopySlotRow(BackupConfig project, ManagedFolder source) : ViewModelBase
{
    public string SourcePath => source.Path;
    public string TargetPath => FolderCopyPresentation.TargetPath(project, source);
    public string SlotName
    {
        get => source.CopyFolderName ?? (BackupSetupCoordinator.TryGetCopySlot(source, out var name) ? name : string.Empty);
        set
        {
            var name = string.IsNullOrWhiteSpace(value) ? null : value;
            if (source.CopyFolderName == name) return;
            source.CopyFolderName = name;
            RefreshTargetPath();
        }
    }

    internal void RefreshTargetPath() => OnPropertyChanged(nameof(TargetPath));
}
