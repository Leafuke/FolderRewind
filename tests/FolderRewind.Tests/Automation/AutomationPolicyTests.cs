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
