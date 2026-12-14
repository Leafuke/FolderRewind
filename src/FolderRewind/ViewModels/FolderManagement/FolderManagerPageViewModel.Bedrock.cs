using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class FolderManagerPageViewModel
{
    private CancellationTokenSource? _bedrockMetadataLoad;

    private static bool IsBedrockProject(BackupConfig project)
        => project.Kind.OwnerId == "com.folderrewind.minerewind" && project.Kind.KindId == "minecraft-bedrock-saves";

    private void CancelBedrockFolderMetadata()
    {
        _bedrockMetadataLoad?.Cancel();
        _bedrockMetadataLoad?.Dispose();
        _bedrockMetadataLoad = null;
    }

    private void RefreshBedrockFolderMetadata()
    {
        CancelBedrockFolderMetadata();
        if (!_isActive || CurrentConfig is not { } project || !IsBedrockProject(project) || !PluginService.IsPluginSystemEnabled()) return;
        _bedrockMetadataLoad = new CancellationTokenSource();
        TaskObserver.Observe(LoadBedrockFolderMetadataAsync(project, _bedrockMetadataLoad.Token), nameof(FolderManagerPageViewModel));
    }

    private async Task LoadBedrockFolderMetadataAsync(BackupConfig project, CancellationToken token)
    {
        try
        {
            var config = PluginV3ModelMapper.ToSnapshot(project);
            var folders = project.SourceFolders.ToArray();
            var snapshots = config.Folders;
            var metadata = await Task.Run(async () =>
            {
                using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IFolderMetadataCapability>(
                    new PluginId(config.Kind.OwnerId.Value), capability => capability.Kind == config.Kind, token);
                var entries = new (string? Name, string? Cover)[snapshots.Count];
                if (lease is null) return entries;
                for (var index = 0; index < snapshots.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var source = snapshots[index];
                    var result = await lease.Capability.ReadAsync(new FolderMetadataRequest(config, source), lease.Context);
                    var name = result.Fields.FirstOrDefault(field => field.Key == "bedrock-world-name")?.Value.Default;
                    var cover = result.Fields.FirstOrDefault(field => field.Key == "bedrock-world-cover")?.Value.Default;
                    entries[index] = (name, cover is "world_icon.jpeg" && Path.IsPathFullyQualified(source.Path)
                        ? Path.Combine(source.Path, cover)
                        : null);
                }
                return entries;
            }, token);

            await _descriptionSave.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(project, CurrentConfig) || !Configs.Contains(project)) return;
                var currentFolders = project.SourceFolders.ToHashSet();
                var defaults = new List<(ManagedFolder Folder, string Name)>();
                for (var index = 0; index < folders.Length; index++)
                {
                    var folder = folders[index];
                    if (!currentFolders.Contains(folder) || folder.Path != snapshots[index].Path) continue;
                    var (name, cover) = metadata[index];
                    folder.DiscoveredCoverImagePath = cover;
                    if (!folder.HasInitializedDescription && string.IsNullOrEmpty(folder.Description) && !string.IsNullOrWhiteSpace(name))
                        defaults.Add((folder, name));
                }
                if (defaults.Count == 0) return;
                await ConfigEditTransaction.ApplyAsync(
                    () => SetDefaults(defaults, initialize: true),
                    () => SetDefaults(defaults, initialize: false),
                    () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
            }
            finally
            {
                _descriptionSave.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static void SetDefaults(List<(ManagedFolder Folder, string Name)> defaults, bool initialize)
    {
        foreach (var (folder, name) in defaults)
        {
            folder.Description = initialize ? name : string.Empty;
            folder.HasInitializedDescription = initialize;
        }
    }
}
