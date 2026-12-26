#if MINECRAFT_COORDINATION_UI_ACCEPTANCE
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Hotkeys;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private static async Task<int> RunInteropHotkeyAsync(BackupConfig config, string root, CancellationToken token)
    {
        var command = new PluginCommandId(new("com.folderrewind.minerewind"), "hotbackup.active-world");
        var hotkeyId = $"plugin.{command.PluginId.Value}.{command.CommandId}";
        var definition = HotkeyManager.GetDefinitionsSnapshot().Single(d => d.Id == hotkeyId);
        if (definition.Scope != HotkeyScope.GlobalHotkey || HotkeyManager.GetEffectiveGestureString(hotkeyId) != "Alt+Ctrl+S")
            throw new IOException("The default MineRewind global backup shortcut is not registered.");

        var folder = config.SourceFolders.Single();
        var copy = config.StorageMode == BackupStorageMode.FolderCopy;
        var baseline = await BackupService.BackupFolderAsync(config, folder, BackupInvocationOptions.ForManual());
        if (!baseline.IsSuccessful || (copy ? !baseline.CopyChanged : !baseline.CreatedNewArchive))
            throw new IOException("The cold hotkey baseline failed: " + BackupService.ActiveTasks.FirstOrDefault(t => t.FolderId == folder.Id)?.ErrorMessage);
        await WriteAsync("hotkey-ready.json", await ObserveHistoryAsync());

        var request = Path.Combine(root, "hotkey-command");
        while (!File.Exists(Path.Combine(root, "interop.done")))
        {
            if (!File.Exists(request))
            {
                await Task.Delay(50, token);
                continue;
            }

            var trigger = (await File.ReadAllTextAsync(request, token)).Trim();
            File.Delete(request);
            var previousTask = BackupService.ActiveTasks.FirstOrDefault(t => t.FolderId == folder.Id);
            var previousLog = LogService.GetEntriesSnapshot().LastOrDefault()?.Sequence ?? 0;
            string? directOutcome = null;
            switch (trigger)
            {
                case "prefer":
                    if (copy) throw new InvalidDataException("FolderCopy always requires coordination proof.");
                    config.ConsistencyIntent = PersistedConsistencyIntent.Prefer;
                    goto case "global";
                case "global":
                    await HotkeyManager.InvokeAsync(hotkeyId, HotkeyTrigger.GlobalHotkey);
                    break;
                case "cancel-copy" when copy:
                    await CancelPendingCopyAsync();
                    break;
                case "direct":
                    directOutcome = (await PluginV3CommandService.ExecuteAsync(command, new Dictionary<string, JsonElement>(), token)).Outcome.ToString();
                    break;
                default:
                    throw new InvalidDataException("Unknown hotkey fixture command.");
            }

            var task = BackupService.ActiveTasks.FirstOrDefault(t => t.FolderId == folder.Id);
            await WriteAsync("hotkey-result.json", new
            {
                DirectOutcome = directOutcome,
                Task = task is not null && task != previousTask
                    ? new { task.OperationId, task.IsSuccess, task.IsCompleted, task.ErrorMessage }
                    : null,
                Receipt = folder.LastResult,
                History = await ObserveHistoryAsync(),
                Events = LogService.GetEntriesSnapshot().Where(e => e.Sequence > previousLog
                    && e.Message is { } message && (message.StartsWith("event=operation.", StringComparison.Ordinal)
                        || message.StartsWith("event=minecraft.", StringComparison.Ordinal))).Select(e => e.Message).ToArray()
            });
        }

        return 0;

        async Task CancelPendingCopyAsync()
        {
            var capture = HotkeyManager.InvokeAsync(hotkeyId, HotkeyTrigger.GlobalHotkey);
            var requestPath = Path.Combine(root, "hotkey-cancel");
            while (!capture.IsCompleted && !File.Exists(requestPath)) await Task.Delay(25, token);
            if (capture.IsCompleted) throw new IOException("FolderCopy completed before the cancellation request.");
            var operationId = (await File.ReadAllTextAsync(requestPath, token)).Trim();
            File.Delete(requestPath);
            var run = BackupService.UserBackupRuns.Single(t => t.OperationId == operationId && t.CanCancelBackupRun);
            BackupService.RequestUserBackupCancellation(run);
            await capture;
        }

        async Task<object?> ObserveHistoryAsync()
        {
            if (copy) return null;
            var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token);
            var workspace = (await history.WorkspaceStore.LoadAsync(token)).Value;
            var active = workspace?.GetSourceState(new SourceId(Guid.Parse(folder.Id)));
            var current = active?.BaseVersionId;
            return new
            {
                Versions = (await history.Query.GetAllVersionsAsync(token)).Count,
                BranchUpdates = (await history.Query.GetAllBranchUpdatesAsync(token)).Count,
                SafetySnapshots = (await history.Query.GetSafetySnapshotsAsync(token)).Count,
                Branch = active?.ActiveBranchId?.Value.ToString("D"),
                Version = current?.Value.ToString("D"),
                Relation = active?.Relation.ToString(),
                Representations = current is { } id
                    ? (await history.Query.GetRepresentationsAsync(id, token)).Select(r => r.Kind.ToString()).ToArray()
                    : []
            };
        }

        async Task WriteAsync(string relative, object? value)
        {
            var path = Path.Combine(root, relative);
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(value), token);
            File.Move(temp, path, overwrite: true);
        }
    }
}
#endif
