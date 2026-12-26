using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.Views
{
    public sealed partial class ShellPage : Page, INavigationHost
    {
        private bool _isSyncingSelection;
        private bool _isSyncingPaneState;
        private bool _navViewInitialized;
        private (bool Visible, bool Open, NavigationViewDisplayMode Mode)? _previewPaneState;

        private readonly ShellStartupService _startup;
        private readonly ShellNotificationPresenter _notifications;

        public ShellPageViewModel ViewModel { get; } = new();

        public Border AppTitleBarElement => AppTitleBar;

        public GlobalSettings? Settings => ViewModel.Settings;

        public ShellPage()
        {
            this.InitializeComponent();
            InitializeNotificationCenter();
            _startup = new(() => XamlRoot);
            _notifications = new(GlobalInfoBar, NotificationToast, TasksRunningInfoBadge, DispatcherQueue);
            // ShellPage 是当前唯一导航宿主，供 ViewModel/Service 发起跨页跳转。
            NavigationService.Initialize(this);

            ContentFrame.Navigated += ContentFrame_Navigated;

            // 订阅通知服务的 InfoBar 请求
            Loaded += ShellPage_Loaded;
            Unloaded += ShellPage_Unloaded;

        }

        private void ShellPage_Unloaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        {
            // 页面卸载时要撤销宿主与事件订阅，避免下次重建后出现重复回调。
            NavigationService.Clear(this);
            NotificationNavigationService.SetReady(false);
            Loaded -= ShellPage_Loaded;
            ViewModel.Dispose();

            _startup.Dispose();
            _notifications.Dispose();
            DisposeNotificationCenter();

            Unloaded -= ShellPage_Unloaded;
        }

        private void ShellPage_Loaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        {
            // 背景图使用显式异步解码，避免在 x:Bind 首次取值时同步访问文件。
            TaskObserver.Observe(ViewModel.RefreshVisualsAsync(), nameof(ShellPage));
        }



        /// <summary>
        /// 处理 InfoBar 请求并接入队列调度
        /// </summary>


















        private void GlobalInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) => _notifications?.GlobalInfoBar_Closed(sender, args);
        private void GlobalInfoBar_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => _notifications?.GlobalInfoBar_PointerEntered(sender, e);
        private void GlobalInfoBar_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => _notifications?.GlobalInfoBar_PointerExited(sender, e);

        private void NavView_Loaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        {
            // 延迟恢复面板状态到下一帧，确保 NavigationView 完成初始视觉状态初始化后再设置 IsPaneOpen。
            // 在 Loaded 事件中直接设置 IsPaneOpen 会导致 NavigationViewItem 在面板展开动画期间
            // 测量到错误的宽度（文本被截断、图标右侧被裁剪），因为此时条目尚未经历完整的布局测量周期。
            DispatcherQueue.TryEnqueue(() =>
            {
                _navViewInitialized = true;
                var settings = ViewModel.Settings;
                SyncPaneStateWithDisplayMode(settings);

                // 兜底刷新绑定，确保导航面板状态能及时反映到界面。
                Bindings.Update();

                NavigateTo("Home");
                NotificationNavigationService.SetReady(true);

                TaskObserver.Observe(_startup.StartAsync(), nameof(ShellPage));
                TaskObserver.Observe(ContinueMigrationAfterRestartAsync(), nameof(ShellPage));
            });
        }

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (_isSyncingSelection)
            {
                return;
            }

            if (args.IsSettingsSelected) NavigateTo("Settings");
            else if (args.SelectedItemContainer?.Tag is string tag) NavigateTo(tag);
        }

        private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            if (args.InvokedItemContainer is NavigationViewItem { Tag: "Tools" }
                && IsToolDetail())
            {
                NavigateTo("Tools");
                return;
            }
            if (args.InvokedItemContainer is NavigationViewItem { Tag: "Manager" }
                && ContentFrame.Content is ConfigSettingsPage settings)
            {
                NavigateTo("Manager", FolderRewind.Models.ManagerNavigationParameter.ForConfig(settings.Config.Id));
                return;
            }
            OnNotificationItemInvoked(sender, args);
        }

        // 公开方法：允许外部强制跳转，并同步选中项
        public bool NavigateTo(string pageTag, object? parameter = null)
        {
            if (pageTag == "CloudProject")
            {
                var old = parameter as FolderRewind.Models.CloudSetupNavigationParameter;
                string id = old?.ConfigId ?? (parameter as FolderRewind.Models.ConfigSettingsNavigationParameter)?.ConfigId ?? "";
                pageTag = old?.JobId is null ? "ConfigSettings" : "Tasks";
                parameter = old?.JobId is null ? new FolderRewind.Models.ConfigSettingsNavigationParameter(id, "Cloud") : old;
            }
            if (pageTag == "Settings" && parameter is NavigationService.SettingsPluginsTarget)
            {
                pageTag = "PluginCenter";
                parameter = new PluginCenterNavigation { Tab = 1 };
            }
            if (pageTag == "PluginCenter") parameter ??= new PluginCenterNavigation();
            Type? pageType = pageTag switch
            {
                "Home" => typeof(HomePage),
                "Tools" => typeof(PluginToolsPage),
                "TerrainTransfer" => typeof(TerrainTransferPage),
                "WorldTools" => typeof(WorldToolsPage),
                "TextTools" => typeof(TextToolsPage),
                "PluginCommandTool" => typeof(PluginCommandToolPage),
                "Manager" => typeof(FolderManagerPage),
                "Tasks" => typeof(BackupTasksPage),
                "FolderTransfer" => typeof(FolderTransferPage),
                "History" => typeof(HistoryPage),
                "Merge" => typeof(MergePage),
                "HistoryComparison" => typeof(HistoryComparisonPage),
                "Logs" => typeof(LogPage),
                "Settings" => typeof(SettingsPage),
                "PluginCenter" => typeof(PluginStorePage),
                "GameDiscovery" => typeof(GameDiscoveryPage),
                "RecipeEditor" => typeof(RecipeEditorPage),
                "Recipes" => typeof(RecipePage),
                "BackupSetup" => typeof(BackupSetupPage),
                "ConfigSettings" => typeof(ConfigSettingsPage),
                "CloudSetup" => typeof(CloudSetupPage),
                "ManagedCloudFolder" => typeof(ManagedCloudFolderPage),
                "CloudRecovery" => typeof(CloudRecoveryPage),
                "CloudConnections" => typeof(CloudConnectionsPage),
                "MinecraftIntegration" => typeof(MinecraftIntegrationPage),
                "SpatialPreview" => typeof(SpatialPreviewPage),
                "SpatialWorkspace" => typeof(SpatialWorkspacePage),
                "Migration" => typeof(MigrationWizardPage),
                _ => null
            };

            if (pageType != null)
            {
                if (pageType == typeof(PluginToolsPage) && ContentFrame.BackStack.LastOrDefault()?.SourcePageType == pageType
                    && IsToolDetail())
                {
                    ContentFrame.GoBack(NavigationAnimationService.CreateTransition(isBack: true));
                    return true;
                }
                if (ContentFrame.SourcePageType == pageType && ContentFrame.Content is SettingsPage settingsPage
                    && parameter is FolderRewind.Models.ProductSettingsNavigationParameter productTarget)
                {
                    settingsPage.ShowProductTarget(productTarget);
                    UpdateNavSelection(pageTag);
                    return true;
                }
                if (ContentFrame.SourcePageType == pageType && parameter == null)
                {
                    // 同页重复点击时不重建页面，只纠正导航栏选中态和标题。
                    UpdateNavSelection(pageTag);

                    return true;
                }

                // 1. 执行跳转
                if (!ContentFrame.Navigate(pageType, parameter,
                        NavigationAnimationService.CreateTransition(isInitial: ContentFrame.Content is null))
                    || ContentFrame.Content?.GetType() != pageType)
                {
                    UpdateNavSelection(GetPageTagFromType(ContentFrame.SourcePageType) ?? "");
                    // NavigationView completes its selection event after this callback. Reapply
                    // the actual page then so a canceled settings navigation cannot select Home.
                    DispatcherQueue.TryEnqueue(() => UpdateNavSelection(GetPageTagFromType(ContentFrame.SourcePageType) ?? ""));
                    return false;
                }

                // 2. 同步左侧导航栏的选中状态 (解决你提到的不同步问题)
                UpdateNavSelection(pageTag == "PluginCenter" ? "Settings" : pageTag);

                // 3. 同步页面标题区状态。

                return true;
            }
            return false;
        }

        internal void ShowExitStatus(bool failed)
        {
            ExitStatusBar.Message = I18n.GetString(failed ? "CloseDialog_ExitStillRunning" : "CloseDialog_Waiting");
            ExitStatusBar.Severity = failed ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            ExitStatusBar.IsClosable = failed;
            ExitStatusBar.IsOpen = true;
        }

        private bool IsToolDetail() => ContentFrame.Content is FolderTransferPage or TerrainTransferPage or PluginCommandToolPage or WorldToolsPage or TextToolsPage
            || ContentFrame.Content is SpatialPreviewPage { IsStandalone: true } or SpatialWorkspacePage { IsStandalone: true };

        private void UpdateNavSelection(string pageTag)
        {
            if (pageTag is "TerrainTransfer" or "PluginCommandTool" or "WorldTools" or "TextTools" || IsToolDetail()) pageTag = "Tools";
            if (pageTag is "ConfigSettings" or "ManagedCloudFolder") pageTag = "Manager";
            if (pageTag == "CloudConnections") pageTag = "Settings";
            if (pageTag == "CloudRecovery") pageTag = "Home";
            if (pageTag == "Migration") pageTag = "Settings";
            if (pageTag == "Merge") pageTag = "History";
            object? targetItem = pageTag == "Settings"
                ? NavView.SettingsItem
                : NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag?.ToString() == pageTag);

            if (ReferenceEquals(NavView.SelectedItem, targetItem))
            {
                return;
            }

            try
            {
                // 选中项变更会触发 SelectionChanged，这里用标记避免自激循环。
                _isSyncingSelection = true;
                NavView.SelectedItem = targetItem;
            }
            finally
            {
                _isSyncingSelection = false;
            }
        }

        private void NavView_PaneOpened(NavigationView sender, object args)
        {
            if (_isSyncingPaneState)
            {
                return;
            }

            PersistPaneState(true, sender.DisplayMode);
        }

        private void NavView_PaneClosed(NavigationView sender, object args)
        {
            if (_isSyncingPaneState)
            {
                return;
            }

            PersistPaneState(false, sender.DisplayMode);
        }

        private void PersistPaneState(bool isOpen, NavigationViewDisplayMode displayMode)
        {
            if (_previewPaneState is not null || NavView.IsPaneOpen != isOpen) return;
            if (displayMode == NavigationViewDisplayMode.Expanded)
                ViewModel.PersistPaneState(isOpen);
        }


        private void NavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
        {
            // 初始化完成前忽略显示模式变更：窗口启动调整大小期间可能触发 DisplayMode 从 Compact 跳到 Expanded，
            // 若此时直接设置 IsPaneOpen 会重现 NavView_Loaded 中已修复的测量时序问题。
            if (!_navViewInitialized)
            {
                return;
            }

            SyncPaneStateWithDisplayMode(ViewModel.Settings);
        }

        private void SyncPaneStateWithDisplayMode(GlobalSettings? settings)
        {
            if (_previewPaneState is not null) return;
            var targetIsPaneOpen = NavView.DisplayMode == NavigationViewDisplayMode.Expanded
                ? (settings?.IsNavPaneOpen ?? true)
                : false;

            if (NavView.IsPaneOpen == targetIsPaneOpen)
            {
                return;
            }

            try
            {
                _isSyncingPaneState = true;
                // 进入窄宽度时强制折叠，用户点击汉堡按钮时再临时展开。
                NavView.IsPaneOpen = targetIsPaneOpen;
            }
            finally
            {
                _isSyncingPaneState = false;
            }
        }

        private void NavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
        {
            if (ContentFrame.CanGoBack)
            {
                ContentFrame.GoBack(NavigationAnimationService.CreateTransition(isBack: true));
            }
        }

        /// <summary>Temporary canvas focus; never writes the user's navigation preferences.</summary>
        internal void SetPreviewFocus(bool enabled)
        {
            if (enabled == (_previewPaneState is not null)) return;
            _isSyncingPaneState = true;
            try
            {
                if (enabled)
                {
                    _previewPaneState = (NavView.IsPaneVisible, NavView.IsPaneOpen, NavView.DisplayMode);
                    NavView.IsPaneVisible = false;
                }
                else if (_previewPaneState is { } prior)
                {
                    NavView.IsPaneVisible = prior.Visible;
                    NavView.IsPaneOpen = NavView.DisplayMode == prior.Mode ? prior.Open
                        : NavView.DisplayMode == NavigationViewDisplayMode.Expanded && (Settings?.IsNavPaneOpen ?? prior.Open);
                    _previewPaneState = null;
                }
            }
            finally { _isSyncingPaneState = false; }
        }

        private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
        {
            NavView.IsBackEnabled = ContentFrame.CanGoBack;

            var pageTag = GetPageTagFromType(e.SourcePageType);
            if (pageTag != null)
            {
                UpdateNavSelection(pageTag);

            }
        }

        private static string? GetPageTagFromType(Type sourcePageType)
        {
            if (sourcePageType == typeof(MigrationWizardPage)) return "Migration";
            if (sourcePageType == typeof(HomePage)) return "Home";
            if (sourcePageType == typeof(PluginToolsPage)) return "Tools";
            if (sourcePageType == typeof(TerrainTransferPage)) return "TerrainTransfer";
            if (sourcePageType == typeof(WorldToolsPage)) return "WorldTools";
            if (sourcePageType == typeof(TextToolsPage)) return "TextTools";
            if (sourcePageType == typeof(PluginCommandToolPage)) return "PluginCommandTool";
            if (sourcePageType == typeof(FolderManagerPage)) return "Manager";
            if (sourcePageType == typeof(BackupTasksPage)) return "Tasks";
            if (sourcePageType == typeof(FolderTransferPage)) return "FolderTransfer";
            if (sourcePageType == typeof(HistoryPage)) return "History";
            if (sourcePageType == typeof(MergePage)) return "Merge";
            if (sourcePageType == typeof(HistoryComparisonPage)) return "HistoryComparison";
            if (sourcePageType == typeof(LogPage)) return "Logs";
            if (sourcePageType == typeof(SettingsPage) || sourcePageType == typeof(PluginStorePage)) return "Settings";
            if (sourcePageType == typeof(GameDiscoveryPage)) return "GameDiscovery";
            if (sourcePageType == typeof(RecipeEditorPage)) return "RecipeEditor";
            if (sourcePageType == typeof(RecipePage)) return "Recipes";
            if (sourcePageType == typeof(BackupSetupPage)) return "BackupSetup";
            if (sourcePageType == typeof(ConfigSettingsPage)) return "ConfigSettings";
            if (sourcePageType == typeof(CloudSetupPage)) return "CloudSetup";
            if (sourcePageType == typeof(ManagedCloudFolderPage)) return "Manager";
            if (sourcePageType == typeof(CloudRecoveryPage)) return "CloudRecovery";
            if (sourcePageType == typeof(CloudConnectionsPage)) return "CloudConnections";
            if (sourcePageType == typeof(MinecraftIntegrationPage)) return "MinecraftIntegration";
            if (sourcePageType == typeof(SpatialPreviewPage)) return "SpatialPreview";
            if (sourcePageType == typeof(SpatialWorkspacePage)) return "SpatialWorkspace";
            return null;
        }

        private async System.Threading.Tasks.Task ContinueMigrationAfterRestartAsync()
        {
            var id = await MigrationWorkflowCoordinator.ConsumeRestartAsync();
            if (id is not null) NavigateTo("Migration", new MigrationWizardRequest(MigrationWizardMode.Continue, WorkflowId: id));
        }
    }
}
