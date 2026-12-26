#if MINECRAFT_COORDINATION_UI_ACCEPTANCE
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.KnotLink;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private static async Task<int> RunFolderCopyGameAsync(string root, BackupConfig config)
    {
        var folder = config.SourceFolders.Single();
        MinecraftInteropService.ConfigureGameFixtureEndpoint(Path.Combine(root, "interop-v3"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        await MinecraftInteropService.StartAsync(timeout.Token);
        try
        {
            while (MinecraftInteropService.GetFolderCopyBindingStatusKey(config.Id, folder.Id) != "FolderCopy_BindingReady")
                await Task.Delay(250, timeout.Token);
            const string probe = "folder-copy-acceptance-marker.txt";
            bool extended = File.Exists(Path.Combine(Path.GetDirectoryName(folder.Path)!, "extended.now"));
            if (extended) await File.WriteAllTextAsync(Path.Combine(folder.Path, probe), "stable fixture content", timeout.Token);
            var manual = await BackupService.BackupFolderAsync(config, folder, BackupInvocationOptions.ForManual());
            if (!manual.IsSuccessful || !manual.CopyChanged || manual.CreatedNewArchive) throw new IOException("Manual copy failed: " + BackupService.ActiveTasks.First(t => t.FolderId == folder.Id).ErrorMessage);
            var firstRun = folder.LastResult?.OperationId;
            await File.WriteAllTextAsync(Path.Combine(root, "manual.json"), JsonSerializer.Serialize(new { firstRun, manual }), timeout.Token);
            // The external game driver changes a real block entity between the two captures.
            while (!File.Exists(Path.Combine(root, "schedule.now"))) await Task.Delay(250, timeout.Token);
            config.Automation.IntervalMode = true;
            config.Automation.IntervalMinutes = 1;
            config.Automation.AutoBackupEnabled = true;
            config.Automation.LastAutoBackupUtc = DateTime.UtcNow.AddHours(-1);
            await AutomationService.StartAsync(TimeProvider.System, timeout.Token, runStartupBackups: false);
            while (folder.LastResult?.OperationId == firstRun || folder.LastResult is null) await Task.Delay(250, timeout.Token);
            if (folder.LastResult.Outcome != "Copied" || Directory.Exists(Path.Combine(ConfigService.ConfigDirectory, "history", config.Id)))
                throw new IOException("Scheduled copy failed: " + folder.LastResult.CopySummary);
            await File.WriteAllTextAsync(Path.Combine(root, "scheduled.json"), JsonSerializer.Serialize(folder.LastResult), timeout.Token);
            await AutomationService.StopAsync();
            if (extended)
            {
                config.Automation.AutoBackupEnabled = false;
                config.Filters.BackupWhitelist.Add(new PathFilterRule(probe, PathFilterTarget.File));
                config.Filters.BackupWhitelist.Add(new PathFilterRule("session.lock", PathFilterTarget.File));
                config.Filters.BackupFilterMode = BackupFilterMode.Whitelist;
                var unchanged = await BackupService.BackupFolderAsync(config, folder, BackupInvocationOptions.ForManual());
                if (!unchanged.IsSuccessful || unchanged.CopyChanged) throw new IOException("Filtered unchanged copy failed.");
                var unchangedRun = folder.LastResult!.OperationId;
                using (File.Open(Path.Combine(folder.Path, probe), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var denied = await BackupService.VerifyFolderCopyAsync(config, folder, timeout.Token);
                    var deniedTask = BackupService.ActiveTasks.First(t => t.FolderId == folder.Id);
                    if (denied.IsSuccessful || deniedTask.CopyLockedSourcePath != probe || !deniedTask.IsFolderCopyVerification)
                        throw new IOException("A real source sharing violation did not expose the exact retry action: " + deniedTask.ErrorMessage);
                }
                var lockedRun = folder.LastResult!.OperationId;
                var output = Path.Combine(config.DestinationPath, Path.GetFileName(folder.Path), probe);
                await File.WriteAllTextAsync(output, "edited target", timeout.Token);
                var detect = await BackupService.BackupFolderAsync(config, folder, BackupInvocationOptions.ForManual());
                var conflict = BackupService.ActiveTasks.First(t => t.FolderId == folder.Id).CopyConflicts.Single();
                if (detect.IsSuccessful || await File.ReadAllTextAsync(output, timeout.Token) != "edited target")
                    throw new IOException("External edit was not preserved.");
                var repaired = await BackupService.RestoreFolderCopyFileAsync(config, folder, conflict, timeout.Token);
                if (!repaired.IsSuccessful || !repaired.CopyChanged || await File.ReadAllTextAsync(output, timeout.Token) != "stable fixture content")
                    throw new IOException("Confirmed single-file recovery failed.");
                await File.WriteAllTextAsync(Path.Combine(root, "additional.json"), JsonSerializer.Serialize(new
                { unchangedRun, lockedRun, conflict.RelativePath, repaired.UpdatedCopyFiles }), timeout.Token);
            }
            return 0;
        }
        finally
        {
            await AutomationService.StopAsync();
            await MinecraftInteropService.StopAsync();
        }
    }
}
#endif
