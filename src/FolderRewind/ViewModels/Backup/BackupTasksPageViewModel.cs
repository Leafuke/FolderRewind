using FolderRewind.Models;
using FolderRewind.Services;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;
using System.Collections.Generic;

namespace FolderRewind.ViewModels
{
    public sealed class BackupTasksPageViewModel : ViewModelBase
    {
        private bool _isActive;
        private IReadOnlyList<BackupTask> _cloudTasks = [];
        private string? _cloudProject;
        private long _loadGeneration;
        internal async Task RefreshCloudTasksAsync()
        {
            var generation = ++_loadGeneration;
            var projects = ConfigService.CurrentConfig.BackupConfigs.Select(c => (c.Id, c.Name, c.StorageMode)).ToArray();
            try
            {
                var tasks = await Task.Run(() => CloudTaskHistory.Read(projects));
                if (!_isActive || generation != _loadGeneration) return;
                _cloudTasks = tasks;
                RefreshTasksView();
            }
            catch (Exception ex) { if (_isActive && generation == _loadGeneration) NotificationService.ShowError(CloudCommandSecurity.Redact(ex.Message)); }
        }
        private bool _isEmpty = true;
        private int _taskCount;
        private string? _operationId, _taskId;
        public bool IsFiltered => _operationId is not null || _taskId is not null;

        public void SetNotificationFilter(string? operationId, string? taskId, string? projectId = null)
        {
            _operationId = operationId; _taskId = taskId; _cloudProject = projectId;
            OnPropertyChanged(nameof(IsFiltered));
            RefreshTasksView();
        }

        // 绑定视图（避免 MSIX + Trim 下 WinRT 对自定义泛型集合投影异常）
        public BatchObservableCollection<object> TasksView { get; } = new();

        public int TaskCount
        {
            get => _taskCount;
            private set { if (SetProperty(ref _taskCount, value)) OnPropertyChanged(nameof(TaskSummary)); }
        }
        public string TaskSummary => TaskCount == 0 ? I18n.GetString("BackupTasks_EmptySummary") : I18n.Format("BackupTasks_Count", TaskCount);

        public bool IsEmpty
        {
            get => _isEmpty;
            private set => SetProperty(ref _isEmpty, value);
        }

        public void Activate()
        {
            if (_isActive)
            {
                return;
            }

            _isActive = true;
            BackupService.ActiveTasks.CollectionChanged += OnTasksChanged;
            BackupService.UserBackupRuns.CollectionChanged += OnTasksChanged;
            RefreshTasksView();
        }

        public void Deactivate()
        {
            if (!_isActive)
            {
                return;
            }

            _isActive = false;
            ++_loadGeneration; _cloudTasks = [];
            BackupService.ActiveTasks.CollectionChanged -= OnTasksChanged;
            BackupService.UserBackupRuns.CollectionChanged -= OnTasksChanged;
        }

        private void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            EnqueueOnUiThread(RefreshTasksView);
        }

        private static string? FolderJobProject(string? id) => Guid.TryParse(id, out var value) ? value.ToString("N") : id;
        private void RefreshTasksView()
        {
            var live = BackupService.ActiveTasks.Concat(BackupService.UserBackupRuns).ToArray();
            var seen = live.Where(t => t.JobId is not null).Select(t => (FolderJobProject(t.ConfigId), t.JobId)).ToHashSet();
            var tasks = live.Concat(_cloudTasks.Where(t => !seen.Contains((FolderJobProject(t.ConfigId), t.JobId))))
                .Where(t => _cloudProject is null || FolderJobProject(t.ConfigId) == FolderJobProject(_cloudProject))
                .Where(t => _taskId is not null ? t.TaskId == _taskId : _operationId is null || t.OperationId == _operationId)
                .ToArray();
            var runIds = tasks.Where(t => t.IsBackupRun).Select(t => t.OperationId).ToHashSet();
            var groups = tasks.GroupBy(t => t.OperationId is { } id && runIds.Contains(id) ? id : t.TaskId)
                .OrderByDescending(group => group.Any(t => t.IsBackupRun && !t.IsCompleted))
                .ThenByDescending(group => group.Max(t => t.StartedAt))
                .ToArray();
            TasksView.Synchronize(groups.SelectMany(group => group.OrderByDescending(t => t.IsBackupRun)
                .ThenByDescending(t => t.StartedAt)).Cast<object>());

            TaskCount = groups.Length;
            IsEmpty = TaskCount == 0;
        }
    }
}
