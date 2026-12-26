using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class TrayIdlePeriodTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    [TestMethod]
    public void ColdStartupAndVisibleWindowNeverTrimAndRestoringCancelsPendingAttempt()
    {
        var clock = new Clock();
        var period = new TrayIdlePeriod(clock);
        clock.Advance(600);
        Assert.IsNull(period.NextCheck(TimeSpan.MaxValue));
        period.SetVisible(false);
        clock.Advance(299);
        Assert.AreEqual(TimeSpan.FromSeconds(1), period.NextCheck(TimeSpan.MaxValue));
        period.SetVisible(true);
        clock.Advance(2);
        Assert.IsNull(period.NextCheck(TimeSpan.MaxValue));
        period.SetVisible(false);
        Assert.AreEqual(TimeSpan.FromMinutes(5), period.NextCheck(TimeSpan.MaxValue));
    }

    [TestMethod]
    public void OnlyOneAttemptPerHideIncludingDuplicateNotificationsAndLateTicks()
    {
        var clock = new Clock();
        var period = new TrayIdlePeriod(clock);
        period.SetVisible(false);
        clock.Advance(300);
        Assert.AreEqual(TimeSpan.Zero, period.NextCheck(TimeSpan.MaxValue));
        period.SetVisible(false);
        clock.Advance(600);
        Assert.IsNull(period.NextCheck(TimeSpan.MaxValue));
        period.SetVisible(true);
        period.SetVisible(false);
        clock.Advance(310);
        Assert.AreEqual(TimeSpan.Zero, period.NextCheck(TimeSpan.MaxValue));
    }

    [TestMethod]
    public void ShortWorkBetweenChecksRestartsFullIdleDelay()
    {
        var clock = new Clock();
        var work = new HostActivity(clock);
        var period = new TrayIdlePeriod(clock);
        period.SetVisible(false);
        clock.Advance(225);
        using (work.Begin()) clock.Advance(15);
        clock.Advance(60);
        Assert.AreEqual(TimeSpan.FromMinutes(4), period.NextCheck(work.IdleDuration));
        clock.Advance(240);
        Assert.AreEqual(TimeSpan.Zero, period.NextCheck(work.IdleDuration));
    }

    [TestMethod]
    public void OverlappingJobsAndOtherWindowsDeferUntilLastCompletion()
    {
        var clock = new Clock();
        var work = new HostActivity(clock);
        var period = new TrayIdlePeriod(clock);
        period.SetVisible(false);
        var first = work.Begin();
        var last = work.Begin();
        first.Dispose();
        first.Dispose();
        clock.Advance(600);
        Assert.AreEqual(TimeSpan.FromMinutes(5), period.NextCheck(work.IdleDuration));
        last.Dispose();
        clock.Advance(200);
        work.MarkCompleted();
        clock.Advance(100);
        Assert.AreEqual(TimeSpan.FromSeconds(200), period.NextCheck(work.IdleDuration));
        clock.Advance(200);
        Assert.AreEqual(TimeSpan.Zero, period.NextCheck(work.IdleDuration));
    }
}
