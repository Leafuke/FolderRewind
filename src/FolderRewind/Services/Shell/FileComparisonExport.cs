using FolderRewind.History.Application;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class FileComparisonExport
{
    internal static async Task SaveCopyAsync(string relativePath, string revision, Func<Stream, CancellationToken, Task> copy, CancellationToken token)
    {
        var directory = await MainWindowService.PickFolderPathAsync("HistoryFileComparisonExport");
        if (directory is null) return;
        token.ThrowIfCancellationRequested();
        var name = Path.GetFileNameWithoutExtension(relativePath) + "." + revision + Path.GetExtension(relativePath);
        var target = Path.Combine(directory, name);
        var roots = ConfigService.CurrentConfig.BackupConfigs.SelectMany(c => c.SourceFolders.Select(f => f.Path).Append(c.DestinationPath))
            .Where(p => !string.IsNullOrWhiteSpace(p)).Append(ConfigService.ConfigDirectory).ToArray();
        await Task.Run(async () =>
        {
            using var destination = new DirectoryPathLease(directory);
            try { HistoryVersionExportService.RequireDestination(target, roots); }
            catch (IOException ex) { throw new IOException(I18n.GetString("FileCompare_ExportDestination"), ex); }
            var staging = Path.Combine(directory, ".folderrewind-export-" + Guid.NewGuid().ToString("N"));
            var created = false;
            try
            {
                await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    created = true;
                    await copy(stream, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                File.Move(staging, target);
            }
            finally { if (created && File.Exists(staging)) File.Delete(staging); }
        }, token);
        if (!ShellPathService.TryRevealPathInExplorer(target, out var error)) throw new IOException(error);
    }
}
