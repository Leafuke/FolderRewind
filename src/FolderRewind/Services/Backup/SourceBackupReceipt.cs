using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record SourceBackupReceipt(string Outcome, string? OperationId, DateTimeOffset Finished, string? SourcePath = null)
{
    public DateTimeOffset? LastCompleteCopyUpdate { get; init; }
    public string? CopyDestination { get; init; }
    public string? CopySummary { get; init; }

    private static string FilePath(string project, string source)
        => Path.Combine(ConfigService.ConfigDirectory, "local-state", "source-results",
            HistoryRepositoryPaths.EncodeConfigPathSegment(new HistoryConfigId(project)), Guid.Parse(source).ToString("N") + ".json");

    private static void RequireLocalPath(string path)
    {
        if (DirectoryPathBoundary.FindRedirectedEntry(path, ConfigService.ConfigDirectory) is not null)
            throw new IOException("The source result path is redirected.");
    }

    internal static async Task RecordAsync(string project, ManagedFolder source, BackupTask? task, string outcome,
        string? copyDestination = null, DateTimeOffset? lastCompleteUtc = null, string? copySummary = null)
    {
        if (copyDestination is not null && lastCompleteUtc is null && source.LastResult is null)
            await LoadAsync(project, source).ConfigureAwait(false);
        var receipt = new SourceBackupReceipt(outcome, task?.OperationId ?? task?.TaskId, DateTimeOffset.UtcNow, outcome == "Missing" ? source.Path : null)
        {
            CopyDestination = copyDestination,
            LastCompleteCopyUpdate = lastCompleteUtc ?? (copyDestination is not null && string.Equals(copyDestination,
                source.LastResult?.CopyDestination, StringComparison.OrdinalIgnoreCase) ? source.LastResult?.LastCompleteCopyUpdate : null),
            CopySummary = copySummary
        };
        await UiDispatcherService.RunOnUiAsync(() =>
        {
            source.LastResult = receipt;
            source.StatusText = string.Empty;
        }).ConfigureAwait(false);
        try
        {
            var path = FilePath(project, source.Id);
            RequireLocalPath(path);
            await AtomicFileService.WriteAsync(path, (stream, token) =>
                JsonSerializer.SerializeAsync(stream, receipt, AppJsonContext.Default.SourceBackupReceipt, token)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LogService.LogWarning("Could not persist the last backup result: " + error.Message, "Backup"); }
    }

    internal static async Task LoadAsync(string project, ManagedFolder source)
    {
        if (source.LastResult is not null || !Guid.TryParse(source.Id, out _)) return;
        var path = FilePath(project, source.Id);
        try
        {
            var result = await Task.Run(async () =>
            {
                RequireLocalPath(path);
                using var file = File.OpenRead(path);
                return file.Length <= 32 * 1024 ? await JsonSerializer.DeserializeAsync(file, AppJsonContext.Default.SourceBackupReceipt) : null;
            }).ConfigureAwait(false);
            if (result is not null)
                await UiDispatcherService.RunOnUiAsync(() => source.LastResult ??= result).ConfigureAwait(false);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException) { }
    }
}
