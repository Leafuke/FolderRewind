using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class AutomationPolicyTests
{
    [TestMethod]
    [DataRow(0, 31, "2027-02-01", "2027-03-31")]
    [DataRow(0, 31, "2027-04-01", "2027-05-31")]
    [DataRow(2, 29, "2027-01-01", "2028-02-29")]
    [DataRow(2, 29, "2096-03-01", "2104-02-29")]
    [DataRow(2, 0, "2027-12-31", "2027-12-31")]
    public void PreviewIsTheNextDateThatActuallyRuns(int month, int day, string start, string expected)
    {
        var entry = new FolderRewind.Models.ScheduleEntry { MonthSelection = month, DaySelection = day, Hour = 8 };
        var from = DateTime.Parse(start, System.Globalization.CultureInfo.InvariantCulture);
        var next = DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture).AddHours(8);
        Assert.AreEqual(next, entry.CalculateNextRun(from));
        for (var date = from.AddHours(8); date <= next; date = date.AddDays(1))
        {
            var decision = AutomationSchedulePolicy.Evaluate(date, date, true, [entry.ToCandidate()], false, 60, default);
            Assert.AreEqual(date == next, decision.Kind == AutomationTriggerKind.Scheduled);
        }
        Assert.AreNotEqual(next, entry.CalculateNextRun(next));
    }

    [TestMethod]
    [DataRow(2027, 2, 28)]
    [DataRow(2028, 2, 29)]
    [DataRow(2027, 4, 30)]
    [DataRow(2027, 12, 31)]
    public void MonthEndRoundTripsIndependentlyOfLiteralDates(int year, int month, int day)
    {
        var entry = new FolderRewind.Models.ScheduleEntry { DayOptionIndex = 32 };
        var json = System.Text.Json.JsonSerializer.Serialize(entry);
        var copy = System.Text.Json.JsonSerializer.Deserialize<FolderRewind.Models.ScheduleEntry>(json)!;
        Assert.AreEqual(2, copy.MonthSelection);
        Assert.AreEqual(31, copy.DaySelection);
        Assert.AreEqual(0, copy.MonthEndMonthSelection);
        Assert.AreEqual(0, copy.MonthOptionIndex);
        Assert.AreEqual(32, copy.DayOptionIndex);
        var next = new DateTime(year, month, day, 8, 0, 0);
        Assert.AreEqual(next, copy.CalculateNextRun(new DateTime(year, month, 1)));
        Assert.IsTrue(copy.ShouldTriggerNow(next));
        Assert.IsFalse(copy.ShouldTriggerNow(next.AddDays(-1)));
        copy.MonthOptionIndex = month == 1 ? 2 : 1;
        Assert.IsFalse(copy.ShouldTriggerNow(next));
        copy.DayOptionIndex = -1;
        Assert.AreEqual(32, copy.DayOptionIndex);
        copy.DayOptionIndex = 31;
        Assert.IsFalse(copy.LastDayOfMonth);
        Assert.IsNull(copy.MonthEndMonthSelection);
        Assert.AreEqual(month == 1 ? 2 : 1, copy.MonthSelection);
        Assert.AreEqual(31, copy.DaySelection);
    }

    [TestMethod]
    public void LegacyDropdownValuesStayInRangeButNeverMatchAMonthEndSchedule()
    {
        var entry = new FolderRewind.Models.ScheduleEntry { MonthSelection = 2, DaySelection = 31 };
        Assert.IsNull(entry.CalculateNextRun(new DateTime(2027, 1, 1)));
        Assert.IsFalse(entry.LastDayOfMonth, "An old invalid pair must not acquire a new meaning.");
        entry.DayOptionIndex = 32;
        entry.MonthOptionIndex = -1;
        Assert.AreEqual(2, entry.MonthOptionIndex);
        Assert.AreEqual(new DateTime(2028, 2, 29, 8, 0, 0), entry.CalculateNextRun(new DateTime(2028, 1, 1)));
        var legacy = new AutomationScheduleCandidate(entry.MonthSelection, entry.DaySelection, entry.Hour, entry.Minute, default);
        for (var day = new DateTime(2027, 1, 1, 8, 0, 0); day.Year < 2029; day = day.AddDays(1))
            Assert.IsFalse(legacy.ShouldTriggerNow(day));
        entry.MonthSelection = 3;
        Assert.IsFalse(entry.LastDayOfMonth);
        Assert.IsTrue(entry.ShouldTriggerNow(new DateTime(2028, 3, 31, 8, 0, 0)));
    }

    [TestMethod]
    public void LegacyRulesAndInvalidIndicesDoNotTurnIntoMonthEnd()
    {
        var date = new DateTime(2027, 2, 28, 8, 0, 0);
        foreach (var day in new[] { -1, 31, 32 })
        {
            var legacy = System.Text.Json.JsonSerializer.Deserialize<FolderRewind.Models.ScheduleEntry>(
                $$"""{"DaySelection":{{day}},"Extra":1}""")!;
            Assert.IsFalse(legacy.ShouldTriggerNow(date));
            Assert.AreNotEqual(32, legacy.DayOptionIndex);
            Assert.AreEqual(1, legacy.SchemaExtensions["Extra"].GetInt32());
            Assert.IsFalse(System.Text.Json.JsonSerializer.Serialize(legacy).Contains("MonthEndMonthSelection"));
        }
        var changedByOlderHost = new FolderRewind.Models.ScheduleEntry { MonthEndMonthSelection = 0, MonthSelection = 2, DaySelection = 7 };
        Assert.IsFalse(changedByOlderHost.ShouldTriggerNow(date));
        Assert.IsTrue(changedByOlderHost.ShouldTriggerNow(date.AddDays(-21)));
    }

    [TestMethod]
    public void ImpossibleDatesNeverRunAndPreviewCannotOverflow()
    {
        var invalid = new AutomationScheduleCandidate(2, 31, 8, 0, default);
        Assert.IsFalse(invalid.IsValid);
        Assert.IsNull(invalid.CalculateNextRun(new DateTime(2027, 2, 1)));
        Assert.IsNull(new AutomationScheduleCandidate(0, 0, 8, 0, default).CalculateNextRun(DateTime.MaxValue));
    }

    [TestMethod]
    public void ScheduleTrigger_TakesPrecedenceOverInterval()
    {
        var utcNow = new DateTime(2026, 9, 2, 6, 30, 0, DateTimeKind.Utc);
        var localNow = new DateTime(2026, 9, 2, 14, 30, 0, DateTimeKind.Local);
        var entries = new[]
        {
            new AutomationScheduleCandidate(0, 0, 14, 30, utcNow.AddMinutes(-3))
        };

        var decision = AutomationSchedulePolicy.Evaluate(
            localNow,
            utcNow,
            scheduledMode: true,
            entries,
            intervalMode: true,
            intervalMinutes: 1,
            lastAutoBackupUtc: DateTime.MinValue);

        Assert.AreEqual(AutomationTriggerKind.Scheduled, decision.Kind);
        Assert.AreEqual(0, decision.ScheduleEntryIndex);
    }

    [TestMethod]
    public void ScheduleTrigger_IsDeduplicatedForTwoMinutes()
    {
        var utcNow = new DateTime(2026, 9, 2, 6, 30, 0, DateTimeKind.Utc);
        var localNow = new DateTime(2026, 9, 2, 14, 30, 0, DateTimeKind.Local);
        var entries = new[]
        {
            new AutomationScheduleCandidate(0, 0, 14, 30, utcNow.AddMinutes(-1))
        };

        var decision = AutomationSchedulePolicy.Evaluate(
            localNow,
            utcNow,
            scheduledMode: true,
            entries,
            intervalMode: false,
            intervalMinutes: 60,
            lastAutoBackupUtc: DateTime.MinValue);

        Assert.AreEqual(AutomationTriggerKind.None, decision.Kind);
    }

    [TestMethod]
    public void IntervalTrigger_ClampsMinimumAndWaitsUntilDue()
    {
        var utcNow = new DateTime(2026, 9, 2, 6, 30, 0, DateTimeKind.Utc);

        var notDue = AutomationSchedulePolicy.Evaluate(
            utcNow.ToLocalTime(),
            utcNow,
            scheduledMode: false,
            [],
            intervalMode: true,
            intervalMinutes: 0,
            lastAutoBackupUtc: utcNow.AddSeconds(-30));
        var due = AutomationSchedulePolicy.Evaluate(
            utcNow.ToLocalTime(),
            utcNow,
            scheduledMode: false,
            [],
            intervalMode: true,
            intervalMinutes: 0,
            lastAutoBackupUtc: utcNow.AddMinutes(-1));

        Assert.AreEqual(AutomationTriggerKind.None, notDue.Kind);
        Assert.AreEqual(AutomationTriggerKind.Interval, due.Kind);
        Assert.AreEqual(1, due.IntervalMinutes);
    }

    [TestMethod]
    public void ConditionTracker_TriggersOnlyOnLockedToUnlockedTransition()
    {
        var tracker = new AutomationConditionStateTracker();

        Assert.AreEqual(
            AutomationConditionTransition.None,
            tracker.Observe("config|folder|level.dat", AutomationConditionFileState.Locked));
        Assert.AreEqual(
            AutomationConditionTransition.None,
            tracker.Observe("config|folder|level.dat", AutomationConditionFileState.Locked));
        Assert.AreEqual(
            AutomationConditionTransition.BecameUnlocked,
            tracker.Observe("config|folder|level.dat", AutomationConditionFileState.Unlocked));
        Assert.AreEqual(
            AutomationConditionTransition.BecameLocked,
            tracker.Observe("config|folder|level.dat", AutomationConditionFileState.Locked));
    }

    [TestMethod]
    public void ConditionTracker_CleansInactiveKeys()
    {
        var tracker = new AutomationConditionStateTracker();
        tracker.Observe("active", AutomationConditionFileState.Missing);
        tracker.Observe("removed", AutomationConditionFileState.Locked);

        tracker.RetainOnly(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "active" });

        Assert.AreEqual(1, tracker.Count);
        Assert.AreEqual(
            AutomationConditionTransition.None,
            tracker.Observe("removed", AutomationConditionFileState.Unlocked));
    }
}
