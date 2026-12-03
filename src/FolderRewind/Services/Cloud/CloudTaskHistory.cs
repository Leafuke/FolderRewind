using FolderRewind.History.Cloud;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FolderRewind.Services;

internal static class CloudTaskHistory
{
    internal static IEnumerable<HistoryCloudJob> ForProject(string id)
    {
        var paths = HistoryRepositoryPaths.ForConfigDirectory(ConfigService.ConfigDirectory, new(id));
        var path = Path.Combine(paths.LocalStateRoot, "cloud-jobs.json");
        if (!File.Exists(path)) return [];
        RcloneCredentialRefresh.RejectReparsePoints(path, ConfigService.ConfigDirectory);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > 16 * 1024 * 1024) throw new InvalidDataException(I18n.GetString("CloudTask_Unreadable"));
        return JsonSerializer.Deserialize(file, CloudJobJsonContext.Default.HistoryCloudJournalDocument)?.Jobs.ToArray() ?? [];
    }
    internal static IReadOnlyList<BackupTask> Read(IEnumerable<(string Id, string Name, BackupStorageMode Mode)> projects)
    {
        var tasks = new List<BackupTask>();
        foreach (var project in projects.Where(p => p.Mode == BackupStorageMode.VersionHistory))
        {
            foreach (var job in ForProject(project.Id))
            {
                var finished = job.Phase is CloudJobPhase.Succeeded or CloudJobPhase.Aborted || CloudSyncService.CanRetryTask(job);
                tasks.Add(new() { Kind = BackupTaskKind.Cloud, ConfigId = project.Id, JobId = job.JobId, OperationId = job.JobId,
                    FolderName = project.Name + " · " + I18n.GetString(job.MetadataOnly ? "CloudTask_Catalog" : job.IsHandoff ? "CloudTask_Handoff" : "CloudTask_Backup"),
                    StartedAt = job.CreatedUtc, Status = CloudSetupViewModel.JobPhase(job), Log = CloudSetupViewModel.JobExplanation(job) + "\n" + job.Target.RemoteRoot,
                    IsCompleted = finished, IsIndeterminate = !finished, IsSuccess = job.Phase == CloudJobPhase.Succeeded,
                    ErrorMessage = CloudCommandSecurity.Redact(job.Diagnostic) });
            }
        }
        foreach (var job in ManagedFolderCloudTransfer.Jobs())
            tasks.Add(new() { Kind = BackupTaskKind.Cloud, ConfigId = job.Request.ProjectId, FolderId = job.Request.SourceId,
                JobId = job.Id.ToString("N"), OperationId = job.Id.ToString("N"), StartedAt = job.Started,
                FolderName = I18n.GetString(job.Request.Upload ? "ManagedFolder_UploadTitle" : "ManagedFolder_DownloadTitle"),
                Status = job.State switch
                {
                    "canceled" => I18n.GetString("Common_Canceled"),
                    "failed" => I18n.GetString("Common_Failed"),
                    "running" => I18n.GetString("CloudTask_Interrupted"),
                    _ => job.Detail
                },
                IsCompleted = true, IsCanceled = job.State == "canceled",
                ErrorMessage = job.State == "failed" ? job.Detail : "",
                IsSuccess = job.State == "done", Log = CloudRemotePath.Append(job.Location.Root, job.Location.Directory) });
        return tasks;
    }
}
