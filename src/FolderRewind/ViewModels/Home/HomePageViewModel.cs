using FolderRewind.Models;
using FolderRewind.History.Application;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels
{
    public sealed partial class HomePageViewModel : ViewModelBase, IDisposable
    {
        private bool _isActive;
        private bool _refreshScheduled;
        private CancellationTokenSource? _sortCancellation;
        private bool _isFavoritesEmpty = true;
        private int _favoritePreviewLimit = int.MaxValue;
        private ObservableCollection<BackupConfig>? _subscribedConfigs;

        // 业务层仍保留强类型集合，方便后续查找所属配置等逻辑。
        public BatchObservableCollection<ManagedFolder> FavoriteFolders { get; } = new();

        // WinUI + MSIX Trim 下，x:Bind 对 object 视图更稳定，这里保留投影视图。
        public BatchObservableCollection<object> FavoriteFoldersView { get; } = new();

        public BatchObservableCollection<object> ConfigsView { get; } = new();

        public ObservableCollection<BackupConfig>? Configs => ConfigService.CurrentConfig?.BackupConfigs;

        public GlobalSettings? Settings => ConfigService.CurrentConfig?.GlobalSettings;

        public bool IsFavoritesEmpty
        {
            get => _isFavoritesEmpty;
            private set => SetProperty(ref _isFavoritesEmpty, value);
        }

        public string CurrentSortMode => Settings?.HomeSortMode ?? "NameAsc";
        public bool HasProjects => ConfigsView.Count != 0;
        public bool HasFavorites => FavoriteFolders.Count != 0;

        public HomePageViewModel()
            : this(new HomeInteractionService(MainWindowService.GetXamlRoot))
        {
        }

        internal HomePageViewModel(IHomeInteractionService interactions)
        {
            _interactions = interactions ?? throw new ArgumentNullException(nameof(interactions));
            InitializeCommands();
            // 收藏源集合变化时统一刷新投影视图，避免页面手动维护两份数据。

        }

        public void Activate()
        {
            if (_isActive)
            {
                return;
            }

            // 页面通常被导航缓存，进入页面时再挂订阅比构造函数更稳妥。
            _isActive = true;
            if (_pageLifetime.IsCancellationRequested)
            {
                _pageLifetime.Dispose();
                _pageLifetime = new System.Threading.CancellationTokenSource();
            }
            HookConfigsChanged();
            RefreshFavorites();
            RefreshConfigsView();
            ConfigService.Saved += OnConfigurationSaved;

        }

        public void Deactivate()
        {
            if (!_isActive)
            {
                return;
            }

            // 对称解绑，避免下次激活后收到重复 CollectionChanged。
            _isActive = false;
            _sortCancellation?.Cancel();
            _pageLifetime.Cancel();
            UnhookConfigsChanged();
            ConfigService.Saved -= OnConfigurationSaved;
        }

        public void Dispose()
        {
            Deactivate();
        }

        internal void SetFavoritePreviewLimit(int limit)
        {
            if (_favoritePreviewLimit == limit) return;
            _favoritePreviewLimit = limit;
            RefreshFavoritePreview();
        }

        private void RefreshFavoritePreview()
            => FavoriteFoldersView.Synchronize(FavoriteFolders.Take(_favoritePreviewLimit).Cast<object>());

        public void RefreshFavorites()
        {
            var folders = Configs?.SelectMany(config => config.SourceFolders).Where(folder => folder.IsFavorite).ToArray() ?? [];
            FavoriteFolders.Synchronize(folders);
            RefreshFavoritePreview();
            IsFavoritesEmpty = folders.Length == 0;
            OnPropertyChanged(nameof(HasFavorites));
        }

        public void RefreshConfigsView() => TaskObserver.Observe(RefreshConfigsAsync(), nameof(HomePageViewModel));

        private async Task RefreshConfigsAsync()
        {
            if (!_isActive) return;
            _sortCancellation?.Cancel();
            using var pending = new CancellationTokenSource();
            _sortCancellation = pending;
            try
            {
                var mode = CurrentSortMode;
                var configs = Configs?.ToArray() ?? [];
                BackupConfig[] sorted;
                if (mode == "LastModifiedDesc")
                {
                    var snapshots = configs.Select(config => (Config: config, Name: config.Name,
                        Paths: config.SourceFolders.Select(folder => folder.Path).ToArray())).ToArray();
                    sorted = await Task.Run(() =>
                    {
                        var times = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                        DateTime Modified(string path)
                        {
                            pending.Token.ThrowIfCancellationRequested();
                            if (string.IsNullOrWhiteSpace(path)) return DateTime.MinValue;
                            if (!times.TryGetValue(path, out var time)) times[path] = time = ReadModified(path);
                            return time;
                        }
                        return snapshots.OrderByDescending(s => s.Paths.Select(Modified).DefaultIfEmpty(DateTime.MinValue).Max())
                            .ThenBy(s => s.Name).Select(s => s.Config).ToArray();
                    }, pending.Token);
                }
                else sorted = mode switch
                {
                    "NameDesc" => configs.OrderByDescending(c => c.Name).ToArray(),
                    "LastBackupDesc" => configs.OrderByDescending(GetConfigLastBackupLocalTimeOrMin).ThenBy(c => c.Name).ToArray(),
                    _ => configs.OrderBy(c => c.Name).ToArray()
                };
                if (!_isActive || pending.IsCancellationRequested) return;
                ConfigsView.Synchronize(sorted.Cast<object>());
                OnPropertyChanged(nameof(HasProjects));
            }
            catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(_sortCancellation, pending)) _sortCancellation = null;
            }
        }

        private static DateTime ReadModified(string path)
        {
            try { return Directory.GetLastWriteTimeUtc(path); }
            catch { return DateTime.MinValue; }
        }

        public BackupConfig? FindParentConfig(ManagedFolder folder)
        {
            if (folder == null || Configs == null)
            {
                return null;
            }

            return Configs.FirstOrDefault(c => c.SourceFolders.Contains(folder));
        }

        public async Task BackupFolderAsync(ManagedFolder folder, string comment)
        {
            var parentConfig = FindParentConfig(folder);
            if (parentConfig == null)
            {
                return;
            }

            await BackupService.BackupFolderAsync(
                parentConfig,
                folder,
                BackupInvocationOptions.ForManual(comment));
        }

        public async Task BackupAllFoldersAsync(BackupConfig config, string comment)
        {
            if (config?.SourceFolders == null || config.SourceFolders.Count == 0)
            {
                return;
            }

            await BackupService.BackupConfigAsync(
                config,
                BackupInvocationOptions.ForManual(comment));
        }

        public void TryOpenDestination(BackupConfig config)
        {
            if (config == null || string.IsNullOrWhiteSpace(config.DestinationPath))
            {
                return;
            }

            try
            {
                if (!Directory.Exists(config.DestinationPath))
                {
                    Directory.CreateDirectory(config.DestinationPath);
                }

                if (!ShellPathService.TryOpenPath(config.DestinationPath, out var openError))
                {
                    LogService.LogError($"Failed to open destination: {openError}");
                    _interactions.NotifyError(openError ?? I18n.GetString("Common_Failed"));
                }
            }
            catch (Exception ex)
            {
                LogService.LogError($"Failed to open destination: {ex.Message}");
                _interactions.NotifyError(ex.Message);
            }
        }

        private void HookConfigsChanged()
        {
            UnhookConfigsChanged();
            _subscribedConfigs = Configs;
            if (_subscribedConfigs is not null)
                _subscribedConfigs.CollectionChanged += OnConfigsChanged;
        }

        private void UnhookConfigsChanged()
        {
            if (_subscribedConfigs is not null)
            {
                _subscribedConfigs.CollectionChanged -= OnConfigsChanged;
                _subscribedConfigs = null;
            }
        }

        private void OnConfigsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRefresh();
        private void OnConfigurationSaved() => ScheduleRefresh();

        private void ScheduleRefresh() => EnqueueOnUiThread(() =>
        {
            if (!_isActive || _refreshScheduled) return;
            _refreshScheduled = true;
            TaskObserver.Observe(RefreshNextTurnAsync(), nameof(HomePageViewModel));
        });

        private async Task RefreshNextTurnAsync()
        {
            await Task.Yield();
            _refreshScheduled = false;
            if (!_isActive) return;
            RefreshFavorites();
            await RefreshConfigsAsync();
        }

        private static DateTime GetConfigLastBackupLocalTimeOrMin(BackupConfig config)
        {
            if (config?.SourceFolders == null)
            {
                return DateTime.MinValue;
            }

            DateTime? max = null;
            foreach (var folder in config.SourceFolders)
            {
                var t = TryParseBackupLocalTime(folder?.LastBackupTime);
                if (t.HasValue && (!max.HasValue || t.Value > max.Value))
                {
                    max = t;
                }
            }

            return max ?? DateTime.MinValue;
        }

        private static DateTime? TryParseBackupLocalTime(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            // 兼容旧格式与本地化格式，避免排序因为解析失败全部落到最末尾。
            if (DateTime.TryParseExact(value, "yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            {
                return exact;
            }

            if (DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var parsed))
            {
                return parsed;
            }

            return null;
        }

    }
}
