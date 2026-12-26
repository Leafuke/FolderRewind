using System.Collections.Specialized;
using System.ComponentModel;
using FolderRewind.History.Application;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using static FolderRewind.PerformanceHost.Program;

namespace FolderRewind.PerformanceHost;

internal static partial class CaptureInputAcceptance
{
    private static async Task VerifySourcePolicyAsync(PluginId plugin)
    {
        var root = Path.Combine(Root, "policy");
        var config = new BackupConfig { Name = "policy", DestinationPath = Path.Combine(root, "archives") };
        config.Archive.Mode = BackupMode.Full;
        var selected = new ManagedFolder { DisplayName = "selected", Path = Directory.CreateDirectory(Path.Combine(root, "selected")).FullName };
        var other = new ManagedFolder { DisplayName = "other", Path = Path.Combine(root, "missing") };
        config.SourceFolders.Add(selected);
        config.SourceFolders.Add(other);
        await File.WriteAllTextAsync(Path.Combine(selected.Path, "test.txt"), "input");
        ConfigService.CurrentConfig.BackupConfigs.Add(config);
        Require((await ConfigService.SaveAsync()).Success, "Cannot save preflight fixture.");
        var tasks = new List<BackupTask>();
        var completions = 0;
        void OnAdded(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (args.NewItems is null) return;
            foreach (BackupTask task in args.NewItems)
            {
                if (task.ConfigId != config.Id || !task.IsSourceBackup) continue;
                tasks.Add(task);
                task.PropertyChanged += OnTaskChanged;
            }
        }
        void OnTaskChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(BackupTask.IsCompleted) && sender is BackupTask { IsCompleted: true }) completions++;
        }
        Task<BackupOperationResult> Run(ManagedFolder folder) =>
            BackupService.BackupFolderAsync(config, folder, BackupInvocationOptions.ForInternal());

        BackupService.ActiveTasks.CollectionChanged += OnAdded;
        try
        {
            other.BackupScopeOverride = new() { OwnerId = "missing.scope", ScopeId = "unavailable" };
            var blocked = await Run(selected);
            Require(blocked.Outcome == OperationOutcome.Blocked && tasks.Count == 0 && other.ExecutionStatus == SemanticStatus.Error,
                "An unavailable boundary on an unrequested source must block before opening any inputs.");
            other.BackupScopeOverride = null;
            var missing = await Run(other);
            Require(missing.Outcome == OperationOutcome.Failed && !missing.CreatedNewArchive && other.SourceMissing
                && tasks.Count == 1 && completions == 1 && !tasks[0].IsSuccess && tasks[0].FolderId == other.Id,
                "Missing input did not produce exactly one failed task and its missing-source receipt.");

            // A disabled provider permits whole raw Full captures, but not partial ones.
            Require((await PluginV3PackageService.SetEnabledAsync(plugin, false)).Success && !PluginV3RuntimeService.IsActive(plugin),
                "Cannot disable test provider.");
            config.Kind = new() { OwnerId = plugin.Value, KindId = "minecraft-bedrock-saves" };
            config.RequiredPluginId = plugin.Value;
            other.SourceScope.Mode = BackupSourceScopeMode.Include;
            other.SourceScope.IncludePatterns.Add("test.txt");
            Require((await ConfigService.SaveAsync()).Success, "Cannot persist provider fixture.");
            var partial = await Run(other);
            Require(partial.Outcome == OperationOutcome.Blocked && tasks.Count == 1 && completions == 1,
                "Selected partial raw capture must be blocked before starting a task.");
            var complete = await Run(selected);
            Require(complete.IsSuccessful && complete.CreatedNewArchive && complete.HasWarnings
                && tasks.Count == 2 && completions == 2 && tasks[1].FolderId == selected.Id,
                $"Unexpected whole raw capture: {complete.Outcome}, tasks={tasks.Count}, completed={completions}.");
            var versions = await NativeHistoryCoreGateway.GetRequiredRuntime(config.Id).Query.GetAllVersionsAsync();
            Require(versions.Count == 1 && versions[0].SourceId.Value == Guid.Parse(selected.Id), "Unexpected source version.");
            Results.Add(new { scenario = "source-policy", tasks = tasks.Count, completions, correct = true });
        }
        finally
        {
            BackupService.ActiveTasks.CollectionChanged -= OnAdded;
            foreach (var task in tasks) task.PropertyChanged -= OnTaskChanged;
        }
    }
}
