using System;
using System.Threading;

namespace FolderRewind.Services;

/// <summary>每轮隐藏只允许一次尝试。计时使用单调时钟，不受系统时间调整影响。</summary>
internal sealed class TrayIdlePeriod(TimeProvider clock)
{
    internal static readonly TimeSpan Delay = TimeSpan.FromMinutes(5);
    private long? _hiddenAt;
    private bool _used;

    internal void SetVisible(bool visible)
    {
        if (visible) { _hiddenAt = null; _used = false; }
        else _hiddenAt ??= clock.GetTimestamp();
    }

    // null 表示无需再计时，零表示由调用方执行一次回收。短任务即使落在两次检查之间也会重置空闲期。
    internal TimeSpan? NextCheck(TimeSpan idleDuration)
    {
        if (_hiddenAt is not { } start || _used) return null;
        var elapsed = clock.GetElapsedTime(start);
        var idle = elapsed < idleDuration ? elapsed : idleDuration;
        if (idle < Delay) return Delay - idle;
        _used = true;
        return TimeSpan.Zero;
    }
}

/// <summary>跨线程的业务活动记录。后台只写计数和时间戳，不唤醒 UI 或改动业务调度。</summary>
internal sealed class HostActivity(TimeProvider clock)
{
    internal static HostActivity Current { get; } = new(TimeProvider.System);
    private int _active;
    private long _lastCompletion = clock.GetTimestamp();

    internal TimeSpan IdleDuration => Volatile.Read(ref _active) != 0
        ? TimeSpan.Zero : clock.GetElapsedTime(Volatile.Read(ref _lastCompletion));

    internal void MarkCompleted() => Volatile.Write(ref _lastCompletion, clock.GetTimestamp());

    internal IDisposable Begin()
    {
        Interlocked.Increment(ref _active);
        return new Scope(this);
    }

    private sealed class Scope(HostActivity owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            owner.MarkCompleted();
            Interlocked.Decrement(ref owner._active);
        }
    }
}
