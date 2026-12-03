using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FolderRewind.History.Retention;

public enum HistoryCleanupExecutionMode { ManualRewrite, AutomaticPruneOnly }

public sealed record HistoryMaintenanceProfile(int CpuPercent = 20, int Threads = 1,
    long HashBytesPerSecond = 16L * 1024 * 1024, int BatchSize = 64);

/// <summary>Operation-scoped limits. Never changes the UI process or a foreground backup's policy.</summary>
public static class HistoryMaintenanceExecution
{
    private static readonly AsyncLocal<HistoryMaintenanceProfile?> Ambient = new();
    public static HistoryMaintenanceProfile? Current => Ambient.Value;
    public static IDisposable Enter(HistoryMaintenanceProfile? profile = null)
    {
        var previous = Ambient.Value;
        Ambient.Value = profile ?? new();
        return new Scope(() => Ambient.Value = previous);
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        return await HashAsync(stream, token).ConfigureAwait(false);
    }

    internal static async Task<string> HashAsync(Stream stream, CancellationToken token)
    {
        if (Current is null)
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        var elapsed = Stopwatch.StartNew();
        long total = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            hash.AppendData(buffer, 0, count); total += count;
            await PaceHashAsync(total, elapsed, token).ConfigureAwait(false);
        }
        Services.HistoryOperationDiagnostics.Current?.Count("retention-storage-hash-bytes", total);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static async ValueTask PaceHashAsync(long total, Stopwatch elapsed, CancellationToken token)
    {
        if (Current?.HashBytesPerSecond is not (> 0 and var rate)) return;
        var delay = TimeSpan.FromSeconds((double)total / rate) - elapsed.Elapsed;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
    }

    internal static IDisposable Limit(Process process)
    {
        if (Current is not { } profile || !OperatingSystem.IsWindows()) return new Scope(() => { });
        var job = CreateJobObject(IntPtr.Zero, null);
        try
        {
            if (job.IsInvalid) throw new IOException("[maintenance.resource-limit-unavailable] Cannot create the maintenance CPU budget.");
            var info = new CpuLimit { Flags = 5, Rate = checked((uint)Math.Clamp(profile.CpuPercent, 1, 100) * 100) };
            if (!SetInformationJobObject(job, 15, ref info, (uint)Marshal.SizeOf<CpuLimit>())
                || !AssignProcessToJobObject(job, process.Handle))
            {
                if (process.HasExited) { job.Dispose(); return new Scope(() => { }); }
                throw new IOException("[maintenance.resource-limit-unavailable] Cannot apply the maintenance CPU budget.");
            }
            if (!process.HasExited) process.PriorityClass = ProcessPriorityClass.BelowNormal;
            return job;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            job.Dispose(); throw;
        }
    }

    private sealed class Scope(Action release) : IDisposable { public void Dispose() => release(); }
    [StructLayout(LayoutKind.Sequential)] private struct CpuLimit { public uint Flags, Rate; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref CpuLimit information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}
