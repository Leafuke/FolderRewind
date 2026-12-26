using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FolderRewind.Services;

/// <summary>通知区域的图标与菜单。HWND 由 ResidentTray 持有，Explorer 重启时只重建图标。</summary>
internal sealed class NativeTrayIcon(nint window) : IDisposable
{
    internal const uint CallbackMessage = 0x8002;
    internal const uint IconId = 1;
    private const uint Add = 0, Modify = 1, Delete = 2, SetFocus = 3, SetVersion = 4;
    private const uint MessageFlag = 1, IconFlag = 2, TipFlag = 4, InfoFlag = 0x10, GuidFlag = 0x20, ShowTip = 0x80;
    private const uint NoSound = 0x10, RespectQuietTime = 0x80;
    // 沿用旧版的通知区域标识，让同一路径升级后保留用户的图标显示偏好。
    private readonly Guid _identity = new(SHA256.HashData(
        Encoding.UTF8.GetBytes((Environment.ProcessPath ?? AppContext.BaseDirectory) + "_")).AsSpan(0, 16));
    private nint _image;

    internal bool IsRegistered { get; private set; }

    internal bool Register()
    {
        IsRegistered = false;
        if (_image == 0)
        {
            _image = LoadImageW(0, Path.Combine(AppContext.BaseDirectory, "Assets", "logo.ico"),
                1 /* IMAGE_ICON */, GetSystemMetrics(49), GetSystemMetrics(50), 0x10 /* LR_LOADFROMFILE */);
            if (_image == 0) throw new Win32Exception();
        }

        var data = CreateData(MessageFlag | IconFlag | TipFlag | ShowTip);
        data.Callback = CallbackMessage;
        data.Icon = _image;
        data.Tip = Limit(I18n.GetString("Tray_ToolTip"), 127);
        // TaskbarCreated 可能来自 DPI 变化，此时旧图标仍存在。
        if (!Shell_NotifyIconW(Add, ref data) && !Shell_NotifyIconW(Modify, ref data)) return false;
        data.Version = 4;
        if (!Shell_NotifyIconW(SetVersion, ref data))
        {
            Shell_NotifyIconW(Delete, ref data);
            return false;
        }
        IsRegistered = true;
        return true;
    }

    internal bool Notify(string title, string message, NotificationSeverity severity, bool mute)
    {
        var data = CreateData(InfoFlag);
        data.Title = Limit(title, 63);
        data.Info = Limit(message, 255);
        data.InfoFlags = RespectQuietTime | (mute ? NoSound : 0) | (severity switch
        {
            NotificationSeverity.Warning => 2u,
            NotificationSeverity.Error => 3u,
            _ => 1u
        });
        return IsRegistered && Shell_NotifyIconW(Modify, ref data);
    }

    // NOTIFYICONDATA 的定长字段包含末尾空字符，截断时不要拆开代理项对。
    private static string Limit(string? value, int maximum)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Length <= maximum) return value;
        return value[..(char.IsHighSurrogate(value[maximum - 1]) ? maximum - 1 : maximum)];
    }

    internal enum MenuCommand { None, Toggle, Exit }

    internal MenuCommand ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) throw new Win32Exception();
        try
        {
            if (!AppendMenuW(menu, 0, (nuint)MenuCommand.Toggle, I18n.GetString("Tray_ShowHide"))
                || !AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, 0, null)
                || !AppendMenuW(menu, 0, (nuint)MenuCommand.Exit, I18n.GetString("Tray_Exit")))
                throw new Win32Exception();

            // 键盘唤起时光标可能在另一个屏幕，优先使用图标自身的位置。
            var id = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = window, Id = IconId, Guid = _identity };
            Point point;
            if (Shell_NotifyIconGetRect(in id, out var bounds) == 0)
                point = new((bounds.Left + bounds.Right) / 2, (bounds.Top + bounds.Bottom) / 2);
            else if (!GetCursorPos(out point)) return MenuCommand.None;

            SetForegroundWindow(window);
            const uint flags = 0x100 | 0x80 | 2 /* TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON */;
            var command = (MenuCommand)TrackPopupMenu(menu, flags, point.X, point.Y, 0, window, 0);
            PostMessageW(window, 0, 0, 0);
            if (command == MenuCommand.None)
            {
                var data = CreateData(0);
                Shell_NotifyIconW(SetFocus, ref data);
            }
            return command;
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (IsRegistered)
        {
            var data = CreateData(0);
            Shell_NotifyIconW(Delete, ref data);
            IsRegistered = false;
        }
        if (_image != 0) DestroyIcon(_image);
        _image = 0;
    }

    private IconData CreateData(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<IconData>(), Window = window, Id = IconId, Guid = _identity, Flags = flags | GuidFlag,
        Tip = "", Info = "", Title = ""
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll", ExactSpelling = true)] private static extern bool Shell_NotifyIconW(uint operation, ref IconData data);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(in IconIdentifier id, out Rect rect);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint LoadImageW(nint instance, string name, int type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? title);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
}
