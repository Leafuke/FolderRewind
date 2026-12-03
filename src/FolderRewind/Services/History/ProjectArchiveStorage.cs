using FolderRewind.History.Domain;
using FolderRewind.History.Application;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.History.Retention;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Models;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class ProjectArchiveStorage
{
    internal sealed record SourceHealth(string Project, string Source, string ArchiveSlot, string MetadataSlot,
        int? Versions, string? Conflict, bool OwnershipUnknown);
    internal static HistoryArchiveStorageOwnership Ownership { get; } = new(ReadProjectsAsync);

    internal static HistoryStorageProject Describe(BackupConfig config, string configDirectory)
    {
        var id = new HistoryConfigId(config.Id);
        var project = new HistoryStorageProject(id, config.Name, config.DestinationPath, HistoryRepositoryPaths.ForConfigDirectory(configDirectory, id),
            config.SourceFolders.Select(folder => new HistoryStorageSource(new SourceId(System.Guid.Parse(folder.Id)), folder.DisplayName, folder.Path)).ToArray(),
            config.Id, configDirectory);
        if (config.StorageMode != BackupStorageMode.FolderCopy || !Path.IsPathFullyQualified(config.DestinationPath)) return project;
        var slots = new List<string> { Path.Combine(config.DestinationPath, FolderCopySession.ControlDirectoryName) };
        foreach (var source in config.SourceFolders)
            if (BackupSetupCoordinator.TryGetCopySlot(source, out var slot)) slots.Add(Path.Combine(config.DestinationPath, slot));
        return project with { FolderCopySlots = slots };
    }

    internal static Task<bool> HasRetainedStorageAsync(BackupConfig config, string configDirectory, CancellationToken token)
    {
        var project = Describe(config, configDirectory);
        var slots = config.SourceFolders.Where(source => Path.IsPathFullyQualified(project.BackupRoot))
            .SelectMany(source => BackupSetupCoordinator.GetStorageSlots(project.BackupRoot, source)).ToArray();
        return Task.Run(async () =>
        {
            if (Directory.Exists(project.Repository.LocalStateRoot))
            {
                using var catalog = new LocalReplicaCatalogStore(project.Id, Path.Combine(project.Repository.LocalStateRoot, "replicas.json"));
                var observed = await catalog.LoadAsync(token).ConfigureAwait(false);
                if (observed.Status is DeviceLocalStateStatus.Corrupt or DeviceLocalStateStatus.Inaccessible
                    || observed.Value is { Entries.Length: > 0 }) return true;
            }
            if (!Path.IsPathFullyQualified(project.BackupRoot)) return false;
            ProjectBackupRootReservation.RequireRecordedOwnership(project.BackupRoot, project.Id, configDirectory);
            if (File.Exists(Path.Combine(project.BackupRoot, ".folderrewind", "artifact-ledger.v2.json"))) return true;
            return slots.Append(NativeArtifactStore.ForConfig(project.BackupRoot, project.StoredConfigId!))
                .Append(HistoryRewriteStoragePaths.ManagedRoot(project.BackupRoot, project.Id))
                .Any(path => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any());
        }, token);
    }

    internal static async Task<IReadOnlyList<SourceHealth>> InspectAsync(BackupConfig selected, CancellationToken token)
    {
        var projects = await MigrationBatchRecoveryService.CaptureAsync().ConfigureAwait(false);
        var directory = ConfigService.ConfigDirectory;
        var current = Describe(selected, directory);
        return await Task.Run(async () =>
        {
            var rows = new List<SourceHealth>();
            foreach (var candidate in projects)
            {
                if (candidate.StorageMode != BackupStorageMode.VersionHistory) continue;
                var project = Describe(candidate, directory);
                if (project.Id != current.Id && !SameStorageRoot(project.BackupRoot, current.BackupRoot)) continue;
                IReadOnlyList<SourceVersion>? versions = null;
                if (File.Exists(project.Repository.DescriptorPath))
                {
                    var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(candidate, token).ConfigureAwait(false);
                    versions = await runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false);
                }
                foreach (var source in candidate.SourceFolders)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Path.IsPathFullyQualified(candidate.DestinationPath)) continue;
                    var slots = BackupSetupCoordinator.GetStorageSlots(candidate.DestinationPath, source).ToArray();
                    var sourceId = new SourceId(System.Guid.Parse(source.Id));
                    var count = versions?.Count(version => version.SourceId == sourceId);
                    try
                    {
                        using var proof = await Ownership.PinAsync(project.Id, slots, token, sourceId, includeOwnRegistrations: false).ConfigureAwait(false);
                        rows.Add(new(candidate.Name, source.DisplayName, slots[0], slots[1], count, null, false));
                    }
                    catch (HistoryStorageConflictException error)
                    { rows.Add(new(candidate.Name, source.DisplayName, slots[0], slots[1], count, error.Conflict.Project.Name, error.Conflict.OwnershipUnknown)); }
                    catch (System.Exception error) when (error is IOException or System.UnauthorizedAccessException)
                    { rows.Add(new(candidate.Name, source.DisplayName, slots[0], slots[1], count, null, true)); }
                }
            }
            return rows;
        }, token).ConfigureAwait(false);
    }

    private static bool SameStorageRoot(string first, string second)
    {
        if (System.StringComparer.OrdinalIgnoreCase.Equals(FolderNameConflictService.NormalizeDestinationPath(first),
            FolderNameConflictService.NormalizeDestinationPath(second))) return true;
        if (!Directory.Exists(first) || !Directory.Exists(second)) return false;
        try
        {
            using var a = new Plugin.Runtime.IO.DirectoryPathLease(first);
            using var b = new Plugin.Runtime.IO.DirectoryPathLease(second);
            return a.Identity == b.Identity;
        }
        catch (System.Exception error) when (error is IOException or System.UnauthorizedAccessException) { return false; }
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
