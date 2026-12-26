using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using Microsoft.UI.Dispatching;
using System;
using System.Runtime.InteropServices;

namespace FolderRewind.Services;

/// <summary>仅在主窗口创建后运行。显隐变化及最终回收都在同一 STA 上串行处理。</summary>
internal sealed class TrayWorkingSet : IDisposable
{
    private readonly TrayIdlePeriod _period = new(TimeProvider.System);
    private readonly HostActivity _work = HostActivity.Current;
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<bool> _canTrim;

    internal TrayWorkingSet(DispatcherQueue queue, Func<bool> canTrim)
    {
        _canTrim = canTrim;
        _timer = queue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += CheckIdle;
        MainWindowService.VisibilityChanged += OnVisibilityChanged;
        NotificationService.RunningTaskCountChanged += OnTaskCountChanged;
    }

    private void OnTaskCountChanged(int count) => _work.MarkCompleted();

    private void OnVisibilityChanged(bool visible)
    {
        _timer.Stop();
        _period.SetVisible(visible);
        if (!visible) Schedule(TrayIdlePeriod.Delay);
    }

    private void Schedule(TimeSpan delay)
    {
        _timer.Interval = delay < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : delay;
        _timer.Start();
    }

    private TimeSpan GetIdleDuration()
    {
        if (App.IsShuttingDown || !_canTrim() || MainWindowService.HasOtherWindows || NotificationService.GetRunningTaskCount() != 0
            || BackupService.HasActiveBackupOperations || MergeOperationService.ActiveTasks.Length != 0
            || NativeHistoryConfigurationOperationGate.ForegroundOperations != 0 || CloudSyncService.IsTransferring
            || !PluginService.Initialization.IsCompleted || PluginV3BackupRunOwner.HasActiveRuns
            || KnotLinkCoordinationChannel.HasActiveInteractions || KnotLinkCoordinationChannel.Gate.IsBusy)
            return TimeSpan.Zero;

        var plugins = PluginV3RuntimeService.Runtime.IdleDuration;
        var host = _work.IdleDuration;
        return host < plugins ? host : plugins;
    }

    private void CheckIdle(DispatcherQueueTimer sender, object args)
    {
        if (MainWindowService.IsVisible || App.ForceExitRequested) return;
        try
        {
            if (_period.NextCheck(GetIdleDuration()) is not { } remaining) return;
            if (remaining > TimeSpan.Zero)
            {
                Schedule(remaining);
                return;
            }

            // 只裁剪当前进程的驻留页。不会关闭窗口、阻塞等待 GC 或改变后台任务的调度优先级。
            if (!K32EmptyWorkingSet(GetCurrentProcess()))
                LogService.LogWarning($"Working set trim failed ({Marshal.GetLastWin32Error()}).", nameof(TrayWorkingSet));
        }
        catch (Exception error)
        {
            LogService.LogError("Could not trim the idle working set.", nameof(TrayWorkingSet), error);
        }
    }

    public void Dispose()
    {
        MainWindowService.VisibilityChanged -= OnVisibilityChanged;
        NotificationService.RunningTaskCountChanged -= OnTaskCountChanged;
        _period.SetVisible(true);
        _timer.Stop();
        _timer.Tick -= CheckIdle;
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool K32EmptyWorkingSet(nint process);
}
