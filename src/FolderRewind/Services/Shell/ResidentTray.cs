using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace FolderRewind.Services;

/// <summary>
/// 两种启动路径共用入口 STA 上的隐藏窗口。首次开窗后，WinUI 继续处理这个 HWND 的消息，
/// 已捕获的 SynchronizationContext、在途配置写入和全局热键都不需要跨线程迁移。
/// </summary>
internal sealed class ResidentTray : SynchronizationContext, IUiDispatcher, IDisposable
{
    private const uint DispatchMessageId = 0x8000 + 1;
    private const uint CloseMessage = 0x0010;
    private const uint TimerMessage = 0x0113;
    private const nuint RetryTimer = 1;
    private readonly Thread _owner = Thread.CurrentThread;
    private readonly Queue<Action> _pending = new();
    private readonly uint _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly NativeTrayIcon _icon;
    private int _retryCount;
    private readonly SubclassProc _callback;
    private readonly Action _toggle, _show, _quit;
    private bool _disposed, _showRequested, _exitCompleted, _menuPending;

    public nint Handle { get; }
    public bool IsAvailable => !_disposed && _icon.IsRegistered;
    public bool IsMenuOpen => _menuPending;
    public bool HasThreadAccess => Thread.CurrentThread == _owner;

    public ResidentTray(Action toggle, Action show, Action quit)
    {
        _toggle = toggle;
        _show = show;
        _quit = quit;
        _callback = WindowProc;
        // HWND_MESSAGE 收不到 TaskbarCreated 广播，使用不显示的顶层工具窗口。
        Handle = CreateWindowExW(0x80 /* WS_EX_TOOLWINDOW */, "STATIC", "FolderRewind.Tray",
            0x80000000 /* WS_POPUP */, 0, 0, 0, 0, 0, 0, 0, 0);
        if (Handle == 0) throw new Win32Exception();
        _icon = new NativeTrayIcon(Handle);
        try
        {
            if (_taskbarCreated == 0 || !SetWindowSubclass(Handle, _callback, 1, 0))
                throw new Win32Exception();
            RegisterIcon();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void RegisterIcon()
    {
        if (_disposed) return;
        KillTimer(Handle, RetryTimer);
        if (_icon.Register())
        {
            _retryCount = 0;
            return;
        }

        // 登录时 Explorer 可能尚未就绪。三次重试仍然失败时确保用户能看到窗口。
        if (_retryCount < 3 && SetTimer(Handle, RetryTimer, 1000u << _retryCount++, 0) != 0) return;
        LogService.Log(I18n.Format("Tray_InitFailed", "Shell_NotifyIconW"));
        TryEnqueue(_show);
    }

    public bool ShowNotification(string title, string message, NotificationSeverity severity, bool muteAudio)
    {
        if (_icon.Notify(title, message, severity, muteAudio)) return true;
        RegisterIcon();
        return _icon.Notify(title, message, severity, muteAudio);
    }

    public void RequestShow() => _showRequested = true;
    public void CompleteExit() => _exitCompleted = true;

    public bool RunUntilActivation()
    {
        // Application.Start 会创建自己的 DispatcherQueue，不能在这里先创建另一套。
        while (!_showRequested && !_exitCompleted)
        {
            var result = GetMessageW(out var message, 0, 0, 0);
            if (result < 0) throw new Win32Exception();
            if (result == 0) { _quit(); continue; }
            TranslateMessage(in message);
            DispatchMessageW(in message);
        }
        return !_exitCompleted;
    }

    public override SynchronizationContext CreateCopy() => this;
    public override void Post(SendOrPostCallback d, object? state) => TryEnqueue(() => d(state));

    public bool TryEnqueue(Action action)
    {
        lock (_pending)
        {
            // 只发唤醒消息，不把委托或托管指针放到窗口消息参数中。
            if (_disposed || !PostMessageW(Handle, DispatchMessageId, 0, 0)) return false;
            _pending.Enqueue(action);
            return true;
        }
    }

    private nint WindowProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == CloseMessage) { TryEnqueue(_quit); return 0; }
        if (message == _taskbarCreated)
        {
            _retryCount = 0;
            TryEnqueue(RegisterIcon);
            return 0;
        }
        if (message == TimerMessage && wParam == RetryTimer)
        {
            KillTimer(Handle, RetryTimer);
            if (!IsAvailable) TryEnqueue(RegisterIcon);
            return 0;
        }
        if (message == NativeTrayIcon.CallbackMessage)
        {
            // NOTIFYICON_VERSION_4 把图标编号放在高位，低位为通知。只处理一组语义事件，
            // 否则 WM_LBUTTONUP 和 NIN_SELECT 会让窗口在同一次单击中显示再隐藏。
            // 使用 GUID 标识时 Shell 也可能不回传数值 ID。此 HWND 仅拥有一个图标。
            if (((uint)lParam >> 16) is not (0 or NativeTrayIcon.IconId)) return 0;
            switch ((ushort)lParam)
            {
                case 0x400: // NIN_SELECT
                case 0x401: // NIN_KEYSELECT
                    TryEnqueue(_toggle);
                    break;
                case 0x405: // NIN_BALLOONUSERCLICK
                    TryEnqueue(_show);
                    break;
                case 0x7B: // WM_CONTEXTMENU
                    if (!_menuPending) _menuPending = TryEnqueue(ShowMenu);
                    break;
            }
            return 0;
        }
        if (message != DispatchMessageId) return DefSubclassProc(hwnd, message, wParam, lParam);
        Action? action;
        lock (_pending) _pending.TryDequeue(out action);
        try { action?.Invoke(); }
        catch (Exception error) { LogService.LogError("Tray dispatch failed.", nameof(ResidentTray), error); }
        return 0;
    }

    private void ShowMenu()
    {
        try
        {
            switch (_icon.ShowMenu())
            {
                case NativeTrayIcon.MenuCommand.Toggle: TryEnqueue(_toggle); break;
                case NativeTrayIcon.MenuCommand.Exit: TryEnqueue(_quit); break;
            }
        }
        finally
        {
            _menuPending = false;
            HostActivity.Current.MarkCompleted();
        }
    }

    public void Dispose()
    {
        lock (_pending)
        {
            if (_disposed) return;
            _disposed = true;
            _pending.Clear();
        }
        KillTimer(Handle, RetryTimer);
        _icon.Dispose();
        RemoveWindowSubclass(Handle, _callback, 1);
        DestroyWindow(Handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public System.Drawing.Point Point;
        public uint Private;
    }

    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll", SetLastError = true)] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint interval, nint callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetMessageW(out Message message, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(in Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(in Message message);
}
