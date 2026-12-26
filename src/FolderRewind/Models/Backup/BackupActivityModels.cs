using System.Text.Json.Serialization;
using System.Collections.Generic;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.History.Retention;

namespace FolderRewind.Models
{
    public enum BackupTaskKind { Backup, Cloud, Retention }
    public class BackupTask : ObservableObject
    {
        [JsonIgnore] public BackupTaskKind Kind { get; init; }
        private HistoryMaintenanceState _maintenanceState;
        [JsonIgnore] public HistoryMaintenanceState MaintenanceState
        {
            get => _maintenanceState;
            set
            {
                if (!SetProperty(ref _maintenanceState, value)) return;
                OnPropertyChanged(nameof(IsExecuting)); OnPropertyChanged(nameof(IsProgressIndeterminate));
                OnPropertyChanged(nameof(ShowProgress));
                OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(CanRunMaintenance));
                OnPropertyChanged(nameof(CanPauseMaintenance)); OnPropertyChanged(nameof(MaintenancePauseLabel));
                OnPropertyChanged(nameof(NeedsManualCleanup));
            }
        }
        [JsonIgnore] public bool IsMaintenance => Kind == BackupTaskKind.Retention;
        [JsonIgnore] public bool IsExecuting => IsMaintenance
            ? MaintenanceState is HistoryMaintenanceState.Preparing or HistoryMaintenanceState.Committing or HistoryMaintenanceState.Reclaiming
            : !IsCompleted;
        [JsonIgnore] public bool CanRunMaintenance => IsMaintenance && !IsExecuting && MaintenanceState is not (HistoryMaintenanceState.Completed or HistoryMaintenanceState.NeedsCompaction);
        [JsonIgnore] public bool CanPauseMaintenance => IsMaintenance && !IsCompleted && MaintenanceState is not (HistoryMaintenanceState.Completed or HistoryMaintenanceState.NeedsCompaction or HistoryMaintenanceState.NeedsAttention);
        [JsonIgnore] public bool NeedsManualCleanup => IsMaintenance && MaintenanceState == HistoryMaintenanceState.NeedsCompaction;
        [JsonIgnore] public string MaintenancePauseLabel => I18n.GetString(MaintenanceState == HistoryMaintenanceState.Paused ? "Maintenance_Resume" : "Maintenance_Pause");
        [JsonIgnore] public string TaskId { get; } = System.Guid.NewGuid().ToString("N");
        private IReadOnlyList<FolderCopyConflict> _copyConflicts = [];
        [JsonIgnore] public IReadOnlyList<FolderCopyConflict> CopyConflicts
        {
            get => _copyConflicts;
            set => SetProperty(ref _copyConflicts, value);
        }
        private string? _copyLockedSourcePath;
        private bool _folderCopyCanRetry;
        [JsonIgnore] public string? CopySourceRoot { get; init; }
        [JsonIgnore] public bool IsFolderCopyVerification { get; init; }
        [JsonIgnore] public string? CopyLockedSourcePath { get => _copyLockedSourcePath; set => SetProperty(ref _copyLockedSourcePath, value); }
        [JsonIgnore] public bool FolderCopyCanRetry { get => _folderCopyCanRetry; set => SetProperty(ref _folderCopyCanRetry, value); }
        [JsonIgnore] public bool IsSourceBackup { get; init; }
        [JsonIgnore] public bool IsBackupRun { get; init; }
        [JsonIgnore] public string BackupRunScope { get; init; } = string.Empty;
        [JsonIgnore] internal System.DateTimeOffset StartedAt { get; init; } = System.DateTimeOffset.UtcNow;
        [JsonIgnore] internal bool CaptureCleanupFailed { get; set; }
        private BackupRunStage _backupRunStage;
        [JsonIgnore] internal BackupRunStage BackupRunStage
        {
            get => _backupRunStage;
            set
            {
                if (SetProperty(ref _backupRunStage, value)) OnPropertyChanged(nameof(CanCancelBackupRun));
            }
        }
        [JsonIgnore] public bool CanCancelBackupRun => IsBackupRun && !IsCompleted && BackupRunStage == BackupRunStage.Capturing;
        private bool _isCanceled;
        [JsonIgnore] public bool IsCanceled
        {
            get => _isCanceled;
            set
            {
                if (!SetProperty(ref _isCanceled, value)) return;
                OnPropertyChanged(nameof(StatusSemantic));
                OnPropertyChanged(nameof(StatusGlyph));
            }
        }
        [JsonIgnore] public bool SourceVersionNotCreated { get; set; }
        [JsonIgnore] public string? OperationId { get; init; }
        [JsonIgnore] public string? ConfigId { get; init; }
        [JsonIgnore] public string? FolderId { get; init; }
        [JsonIgnore] public string? JobId { get; init; }
        [JsonIgnore] public bool HasCloudJob => Kind == BackupTaskKind.Cloud && JobId is not null;
        private bool _canCancelFolderTransfer;
        [JsonIgnore] public bool CanCancelFolderTransfer
        {
            get => _canCancelFolderTransfer;
            internal set => SetProperty(ref _canCancelFolderTransfer, value);
        }
        private string _folderName = string.Empty;
        private double _progress;
        private string _status = string.Empty;
        private bool _isCompleted;
        private string _log = string.Empty;
        private string _errorMessage = string.Empty;
        private bool _isIndeterminate = true;
        private bool _isSuccess;
        private string _iconGlyph = "\uE8B7";
        private IReadOnlyList<PluginDiagnostic> _warningDiagnostics = [];
        [JsonIgnore] public IReadOnlyList<PluginDiagnostic> ErrorDiagnostics { get; set; } = [];

        [JsonIgnore]
        public IReadOnlyList<PluginDiagnostic> WarningDiagnostics
        {
            get => _warningDiagnostics;
            set
            {
                _warningDiagnostics = OperationDiagnosticFormatter.Snapshot(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasWarnings));
                OnPropertyChanged(nameof(HasDetails));
                OnPropertyChanged(nameof(StatusSemantic));
                OnPropertyChanged(nameof(StatusGlyph));
            }
        }
        [JsonIgnore] public bool HasWarnings => _warningDiagnostics.Count > 0;
        [JsonIgnore] public bool HasDetails => IsMaintenance || HasWarnings || !string.IsNullOrWhiteSpace(ErrorMessage);

        public string FolderName { get => _folderName; set => SetProperty(ref _folderName, value ?? string.Empty); }
        public double Progress
        {
            get => _progress;
            set
            {
                if (SetProperty(ref _progress, value)) OnPropertyChanged(nameof(ProgressText));
            }
        }
        public string Status { get => _status; set => SetProperty(ref _status, value ?? string.Empty); }
        public bool IsCompleted
        {
            get => _isCompleted;
            set
            {
                if (SetProperty(ref _isCompleted, value)) OnPropertyChanged(nameof(IsProgressIndeterminate));
                OnPropertyChanged(nameof(IsExecuting));
                OnPropertyChanged(nameof(ShowProgress));
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(CanCancelBackupRun));
                OnPropertyChanged(nameof(CanPauseMaintenance));
                OnPropertyChanged(nameof(StatusSemantic));
                OnPropertyChanged(nameof(StatusGlyph));
                OnPropertyChanged(nameof(HasDetails));
            }
        }
        public string Log { get => _log; set => SetProperty(ref _log, value ?? string.Empty); }
        public string ErrorMessage
        {
            get => _errorMessage;
            set
            {
                SetProperty(ref _errorMessage, value ?? string.Empty);
                OnPropertyChanged(nameof(StatusSemantic));
                OnPropertyChanged(nameof(StatusGlyph));
                OnPropertyChanged(nameof(HasDetails));
            }
        }
        public bool IsIndeterminate
        {
            get => _isIndeterminate;
            set
            {
                if (SetProperty(ref _isIndeterminate, value))
                {
                    OnPropertyChanged(nameof(ProgressText));
                    OnPropertyChanged(nameof(IsProgressIndeterminate));
                }
            }
        }
        public bool IsSuccess
        {
            get => _isSuccess;
            set
            {
                SetProperty(ref _isSuccess, value);
                OnPropertyChanged(nameof(StatusSemantic));
                OnPropertyChanged(nameof(StatusGlyph));
            }
        }
        public string IconGlyph { get => _iconGlyph; set => SetProperty(ref _iconGlyph, value ?? string.Empty); }

        [JsonIgnore]
        public bool ShowProgress => IsExecuting && !IsCompleted;

        [JsonIgnore]
        public bool IsProgressIndeterminate => ShowProgress && IsIndeterminate;

        [JsonIgnore]
        public string ProgressText => !ShowProgress || IsIndeterminate ? string.Empty : $"{Progress:F0}%";

        [JsonIgnore]
        public SemanticStatus StatusSemantic => IsCompleted switch
        {
            true when IsCanceled && !string.IsNullOrEmpty(ErrorMessage) => SemanticStatus.Warning,
            true when IsCanceled => SemanticStatus.Neutral,
            true when !IsSuccess => SemanticStatus.Error,
            true when HasWarnings => SemanticStatus.Warning,
            true when IsSuccess => SemanticStatus.Success,
            _ => SemanticStatus.Info
        };

        [JsonIgnore]
        public string StatusGlyph => SemanticStatusGlyphs.GetGlyph(StatusSemantic);
    }
}
