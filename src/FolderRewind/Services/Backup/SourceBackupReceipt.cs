using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record SourceBackupReceipt(string Outcome, string? OperationId, DateTimeOffset Finished, string? SourcePath = null)
{
    public DateTimeOffset? LastCompleteCopyUpdate { get; init; }
    public string? CopyDestination { get; init; }
    public string? CopySummary { get; init; }

    private static string ProjectDirectory(string project)
        => Path.Combine(ConfigService.ConfigDirectory, "local-state", "source-results",
            HistoryRepositoryPaths.EncodeConfigPathSegment(new HistoryConfigId(project)));

    private static string FilePath(string directory, Guid source) => Path.Combine(directory, source.ToString("N") + ".json");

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
            var path = FilePath(ProjectDirectory(project), Guid.Parse(source.Id));
            RequireLocalPath(path);
            await AtomicFileService.WriteAsync(path, (stream, token) =>
                JsonSerializer.SerializeAsync(stream, receipt, AppJsonContext.Default.SourceBackupReceipt, token)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LogService.LogWarning("Could not persist the last backup result: " + error.Message, "Backup"); }
    }

    private static async Task<SourceBackupReceipt?> ReadAsync(string path, CancellationToken token, bool optional = false)
    {
        try
        {
            RequireLocalPath(path);
            if (optional && !File.Exists(path)) return null;
            using var file = File.OpenRead(path);
            return file.Length <= 32 * 1024
                ? await JsonSerializer.DeserializeAsync(file, AppJsonContext.Default.SourceBackupReceipt, token).ConfigureAwait(false) : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException) { return null; }
    }

    private static async Task LoadAsync(string project, ManagedFolder source)
    {
        var sourceId = source.Id;
        if (source.LastResult is not null || !Guid.TryParse(sourceId, out var id)) return;
        var path = FilePath(ProjectDirectory(project), id);
        var result = await Task.Run(() => ReadAsync(path, default)).ConfigureAwait(false);
        if (result is not null)
            await UiDispatcherService.RunOnUiAsync(() => { if (source.Id == sourceId) source.LastResult ??= result; }).ConfigureAwait(false);
    }

    // One worker per visible project. An empty project has no receipt directory to probe per source.
    internal static Task LoadProjectAsync(BackupConfig project, CancellationToken token)
    {
        var projectId = project.Id;
        var pending = project.SourceFolders.Where(f => f.LastResult is null).Select(f => (Folder: f, Id: f.Id)).ToArray();
        if (pending.Length == 0) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            var directory = ProjectDirectory(projectId);
            RequireLocalPath(directory);
            if (!Directory.Exists(directory)) return;
            var batch = new List<(ManagedFolder Folder, string Id, SourceBackupReceipt Receipt)>(32);
            foreach (var source in pending)
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParse(source.Id, out var id)) continue;
                var path = FilePath(directory, id);
                try
                {
                    if (await ReadAsync(path, token, optional: true).ConfigureAwait(false) is { } receipt)
                        batch.Add((source.Folder, source.Id, receipt));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    LogService.LogWarning("Could not load a source backup result: " + error.Message, nameof(SourceBackupReceipt));
                }
                if (batch.Count == 32) await PublishAsync().ConfigureAwait(false);
            }
            if (batch.Count != 0) await PublishAsync().ConfigureAwait(false);

            Task PublishAsync() => UiDispatcherService.RunOnUiAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (project.Id != projectId) return;
                foreach (var (folder, id, receipt) in batch)
                    if (folder.Id == id) folder.LastResult ??= receipt;
                batch.Clear();
            });
        }, token);
    }
}

// UI-owned. Several synchronous selections only enqueue work for the final project.
internal sealed class SourceReceiptLoader
{
    private CancellationTokenSource? _active;

    internal void Select(BackupConfig? project)
    {
        _active?.Cancel();
        _active = null;
        if (project is not null)
            TaskObserver.Observe(LoadAsync(project, _active = new()), nameof(SourceReceiptLoader));
    }

    private async Task LoadAsync(BackupConfig project, CancellationTokenSource owner)
    {
        try
        {
            await Task.Yield();
            owner.Token.ThrowIfCancellationRequested();
            await SourceBackupReceipt.LoadProjectAsync(project, owner.Token);
        }
        finally
        {
            if (ReferenceEquals(_active, owner)) _active = null;
            owner.Dispose();
        }
    }
}
