using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class ProjectArchiveStorage
{
    internal static HistoryArchiveStorageOwnership Ownership { get; } = new(ReadProjectsAsync);

    internal static HistoryStorageProject Describe(BackupConfig config, string configDirectory)
    {
        var id = new HistoryConfigId(config.Id);
        return new(id, config.Name, config.DestinationPath, HistoryRepositoryPaths.ForConfigDirectory(configDirectory, id),
            config.SourceFolders.Select(folder => new HistoryStorageSource(new SourceId(System.Guid.Parse(folder.Id)), folder.DisplayName, folder.Path)).ToArray(), config.Id);
    }

    private static async Task<IReadOnlyList<HistoryStorageProject>> ReadProjectsAsync(CancellationToken token)
    {
        var configDirectory = ConfigService.ConfigDirectory;
        var configured = await UiDispatcherService.RunOnUiAsync(() => Task.FromResult(ConfigService.CurrentConfig.BackupConfigs
            .Select(config => Describe(config, configDirectory)).ToArray())).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var historyRoot = Path.Combine(configDirectory, "history");
            if (!Directory.Exists(historyRoot)) return configured;
            var projects = configured.ToList();
            foreach (var directory in Directory.EnumerateDirectories(historyRoot))
            {
                token.ThrowIfCancellationRequested();
                if (configured.Any(project => project.Repository.RepositoryRoot.Equals(directory, System.StringComparison.OrdinalIgnoreCase))) continue;
                var paths = new HistoryRepositoryPaths(directory);
                if (!File.Exists(paths.DescriptorPath)) continue;
                var descriptor = HistoryRepositoryDescriptor.Parse(File.ReadAllBytes(paths.DescriptorPath));
                if (Path.GetFileName(directory) != HistoryRepositoryPaths.EncodeConfigPathSegment(descriptor.ConfigId)) continue;
                // Detached projects retain their on-disk Catalog and may still own ordinary files.
                projects.Add(new(descriptor.ConfigId, descriptor.ConfigId.Value, "", paths, []));
            }
            return projects.ToArray();
        }, token).ConfigureAwait(false);
    }
}
