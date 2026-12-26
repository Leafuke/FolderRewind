using FolderRewind.Models;
using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using Microsoft.UI.Dispatching;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace FolderRewind.Views
{
    public sealed partial class LogPage : Page
    {
        private readonly LogPresentationController _presentation = new();
        public ObservableCollection<LogEntry> FilteredEntries => _presentation.FilteredEntries;
        private Action<LogEntry>? _entryPublishedHandler;

        // 该页面启用了 NavigationCacheMode=Required。
        // 仅在构造函数里订阅事件 + 在 Unloaded 里退订，会导致：
        // 1) 页面被缓存后再次返回不会重新执行构造函数；
        // 2) 但离开页面时可能触发 Unloaded，从而退订事件；
        // 最终表现为“日志仍在写入，但日志页列表不再更新”。
        // 因此这里改为在 OnNavigatedTo/OnNavigatedFrom 进行订阅管理。
        private bool _isSubscribed;
        private bool _isActive;
        private readonly ConcurrentQueue<(LogEntry Entry, long Generation)> _pending = new();
        private DispatcherQueueTimer? _batchTimer;

        private string _keyword = string.Empty;
        private LogLevel? _filterLevel;
        private string? _operationId;
        private bool _resettingFilters;
        private string? _healthNoticeKey;

        public LogPage()
        {
            this.InitializeComponent();
        }

        protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _isActive = true;
            _operationId = (e.Parameter as LogNavigationParameter)?.OperationId;
            _presentation.SetOperationFilter(_operationId);
            OperationFilterNotice.IsOpen = _operationId is not null;
            if (_operationId is not null) ResetLocalFilters();

            MainWindowService.VisibilityChanged += OnWindowVisibilityChanged;
            EnsureSubscribed();

            // 每次进入页面都同步一次快照：
            // - 避免离开页面期间产生的日志丢失
            // - 也避免缓存页面导致的“只初始化一次”问题
            ReloadSnapshot();
            RefreshHealth();
        }

        protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _isActive = false;
            MainWindowService.VisibilityChanged -= OnWindowVisibilityChanged;
            Unsubscribe();
        }

        private void OnWindowVisibilityChanged(bool visible)
        {
            if (!visible) { Unsubscribe(); return; }
            EnsureSubscribed();
            // 隐藏时连同事件源一起解绑，恢复时用日志服务的有界快照补齐。
            _presentation.LoadSnapshot(LogService.GetEntriesSnapshot(), preservePausedView: true);
            RefreshEmptyState();
            RefreshHealth();
            if (_presentation.IsLive) ScrollToEnd();
        }

        private void EnsureSubscribed()
        {
            if (_isSubscribed || !MainWindowService.IsVisible) return;
            var generation = _presentation.BeginSession();
            _entryPublishedHandler = entry => OnEntryPublished(entry, generation);
            LogService.EntryPublished += _entryPublishedHandler;
            _isSubscribed = true;
            _batchTimer ??= DispatcherQueue.CreateTimer();
            _batchTimer.Interval = TimeSpan.FromMilliseconds(100);
            _batchTimer.Tick += OnBatchTick;
            _batchTimer.Start();
        }

        private void Unsubscribe()
        {
            if (!_isSubscribed) return;
            LogService.EntryPublished -= _entryPublishedHandler;
            _entryPublishedHandler = null;
            _presentation.EndSession();
            _isSubscribed = false;
            if (_batchTimer is not null) { _batchTimer.Stop(); _batchTimer.Tick -= OnBatchTick; }
            _pending.Clear();
        }

        private void ReloadSnapshot()
        {
            _presentation.LoadSnapshot(LogService.GetEntriesSnapshot());
            RefreshEmptyState();
            ScrollToEnd();
        }

        private void OnEntryPublished(LogEntry entry, long generation) => _pending.Enqueue((entry, generation));

        private void OnBatchTick(DispatcherQueueTimer sender, object args)
        {
            RefreshHealth();
            var changed = false;
            for (var count = 0; count < 200 && _pending.TryDequeue(out var item); count++)
                changed |= _presentation.Append(item.Entry, item.Generation);
            if (!changed) return;
            RefreshEmptyState();
            ScrollToEnd();
        }

        private void RefreshHealth()
        {
            var key = LogPresentationController.HealthResourceKey(LogService.Health);
            if (_healthNoticeKey == key) return;
            _healthNoticeKey = key;
            PersistenceNotice.IsOpen = key is not null;
            PersistenceNotice.Message = key is null ? string.Empty : I18n.GetString(key);
            PersistenceNotice.Severity = key == "LogPersistence_Disabled" ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        }

        private void ShowOperationFailure(string resourceKey)
        {
            OperationFailureNotice.Message = I18n.GetString(resourceKey);
            OperationFailureNotice.IsOpen = true;
        }

        private void RefreshFiltered()
        {
            if (_resettingFilters) return;
            _presentation.SetFilter(_filterLevel, _keyword);
            RefreshEmptyState();
            if (_presentation.IsLive)
            {
                ScrollToEnd();
            }
        }

        private void ScrollToEnd()
        {
            if (AutoScrollToggle?.IsOn != true) return;
            if (FilteredEntries.Count == 0) return;

            LogList.ScrollIntoView(FilteredEntries[^1]);
        }

        private void OnLevelChanged(object sender, SelectionChangedEventArgs e)
        {
            var tag = (LevelFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            _filterLevel = tag switch
            {
                "Info" => LogLevel.Info,
                "Warning" => LogLevel.Warning,
                "Error" => LogLevel.Error,
                "Debug" => LogLevel.Debug,
                _ => null
            };

            RefreshFiltered();
        }

        private void OnKeywordChanged(object sender, TextChangedEventArgs e)
        {
            _keyword = SearchBox.Text ?? string.Empty;
            RefreshFiltered();
        }

        private void OnClearOperationFilter(object sender, RoutedEventArgs e)
        {
            _operationId = null;
            _presentation.SetOperationFilter(null);
            OperationFilterNotice.IsOpen = false;
            RefreshEmptyState();
            ScrollToEnd();
        }

        private void OnClearLocalFilters(object sender, RoutedEventArgs e)
        {
            ResetLocalFilters();
            SearchBox.Focus(FocusState.Programmatic);
        }

        private void ResetLocalFilters()
        {
            _resettingFilters = true;
            try
            {
                SearchBox.Text = _keyword = string.Empty;
                LevelFilter.SelectedIndex = 0;
                _filterLevel = null;
            }
            finally { _resettingFilters = false; }
            RefreshFiltered();
        }

        private void RefreshEmptyState()
        {
            if (EmptyState is null || CopyHint is null || CopyButton is null) return;
            var empty = FilteredEntries.Count == 0;
            var hasLocalFilters = _filterLevel is not null || !string.IsNullOrWhiteSpace(_keyword);
            EmptyStateText.Text = I18n.GetString(hasLocalFilters || _operationId is not null
                ? "LogPage_NoMatches" : "LogPage_NoEntries");
            EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            ClearLocalFilters.Visibility = hasLocalFilters ? Visibility.Visible : Visibility.Collapsed;
            CopyHint.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            CopyButton.IsEnabled = !empty;
        }

        private void OnLiveToggled(object sender, RoutedEventArgs e)
        {
            _presentation.SetLive(LiveToggle.IsOn);
            RefreshEmptyState();
            if (_presentation.IsLive) ScrollToEnd();
        }

        private bool _clearing;
        private async void OnClearClick(object sender, RoutedEventArgs e)
        {
            if (_clearing) return;
            _clearing = true;
            try
            {
                if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("LogClear_Title"), I18n.GetString("LogClear_Description"),
                    I18n.GetString("LogClear_Action"), XamlRoot, isDestructive: true)) return;
                Unsubscribe();
                try
                {
                    var result = await LogService.ClearAsync();
                    if (!result.Succeeded) ShowOperationFailure("LogClear_Failed");
                    else OperationFailureNotice.IsOpen = false;
                    RefreshHealth();
                }
                finally { if (_isActive) { EnsureSubscribed(); ReloadSnapshot(); } }
            }
            catch (Exception error)
            {
                LogService.LogError("Could not clear current log.", nameof(LogPage), error);
                ShowOperationFailure("LogClear_Failed");
            }
            finally { _clearing = false; }
        }

        private void OnToolbarLoaded(object sender, RoutedEventArgs e) => FitToolbar(LogToolbar.ActualWidth);

        private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (LogToolbar.IsLoaded && e.NewSize.Width != e.PreviousSize.Width) FitToolbar(e.NewSize.Width);
        }

        private void FitToolbar(double width)
        {
            if (width <= 0) return;
            var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
            LevelFilter.Measure(unconstrained);
            var filterAndGaps = LevelFilter.DesiredSize.Width + LogFilters.ColumnSpacing + LogToolbar.ColumnSpacing;
            LogCommands.DefaultLabelPosition = CommandBarDefaultLabelPosition.Right;
            LogCommands.Measure(unconstrained);
            var labeledWidth = LogCommands.DesiredSize.Width;
            LogCommands.DefaultLabelPosition = CommandBarDefaultLabelPosition.Collapsed;
            LogCommands.Measure(unconstrained);
            var layout = LogToolbarLayout.Fit(width, filterAndGaps, labeledWidth, LogCommands.DesiredSize.Width);

            LogCommands.DefaultLabelPosition = layout.ShowLabels ? CommandBarDefaultLabelPosition.Right : CommandBarDefaultLabelPosition.Collapsed;
            Grid.SetColumnSpan(LogFilters, layout.SecondRow ? 2 : 1);
            Grid.SetRow(LogCommands, layout.SecondRow ? 1 : 0);
            Grid.SetColumn(LogCommands, layout.SecondRow ? 0 : 1);
            Grid.SetColumnSpan(LogCommands, layout.SecondRow ? 2 : 1);
            LogCommands.HorizontalAlignment = layout.SecondRow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            LogToolbar.RowSpacing = layout.SecondRow ? 6 : 0;
        }

        private void OnCopyClick(object sender, RoutedEventArgs e)
        {
            var entries = LogList.SelectedItems.Cast<LogEntry>().Intersect(FilteredEntries).ToList();
            if (entries.Count == 0)
            {
                entries = FilteredEntries.ToList();
            }

            if (entries.Count == 0) return;

            var text = string.Join(Environment.NewLine, entries.Select(LogService.FormatEntry));
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }


        private void OnOpenFolderClick(object sender, RoutedEventArgs e)
        {
            LogService.OpenLogFolder();
        }

        private async void OnOpenFileClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var result = await LogService.FlushAsync();
                RefreshHealth();
                if (!result.Succeeded && result.Status != LogPersistenceStatus.KnownLoss)
                {
                    ShowOperationFailure("LogPersistence_OpenUnconfirmed");
                    return;
                }
                OperationFailureNotice.IsOpen = false;
                var path = LogService.GetLogFilePath();

                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
            catch
            {
                ShowOperationFailure("LogPersistence_OpenFailed");
            }
        }
    }

}
