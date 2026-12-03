using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

// Runs and task rows belong to the UI thread. Only filesystem and network work runs on a worker.
internal sealed class ManagedFolderTransferRun
{
    private static readonly Dictionary<Guid, ManagedFolderTransferRun> Active = new();
    private readonly CancellationTokenSource _cancel = new();
    internal ManagedFolderJob Job { get; }
    internal BackupTask Item { get; }

    private ManagedFolderTransferRun(ManagedFolderJob job)
    {
        Job = job;
        Item = CloudJobTaskRegistry.BeginAttempt(BackupService.ActiveTasks, job.Request.ProjectId, job.Id.ToString("N"),
            I18n.GetString(job.Request.Upload ? "ManagedFolder_UploadTitle" : "ManagedFolder_DownloadTitle"));
        Item.Status = I18n.GetString("ManagedFolder_Working");
        Item.CanCancelFolderTransfer = true;
    }

    internal static ManagedFolderTransferRun? Find(Guid id) => Active.GetValueOrDefault(id);
    internal static ManagedFolderTransferRun? Find(ManagedCloudFolderRequest request) =>
        Active.Values.FirstOrDefault(run => run.Job.Request == (request with { Job = null }));

    internal static ManagedFolderTransferRun Start(ManagedFolderJob job, ManagedFolderTarget target,
        ManagedFolderDownload? changes, FolderTransferOffer? offer)
    {
        if (Find(job.Request) is { } active) return active;
        var run = new ManagedFolderTransferRun(job);
        Active.Add(job.Id, run);
        TaskObserver.Observe(run.ExecuteAsync(target, changes, offer), nameof(ManagedFolderTransferRun));
        return run;
    }

    internal void Cancel()
    {
        if (!Item.CanCancelFolderTransfer) return;
        Item.CanCancelFolderTransfer = false;
        Item.Status = I18n.GetString("ManagedFolder_Canceling");
        _cancel.Cancel();
    }

    private async Task ExecuteAsync(ManagedFolderTarget target, ManagedFolderDownload? changes, FolderTransferOffer? offer)
    {
        var token = _cancel.Token;
        IProgress<int> progress = new Progress<int>(percent =>
        {
            if (Item.CanCancelFolderTransfer && ReferenceEquals(Find(Job.Id), this))
            {
                Item.IsIndeterminate = false;
                Item.Progress = percent;
            }
        });
        var previous = -1;
        void Report(long bytes, long total)
        {
            if (total <= 0) return;
            // The worker still verifies and publishes the result after transferring the last byte.
            var percent = (int)Math.Clamp(100d * bytes / total, 0, 99);
            if (percent == previous) return;
            previous = percent;
            progress.Report(percent);
        }

        try
        {
            ManagedFolderJob result;
            try
            {
                await Task.Run(async () =>
                {
                    ManagedFolderCloudTransfer.Record(Job);
                    await new ManagedFolderCloudTransfer(Job.Request).ExecuteAsync(Job, target, changes, offer, token, Report);
                });
                result = Job with { State = "done", Detail = I18n.GetString(Job.Request.Upload ? "ManagedFolder_Uploaded" : "ManagedFolder_Downloaded") };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                result = Job with { State = "canceled", Detail = I18n.GetString("Common_Canceled") };
            }
            catch (Exception error)
            {
                LogService.LogWarning(CloudCommandSecurity.Redact(error.ToString()), nameof(ManagedFolderTransferRun));
                result = Job with { State = "failed", Detail = error is OperationCanceledException
                    ? I18n.GetString("CloudFailure_Timeout") : CloudCommandSecurity.Redact(error.Message) };
            }

            Item.CanCancelFolderTransfer = false;
            await Task.Run(() => ManagedFolderCloudTransfer.Record(result));
            Item.IsSuccess = result.State == "done";
            Item.IsCanceled = result.State == "canceled";
            if (Item.IsSuccess) Item.Progress = 100;
            if (result.State == "failed") Item.ErrorMessage = result.Detail;
            Item.Status = result.State == "failed" ? I18n.GetString("Common_Failed") : result.Detail;
        }
        catch (Exception error)
        {
            Item.Status = I18n.GetString("Common_Failed");
            Item.ErrorMessage = CloudCommandSecurity.Redact(error.Message);
            LogService.LogWarning(Item.ErrorMessage, nameof(ManagedFolderTransferRun));
        }
        finally
        {
            Active.Remove(Job.Id);
            Item.CanCancelFolderTransfer = false;
            Item.IsIndeterminate = false;
            Item.IsCompleted = true;
            _cancel.Dispose();
        }
    }
}
