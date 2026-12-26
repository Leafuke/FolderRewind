using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Hotkeys;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind
{
    /// <summary>
    /// 应用入口对象，负责生命周期与全局初始化编排。
    /// </summary>
    public partial class App : Application
    {

        #region 全局状态与共享入口

        private static Window _window { get; set; } = null!;

        private static App? _app;
        private static ResidentTray? _tray;
        private static bool _startedSilently;
        internal static bool IsTrayAvailable => _tray?.IsAvailable == true;
        private static Task _knotLinkStartup = Task.CompletedTask;
        private static bool _notificationRegistered;
        private static bool _trayRestorePending;
        private TrayWorkingSet? _workingSet;
        private static readonly CancellationTokenSource _appLifetimeCancellation = new();
        private static Task _historyWarmupTask = Task.CompletedTask;
        private static Task _startupStateProbeTask = Task.CompletedTask;
        internal static bool ForceExitRequested { get; private set; }

        #endregion

        #region 构造与全局异常捕获

        /// <summary>
        /// 应用构造函数：尽早建立全局异常日志通道。
        /// </summary>
        public App()
        {
            _app = this;
            InitializeComponent();
            if (!_startedSilently) RegisterExceptionHandlers();
        }

        private static void RegisterExceptionHandlers()
        {
            // 尽量早地捕获“秒退无窗口”的异常（不依赖 XAML/Window 是否已初始化）
            try
            {
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                {
                    try
                    {
                        var ex = e.ExceptionObject as Exception;
                        LogService.LogError("event=app.domain-unhandled; terminating=" + e.IsTerminating
                            + (ex is null ? "" : "; " + DiagnosticPrivacy.ExceptionMetadata(ex)), "AppDomain");
                        if (e.IsTerminating) LogService.TryFlushFatal();
                    }
                    catch { }
                };

                TaskScheduler.UnobservedTaskException += (_, e) =>
                {
                    try
                    {
                        LogService.LogError("event=app.task-unobserved; " + DiagnosticPrivacy.ExceptionMetadata(e.Exception), "TaskScheduler");
                    }
                    catch { }
                };
            }
            catch
            {

            }
        }

        #endregion

        #region 应用生命周期

        /// <summary>
        /// 应用启动入口。
        /// </summary>
        /// <param name="args">启动参数。</param>
        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            // 尽量提前挂载未处理异常处理器，避免初始化阶段直接崩溃而无日志
            this.UnhandledException += App_UnhandledException;

            ForceExitRequested = false;

            try
            {
                if (!_startedSilently)
                {
                    Services.PluginRuntimeModeService.Initialize(Environment.GetCommandLineArgs());
                    Services.ConfigService.Initialize();
                }
#if CONFIGURATION_REPAIR_ACCEPTANCE
                Services.Development.ConfigurationRepairAcceptance.Prepare();
#endif
#if NATIVE_ARTIFACT_ACCEPTANCE
                Services.Development.PerformanceUiAcceptance.Prepare();
#endif
#if FOLDER_MANAGER_UI_ACCEPTANCE
                Services.Development.FolderManagerUiAcceptance.Prepare();
#endif
#if SPATIAL_WORKSPACE_UI_ACCEPTANCE
                if (Environment.GetEnvironmentVariable("FOLDERREWIND_MERGE_UI") == "1")
                    Services.Development.MergeWorkspaceUiAcceptance.Prepare();
                else Services.Development.SpatialWorkspaceUiAcceptance.Prepare();
#endif

                if (Services.ConfigService.IsRecoveryMode)
                {
                    LaunchRecoveryCenter();
                    return;
                }

                if (!_startedSilently)
                {
                    UiDispatcherService.Initialize(DispatcherQueue.GetForCurrentThread());
                    InitializeSession();
                    _tray = CreateTray();
                    if (_tray != null) HotkeyManager.InitializeGlobal(_tray.Handle);
                }

                Services.TypographyService.ApplyTypography(Services.ConfigService.CurrentConfig.GlobalSettings);
                Services.ThemeService.ApplyAccentPreferences();
                _window = new MainWindow();
                // 仍在同一个 STA 上，托盘 HWND 继续处理已投递的回调和全局热键。
                MainWindowService.Initialize(_window);
                if (_startedSilently) UiDispatcherService.Initialize(_window.DispatcherQueue);
                AccessibilityThemeService.Initialize();
                _window.Closed += OnMainWindowClosed;
                ApplyWindowPreferences(_window);
                Services.ThemeService.ApplyThemeToWindow(_window);
                Services.ThemeService.ApplyPersonalizationToWindow(_window);
                UpdateWindowTitle();
                _workingSet = new TrayWorkingSet(_window.DispatcherQueue, () =>
                    !_trayRestorePending && _tray is { IsAvailable: true, IsMenuOpen: false }
                    && !_window.AppWindow.IsVisible && _historyWarmupTask.IsCompleted && _knotLinkStartup.IsCompleted);
                // 基础外观先准备好，再激活窗口可以减少首帧闪动感。
                _window.Activate();
#if CONFIGURATION_REPAIR_ACCEPTANCE
                Services.Development.ConfigurationRepairAcceptance.Start(_window);
#endif
#if CLOUD_CREDENTIAL_UI_ACCEPTANCE
                Services.Development.CloudCredentialUiAcceptance.Start(_window);
#endif
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE
                Services.Development.MinecraftCoordinationUiAcceptance.Start(_window);
                Services.Development.MinecraftReadUiAcceptance.Start(_window);
#endif
#if MINECRAFT_REAL_UI_ACCEPTANCE
                Services.Development.MinecraftRealUiAcceptance.Start(_window);
#endif
                StartupTimingService.Mark("Window activated");
#if NATIVE_ARTIFACT_ACCEPTANCE
                Services.Development.PerformanceUiAcceptance.Start(_window);
#endif
#if FOLDER_MANAGER_UI_ACCEPTANCE
                Services.Development.FolderManagerUiAcceptance.Start(_window);
#endif
#if PERFORMANCE_POST_RUN_ACCEPTANCE
                Services.Development.PerformanceUiPostRunAcceptance.Start(_window);
#endif
#if SPATIAL_WORKSPACE_UI_ACCEPTANCE
                if (Environment.GetEnvironmentVariable("FOLDERREWIND_MERGE_UI") == "1")
                    Services.Development.MergeWorkspaceUiAcceptance.Start(_window);
                else Services.Development.SpatialWorkspaceUiAcceptance.Start(_window);
#endif
                if (!_startedSilently)
                {
                    var queue = _window.DispatcherQueue;
                    Program.Instance?.SetReady(() => queue.TryEnqueue(RestoreWindowFromTray));
                    queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (IsShuttingDown || ForceExitRequested) return;
                        StartHostServices();
                    });
                }
                else
                {
                    PluginService.EnableUiProjection();
                    NativeWindowActivationService.TryActivate(_window);
                }

                _window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, async () =>
                {
                    await Services.SponsorService.RefreshLicenseAsync();
                });
                LogService.Log(I18n.GetString("App_Log_OnLaunchedEnd"));
            }
            catch (Exception ex)
            {
                LogService.LogError("event=app.launch-failed; " + DiagnosticPrivacy.ExceptionMetadata(ex), "App");
            }
        }

        // 只有系统启动且用户选择静默时才进入这里。恢复模式或托盘不可用时仍显示窗口。
        internal static bool TryRunSilentStartup(string[] args)
        {
#if FOLDERREWIND_MSI
            WinRT.ComWrappersSupport.InitializeComWrappers();
#endif
            PluginRuntimeModeService.Initialize(args);
            ConfigService.Initialize();
            if (ConfigService.IsRecoveryMode ||
                ConfigService.CurrentConfig.GlobalSettings is not { RunOnStartup: true, SilentStartup: true })
                return false;

            I18n.SetLanguageOverride(ConfigService.CurrentConfig.GlobalSettings.Language);
            if (CreateTray() is not { } tray) return false;
            _tray = tray;
            _startedSilently = true;
            var previous = SynchronizationContext.Current;
            try
            {
                RegisterExceptionHandlers();
                SynchronizationContext.SetSynchronizationContext(tray);
                UiDispatcherService.InitializeResident(tray);
                InitializeSession();
                HotkeyManager.InitializeGlobal(tray.Handle);
                StartHostServices();
                Program.Instance?.SetReady(() => tray.TryEnqueue(RestoreWindowFromTray));
                StartupTimingService.Mark("Resident ready");

                // 没有 Shell 时也要接收产品通知并保留自动校验。建窗后不会重复启动。
                TaskObserver.Observe(ProductMessageService.StartAsync(_appLifetimeCancellation.Token), nameof(App));
                CoreFeatureValidationService.TryScheduleInitialValidation();
                if (tray.RunUntilActivation())
                    XamlGeneratedProgram.XamlGeneratedMain();
                return true;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                ShutdownTray();
            }
        }

        internal static void RegisterAppNotifications()
        {
            try
            {
                if (Services.AppRuntimeInfo.IsPackaged && Microsoft.Windows.AppNotifications.AppNotificationManager.IsSupported())
                {
                    Microsoft.Windows.AppNotifications.AppNotificationManager.Default.NotificationInvoked += OnAppNotificationInvoked;
                    Microsoft.Windows.AppNotifications.AppNotificationManager.Default.Register();
                    _notificationRegistered = true;
                }
            }
            catch (Exception notificationEx)
            {
                LogService.Log($"[App] AppNotificationManager registration skipped or failed: {notificationEx.Message}");
            }
        }

        private static void InitializeSession()
        {
            // 徽章与激活队列在首次建窗前就需要处理后台任务。
            try
            {
                Services.NotificationService.ClearBadge();
                Services.NotificationService.InitializeTaskBadgeTracking();
            }
            catch (Exception badgeEx)
            {
                LogService.Log($"[App] Failed to clear startup badge: {badgeEx.Message}");
            }

            NotificationNavigationService.Initialize(RestoreWindowFromTray);
            LogService.Log(I18n.GetString("App_Log_OnLaunchedBegin"));
            LogService.MarkSessionStart();

            if (!_startedSilently) I18n.SetLanguageOverride(ConfigService.CurrentConfig.GlobalSettings.Language);
            SponsorService.InitializeFromCache();
        }

        private static void StartHostServices()
        {
            ConfigService.StartRcloneCredentialMigrations();
            StartHistoryWarmup();
            TaskObserver.Observe(RecoverTerrainPublicationsAsync(), nameof(App));

            try { PluginService.Initialize(deferUiProjection: _startedSilently); }
            catch (Exception error) { LogService.Log(I18n.Format("App_Log_PluginInitException", error.Message)); }

            try { MiniWindowService.RegisterHotkey(); }
            catch (Exception error) { LogService.Log(I18n.Format("MiniWindow_Log_HotkeyRegisterFailed", error.Message)); }

            var startupSettings = ConfigService.CurrentConfig.GlobalSettings;
            if (startupSettings != null)
            {
                // 启动项状态探测走后台，不阻塞首屏渲染；仅在探测到偏差时回写配置。
                _startupStateProbeTask = Task.Run(async () =>
                {
                    try
                    {
                        var probe = await Services.StartupService.TryGetStartupEnabledAsync();
                        if (probe.success && startupSettings.RunOnStartup != probe.enabled)
                        {
                            var saveResult = await Services.ConfigService.UpdateAndSaveAsync((config, edit) =>
                            {
                                var settings = config.GlobalSettings;
                                edit.Set(() => settings.RunOnStartup, value => settings.RunOnStartup = value, probe.enabled);
                            });
                            if (!saveResult.Success)
                            {
                                LogService.LogWarning(
                                    $"[Startup] Failed to persist startup-task state: {saveResult.ErrorMessage}",
                                    nameof(App));
                            }
                        }
                    }
                    catch { }
                });
            }

            TaskObserver.Observe(StartAutomationObservedAsync(), nameof(App));
            // 初始化 KnotLink 互联服务（根据用户设置决定是否启用）
            _knotLinkStartup = Task.Run(async () =>
            {
                try
                {
                    var settings = Services.ConfigService.CurrentConfig?.GlobalSettings;
                    if (settings is { EnableKnotLink: true, AutoStartKnotLinkServer: true }
                        && !KnotLinkServerManagerService.IsServerProcessRunning())
                    {
                        if (KnotLinkServerManagerService.TryStartServer())
                        {
                            var host = string.IsNullOrWhiteSpace(settings.KnotLinkHost)
                                ? "127.0.0.1"
                                : settings.KnotLinkHost;
                            await KnotLinkServerManagerService.WaitForServerReadyAsync(host).ConfigureAwait(false);
                        }
                    }

                    await KnotLinkService.InitializeAsync().ConfigureAwait(false);
                }
                catch (Exception knotEx)
                {
                    LogService.Log(I18n.Format("App_Log_KnotLinkInitException", knotEx.Message));
                }
            });
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            e.Handled = true; // 防止直接崩溃
            System.Diagnostics.Debug.WriteLine(DiagnosticPrivacy.ExceptionMetadata(e.Exception));
            // 写入自定义日志文件
            LogService.LogError("event=app.ui-unhandled; " + DiagnosticPrivacy.ExceptionMetadata(e.Exception), "WinUI");
        }

        #endregion

        #region 语言与窗口标题

        public static void UpdateWindowTitle()
        {
            if (_window == null) return;

            var title = GetLocalizedWindowTitle();
            _window.Title = title;
            _window.AppWindow.Title = title;
        }

        private static string GetLocalizedWindowTitle()
        {
            var settings = Services.SponsorAppearancePreviewService.Visible;
            if (!string.IsNullOrWhiteSpace(settings.TitleText))
            {
                return settings.TitleText.Trim();
            }

            return Services.I18n.Format("App_WindowTitle");
        }

        #endregion

        #region 主窗口偏好应用

        private static void ApplyWindowPreferences(Window window)
        {
            if (window == null) return;

            var settings = Services.ConfigService.CurrentConfig?.GlobalSettings;
            if (settings == null) return;

            // 配置可被手动编辑，这里做一次保护性收敛，避免出现极端尺寸导致窗口异常。

            try
            {
                var appWindow = window.AppWindow;
                if (appWindow != null)
                {
                    MainWindowService.ApplySize(window, settings.StartupWidth, settings.StartupHeight);
                }
            }
            catch
            {

            }

        }

        #endregion

        #region 托盘图标与命令

        private static ResidentTray? CreateTray()
        {
            try { return new ResidentTray(ToggleResidentWindow, RestoreWindowFromTray, QuitFromTray); }
            catch (Exception error)
            {
                LogService.Log(I18n.Format("Tray_InitFailed", error.Message));
                return null;
            }
        }

        internal static Task<NotificationSendStatus> TryShowTrayNotificationAsync(string title, string message,
            NotificationSeverity severity, bool muteAudio, Func<bool> canSend)
        {
            if (_tray == null || ForceExitRequested)
            {
                return Task.FromResult(NotificationSendStatus.Unavailable);
            }
            return UiDispatcherService.RunOnUiAsync(() =>
            {
                if (!canSend()) return NotificationSendStatus.Canceled;
                try
                {
                    if (_tray is not { } tray || ForceExitRequested) return NotificationSendStatus.Unavailable;
                    return tray.ShowNotification(title, message, severity, muteAudio)
                        ? NotificationSendStatus.Submitted : NotificationSendStatus.Failed;
                }
                catch (Exception ex)
                {
                    LogService.Log(I18n.Format("Tray_InitFailed", ex.Message));
                    return NotificationSendStatus.Failed;
                }
            });
        }

        private static void ToggleResidentWindow()
        {
            if (IsShuttingDown || ForceExitRequested) return;
            if (_window == null) _tray?.RequestShow();
            else _app?.ToggleWindowVisibility();
        }

        private void ToggleWindowVisibility()
        {
            var window = _window;
            var appWindow = window?.AppWindow;
            var dispatcherQueue = window?.DispatcherQueue;
            if (appWindow == null || dispatcherQueue == null) return;

            try
            {
                if (appWindow.IsVisible)
                {
                    _trayRestorePending = false;
                    if (window is MainWindow main) main.HideToTray();
                    else appWindow.Hide();
                    return;
                }

                // 托盘菜单/Explorer 仍可能处于激活状态；把恢复动作排到当前
                // 回调之后，再显式请求激活，避免窗口仅显示但停留在后台层级。
                if (_trayRestorePending)
                {
                    return;
                }

                _trayRestorePending = true;
                if (!dispatcherQueue.TryEnqueue(
                        Microsoft.UI.Dispatching.DispatcherQueuePriority.High,
                        RestoreWindowFromTray))
                {
                    _trayRestorePending = false;
                    LogService.Log(I18n.Format(
                        "Tray_ToggleFailed",
                        "Failed to enqueue tray window restore."));
                }
            }
            catch (Exception ex)
            {
                _trayRestorePending = false;
                LogService.Log(I18n.Format("Tray_ToggleFailed", ex.Message));
            }
        }

        private void LaunchRecoveryCenter()
        {
            I18n.SetLanguageOverride(Services.ConfigService.CurrentConfig.GlobalSettings.Language);
            LogService.MarkSessionStart();

            var recoveryWindow = new Views.RecoveryCenterWindow();
            _window = recoveryWindow;
            MainWindowService.Initialize(_window);
            UiDispatcherService.Initialize(_window.DispatcherQueue);
            AccessibilityThemeService.Initialize();
            _window.Closed += OnMainWindowClosed;
            Services.ThemeService.ApplyThemeToWindow(_window);
            _window.Title = I18n.GetString("RecoveryCenter_WindowTitle");
            _window.AppWindow.Title = _window.Title;
            recoveryWindow.ApplyInitialBounds();
            WindowIconHelper.ApplyBeforeShow(_window);
            _window.Activate();
            Program.Instance?.SetReady(() => _window.DispatcherQueue.TryEnqueue(RestoreWindowFromTray));
        }

        private static void RestoreWindowFromTray()
        {
            if (IsShuttingDown || ForceExitRequested) return;
            if (_window == null)
            {
                _tray?.RequestShow();
                return;
            }

            try
            {
                var window = _window;
                var appWindow = window?.AppWindow;
                if (window == null || appWindow == null)
                {
                    return;
                }

                appWindow.Show(true);
                window.Activate();
                NativeWindowActivationService.TryActivate(window);
            }
            catch (Exception ex)
            {
                LogService.Log(I18n.Format("Tray_ToggleFailed", ex.Message));
            }
            finally
            {
                _trayRestorePending = false;
            }
        }

        private static void OnAppNotificationInvoked(
            Microsoft.Windows.AppNotifications.AppNotificationManager sender,
            Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs args)
        {
            NotificationNavigationService.QueueActivation(args.Arguments);
        }

        private static async void QuitFromTray()
        {
            try { await ExitApplicationAsync(); }
            catch (Exception error) { LogService.LogError("Could not finish shutting down.", nameof(App), error); NotificationService.ShowError(error.Message); }
        }

        private static Task? _exitTask;
        internal static bool IsShuttingDown => _exitTask != null && !_exitTask.IsCompleted;
        internal static Task ExitApplicationAsync(bool restartSafeMode = false) => _exitTask ??= ExitCoreAsync(restartSafeMode);

        private static async Task ExitCoreAsync(bool restartSafeMode)
        {
            // 先发布 _exitTask，防止同步失败或嵌套的托盘回调重复退出。
            await Task.Yield();
            var root = _window?.Content as Control;
            var shell = root as Views.ShellPage;
            var waitingForBackup = BackupService.HasActiveBackupOperations;
            if (waitingForBackup) shell?.ShowExitStatus(failed: false);
            if (root != null) root.IsEnabled = false;
            Program.Instance?.SetClosing(true);
            var automationWasRunning = Services.AutomationService.IsRunning;
            try
            {
                await Services.AutomationService.StopAsync();
                await PluginService.Initialization.WaitAsync(TimeSpan.FromSeconds(30));
                await Services.HistoryMaintenanceService.StopAsync();
                Services.MergeOperationService.BeginShutdown();
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (BackupService.HasActiveBackupOperations || BackupService.ActiveTasks.Any(task => task.IsExecuting) || Services.MergeOperationService.ActiveTasks.Length != 0
                    || Services.NativeHistoryConfigurationOperationGate.ForegroundOperations != 0
                    || Services.Plugins.V3.PluginV3BackupRunOwner.HasActiveRuns
                    || Services.KnotLink.KnotLinkCoordinationChannel.HasActiveInteractions
                    || Services.KnotLink.KnotLinkCoordinationChannel.Gate.IsBusy)
                {
                    if (DateTime.UtcNow >= deadline)
                        throw new InvalidOperationException(I18n.GetString("CloseDialog_ExitStillRunning"));
                    await Task.Delay(100);
                }
                await Services.CloudSyncService.DrainForExitAsync();
                await _knotLinkStartup;
                await Services.KnotLinkService.ShutdownAsync();
                await StopHistoryWarmupAsync();
                await _startupStateProbeTask;
                await ConfigService.StopRcloneCredentialMigrationsAsync();
                await ConfigService.SealForExitAsync();
            }
            catch (Exception error)
            {
                if (root != null) root.IsEnabled = true;
                HostActivity.Current.MarkCompleted();
                if (waitingForBackup) shell?.ShowExitStatus(failed: true);
                Program.Instance?.SetClosing(false);
                Services.MergeOperationService.CancelShutdown();
                Services.CloudSyncService.ResumeAfterExitFailure();
                _exitTask = null;
                Services.HistoryMaintenanceService.Start();
                if (automationWasRunning)
                {
                    try { await Services.AutomationService.StartAsync(TimeProvider.System, runStartupBackups: false); }
                    catch (Exception resumeError) { LogService.LogError("Automation could not resume after exit failure.", nameof(App), resumeError); }
                }
                if (!waitingForBackup || shell is null) NotificationService.ShowError(error.Message);
                LogService.LogError("Graceful exit failed.", nameof(App), error);
                throw;
            }
            Program.RestartSafeModeOnExit = restartSafeMode;
            // 标记强制退出，避免被 MainWindow 的“最小化到托盘”拦截逻辑再次兜回去。
            ForceExitRequested = true;

            // 关闭所有 Mini 窗口并释放 FileSystemWatcher
            try { Services.MiniWindowService.CloseAll(); } catch { }

            CleanupAppNotifications();

            var logResult = await LogService.StopForExitAsync();
            if (!logResult.Succeeded) System.Diagnostics.Debug.WriteLine("Log shutdown: " + logResult.Status);
            _window?.Close();
            if (_app != null) _app.Exit();
            else
            {
                SponsorService.Shutdown();
                _tray?.CompleteExit();
            }
        }

        private async void OnMainWindowClosed(object sender, WindowEventArgs args)
        {
            _workingSet?.Dispose();
            _workingSet = null;
            AccessibilityThemeService.Shutdown();
            if (!_startedSilently) ShutdownTray();
            await StopAutomationAsync();
            await StopHistoryWarmupAsync();
            Services.SponsorService.Shutdown();
            try { Services.MainWindowService.CloseSponsorWindow(); } catch { }
            // 主窗口关闭时清理 Mini 窗口
            try { Services.MiniWindowService.CloseAll(); } catch { }
            CleanupAppNotifications();
        }

        private static async Task StartAutomationObservedAsync()
        {
            try
            {
                await Services.AutomationService.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogService.LogError(
                    $"[Startup] Automation service failed to start: {ex.Message}",
                    nameof(App),
                    ex);
            }
        }

        private static async Task StopAutomationAsync()
        {
            try
            {
                await Services.AutomationService.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogService.LogError(
                    $"[Shutdown] Automation service failed to stop: {ex.Message}",
                    nameof(App),
                    ex);
            }
        }

        private static async Task RecoverTerrainPublicationsAsync()
        {
            var issues = await Task.Run(() => SpatialTransferPublication.Recover(ConfigService.ConfigDirectory));
            foreach (var issue in issues)
                NotificationService.ShowWarning(I18n.Format("Terrain_RecoveryIssue", issue));
        }

        private static void StartHistoryWarmup()
        {
            _historyWarmupTask = WarmHistoryRuntimesAsync(_appLifetimeCancellation.Token);
        }

        private static async Task WarmHistoryRuntimesAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Run(
                    () => FolderRewind.History.Application.NativeHistoryCoreGateway.InitializeAsync(
                        Services.ConfigService.CurrentConfig,
                        Services.ConfigService.ConfigDirectory,
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                StartupTimingService.Mark("History warmup completed");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                LogService.LogError(
                    $"[Startup] Native History warmup failed: {ex.Message}",
                    nameof(App),
                    ex);
            }
        }

        private static async Task StopHistoryWarmupAsync()
        {
            if (!_appLifetimeCancellation.IsCancellationRequested)
            {
                _appLifetimeCancellation.Cancel();
            }

            try
            {
                await _historyWarmupTask.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static void ShutdownTray()
        {
            HotkeyManager.Shutdown();
            _tray?.Dispose();
            _tray = null;
        }

        private static void CleanupAppNotifications()
        {
            if (!_notificationRegistered) return;
            _notificationRegistered = false;
            try
            {
                if (Microsoft.Windows.AppNotifications.AppNotificationManager.IsSupported())
                {
                    Microsoft.Windows.AppNotifications.AppNotificationManager.Default.NotificationInvoked -= OnAppNotificationInvoked;
                    Microsoft.Windows.AppNotifications.AppNotificationManager.Default.Unregister();
                }
            }
            catch
            {
            }
        }

        #endregion

    }
}

