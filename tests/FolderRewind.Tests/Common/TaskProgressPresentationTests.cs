using FolderRewind.Models;
using FolderRewind.History.Retention;
using System.Text.Json;

namespace FolderRewind.Tests;

[TestClass]
public sealed class TaskProgressPresentationTests
{
    [TestMethod]
    public void CompletionStopsIndeterminatePresentationWithoutChangingTaskEvidenceAndRetryRestoresIt()
    {
        var task = new BackupTask { Progress = 37, ErrorMessage = "failure detail", Log = "retained log" };
        var states = new List<bool>();
        task.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BackupTask.IsProgressIndeterminate)) states.Add(task.IsProgressIndeterminate);
        };

        Assert.IsTrue(task.IsProgressIndeterminate);
        task.IsCompleted = true;
        Assert.IsFalse(task.IsProgressIndeterminate);
        Assert.IsTrue(task.IsIndeterminate, "Presentation must not rewrite the producer's progress mode.");
        Assert.AreEqual(37d, task.Progress);
        Assert.AreEqual("failure detail", task.ErrorMessage);
        Assert.AreEqual("retained log", task.Log);
        Assert.IsTrue(task.HasDetails);

        task.IsCompleted = false;
        Assert.IsTrue(task.IsProgressIndeterminate);
        CollectionAssert.AreEqual(new[] { false, true }, states);
    }

    [TestMethod]
    public void BothSourcePropertiesNotifyPresentationAndCompletedTasksCannotRestartAnimation()
    {
        var task = new BackupTask();
        var states = new List<bool>();
        task.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BackupTask.IsProgressIndeterminate)) states.Add(task.IsProgressIndeterminate);
        };

        task.IsIndeterminate = false;
        task.IsCompleted = true;
        task.IsIndeterminate = true;
        Assert.IsFalse(task.IsProgressIndeterminate, "A late progress-mode update must not animate a terminal task.");
        task.IsCompleted = false;
        task.IsCompleted = false;
        task.IsIndeterminate = true;

        CollectionAssert.AreEqual(new[] { false, false, false, true }, states);
    }

    [TestMethod]
    public void PendingMaintenanceDoesNotCountAsRunningAndActualStagesDo()
    {
        var task = new BackupTask { Kind = BackupTaskKind.Retention,
            MaintenanceState = History.Retention.HistoryMaintenanceState.WaitingForIdle };
        var tasks = new Services.BackupTaskCollection { task };
        Assert.AreEqual(0, tasks.RunningCount); Assert.IsFalse(task.IsProgressIndeterminate);
        task.MaintenanceState = History.Retention.HistoryMaintenanceState.Reclaiming;
        Assert.AreEqual(1, tasks.RunningCount); Assert.IsTrue(task.IsProgressIndeterminate);
        task.MaintenanceState = History.Retention.HistoryMaintenanceState.Paused;
        Assert.AreEqual(0, tasks.RunningCount); Assert.IsFalse(task.IsProgressIndeterminate);
    }

    [TestMethod]
    [DataRow(HistoryMaintenanceState.WaitingForIdle, false, false, true, true, false)]
    [DataRow(HistoryMaintenanceState.Reclaiming, false, true, false, true, false)]
    [DataRow(HistoryMaintenanceState.Paused, false, false, true, true, false)]
    [DataRow(HistoryMaintenanceState.Completed, true, false, false, false, false)]
    [DataRow(HistoryMaintenanceState.NeedsCompaction, true, false, false, false, true)]
    [DataRow(HistoryMaintenanceState.NeedsAttention, true, false, true, false, false)]
    public void MaintenanceCardPresentsOnlyApplicableProgressAndActions(HistoryMaintenanceState state,
        bool completed, bool progress, bool run, bool pause, bool manual)
    {
        var task = new BackupTask { Kind = BackupTaskKind.Retention, MaintenanceState = state, IsCompleted = completed };
        Assert.AreEqual(progress, task.ShowProgress);
        Assert.AreEqual(run, task.CanRunMaintenance);
        Assert.AreEqual(pause, task.CanPauseMaintenance);
        Assert.AreEqual(manual, task.NeedsManualCleanup);
        Assert.IsTrue(task.HasDetails);
    }

    [TestMethod]
    public void DeterminateProgressClearsAndNotifiesEvenIfCompletionPrecedesTheMaintenanceStageUpdate()
    {
        var task = new BackupTask { Kind = BackupTaskKind.Retention, MaintenanceState = HistoryMaintenanceState.Reclaiming,
            IsIndeterminate = false, Progress = 37 };
        Assert.IsTrue(task.ShowProgress);
        Assert.AreEqual("37%", task.ProgressText);
        var changed = new HashSet<string?>();
        task.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        task.IsCompleted = true;
        Assert.IsFalse(task.ShowProgress);
        Assert.AreEqual(string.Empty, task.ProgressText);
        Assert.IsTrue(changed.Contains(nameof(task.ShowProgress)) && changed.Contains(nameof(task.ProgressText)));
    }

    [TestMethod]
    public void PresentationPropertyDoesNotExpandSerializedTaskState()
    {
        var task = new BackupTask { IsCompleted = true };
        var serialized = JsonSerializer.SerializeToElement(task);
        Assert.IsFalse(serialized.TryGetProperty(nameof(BackupTask.IsProgressIndeterminate), out _));
        Assert.IsTrue(serialized.GetProperty(nameof(BackupTask.IsIndeterminate)).GetBoolean());
        Assert.IsTrue(serialized.GetProperty(nameof(BackupTask.IsCompleted)).GetBoolean());
    }
}
