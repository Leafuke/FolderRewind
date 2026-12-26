using System;
using System.Collections.Generic;

namespace FolderRewind.Services;

public enum AutomationTriggerKind
{
    None = 0,
    Scheduled = 1,
    Interval = 2
}

public readonly record struct AutomationScheduleCandidate(
    int MonthSelection,
    int DaySelection,
    int Hour,
    int Minute,
    DateTime LastTriggeredUtc)
{
    public bool IsMonthEnd { get; init; }

    public bool IsValid => Hour is >= 0 and < 24 && Minute is >= 0 and < 60
        && (DaySelection == 0 || MonthSelection is >= 0 and <= 12
            && (IsMonthEnd || DaySelection >= 1
                && DaySelection <= (MonthSelection == 0 ? 31 : DateTime.DaysInMonth(2000, MonthSelection))));

    public bool ShouldTriggerNow(DateTime nowLocal)
        => nowLocal.Hour == Hour && nowLocal.Minute == Minute
            && (DaySelection == 0 || DayInMonth(nowLocal.Year, nowLocal.Month) == nowLocal.Day);

    private int DayInMonth(int year, int month)
    {
        if (MonthSelection != 0 && MonthSelection != month) return 0;
        var last = DateTime.DaysInMonth(year, month);
        return IsMonthEnd ? last : DaySelection <= last ? DaySelection : 0;
    }

    public DateTime? CalculateNextRun(DateTime now)
    {
        if (!IsValid) return null;
        if (DaySelection == 0)
        {
            var today = now.Date.AddHours(Hour).AddMinutes(Minute);
            if (today > now) return today;
            return today.Date == DateTime.MaxValue.Date ? null : today.AddDays(1);
        }

        // A February 29 can be eight years away across a non-leap century.
        var lastYear = Math.Min(DateTime.MaxValue.Year, now.Year + 8);
        for (int year = now.Year; year <= lastYear; year++)
        {
            for (int month = year == now.Year ? now.Month : 1; month <= 12; month++)
            {
                var day = DayInMonth(year, month);
                if (day <= 0) continue;
                var candidate = new DateTime(year, month, day, Hour, Minute, 0, now.Kind);
                if (candidate > now) return candidate;
            }
        }
        return null;
    }
}

public readonly record struct AutomationTriggerDecision(
    AutomationTriggerKind Kind,
    int ScheduleEntryIndex,
    int IntervalMinutes)
{
    public static AutomationTriggerDecision None => new(AutomationTriggerKind.None, -1, 0);
}

public static class AutomationSchedulePolicy
{
    private static readonly TimeSpan ScheduledTriggerDeduplicationWindow = TimeSpan.FromMinutes(2);

    public static AutomationTriggerDecision Evaluate(
        DateTime nowLocal,
        DateTime utcNow,
        bool scheduledMode,
        IReadOnlyList<AutomationScheduleCandidate> scheduleEntries,
        bool intervalMode,
        int intervalMinutes,
        DateTime lastAutoBackupUtc)
    {
        ArgumentNullException.ThrowIfNull(scheduleEntries);

        if (scheduledMode)
        {
            for (var index = 0; index < scheduleEntries.Count; index++)
            {
                var entry = scheduleEntries[index];
                if (!entry.ShouldTriggerNow(nowLocal)) continue;
                if (entry.LastTriggeredUtc != DateTime.MinValue
                    && utcNow - entry.LastTriggeredUtc < ScheduledTriggerDeduplicationWindow)
                    continue;

                return new AutomationTriggerDecision(AutomationTriggerKind.Scheduled, index, 0);
            }
        }

        if (!intervalMode)
            return AutomationTriggerDecision.None;

        var normalizedInterval = Math.Clamp(intervalMinutes, 1, 10080);
        var isDue = lastAutoBackupUtc == DateTime.MinValue
            || utcNow - lastAutoBackupUtc >= TimeSpan.FromMinutes(normalizedInterval);
        return isDue
            ? new AutomationTriggerDecision(AutomationTriggerKind.Interval, -1, normalizedInterval)
            : AutomationTriggerDecision.None;
    }
}
