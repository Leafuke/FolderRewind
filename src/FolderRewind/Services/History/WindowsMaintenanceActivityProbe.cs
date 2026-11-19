using FolderRewind.History.Retention;
using System;
using System.Runtime.InteropServices;

namespace FolderRewind.Services;

internal sealed class WindowsMaintenanceActivityProbe : IDisposable
{
    private IntPtr _query, _disk;
    private ulong _idle, _total;
    internal WindowsMaintenanceActivityProbe()
    {
        if (PdhOpenQuery(IntPtr.Zero, UIntPtr.Zero, out _query) == 0)
        {
            if (PdhAddEnglishCounter(_query, @"\PhysicalDisk(_Total)\Avg. Disk Queue Length", UIntPtr.Zero, out _disk) != 0)
                _disk = IntPtr.Zero;
            PdhCollectQueryData(_query);
        }
    }
    internal HistoryMaintenanceActivity Sample()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref input) || !GetSystemTimes(out var idle, out var kernel, out var user)) return new(default, 100, 100, false);
        ulong total = kernel.Value + user.Value, delta = total - _total, idleDelta = idle.Value - _idle;
        bool initialized = _total != 0 && delta != 0;
        _total = total; _idle = idle.Value;
        double cpu = initialized ? Math.Clamp(100d * (1 - (double)idleDelta / delta), 0, 100) : 100;
        var away = TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - input.Tick));
        if (_query == IntPtr.Zero || _disk == IntPtr.Zero || PdhCollectQueryData(_query) != 0
            || PdhGetFormattedCounterValue(_disk, 0x200, IntPtr.Zero, out var disk) != 0 || disk.Status > 1)
            return new(away, cpu, 100, false);
        return new(away, cpu, Math.Max(0, disk.Value), initialized);
    }
    public void Dispose() { if (_query != IntPtr.Zero) PdhCloseQuery(_query); _query = IntPtr.Zero; }
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low, High; public readonly ulong Value => ((ulong)High << 32) | Low; }
    [StructLayout(LayoutKind.Explicit)] private struct CounterValue { [FieldOffset(0)] public uint Status; [FieldOffset(8)] public double Value; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInput value);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")] private static extern uint PdhOpenQuery(IntPtr source, UIntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, UIntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
}
