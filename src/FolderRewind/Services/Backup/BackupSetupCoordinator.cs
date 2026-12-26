using FolderRewind.Models;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public sealed record BackupSetupCommitResult(IReadOnlyList<string> CreatedIds);

public static class BackupSetupCoordinator
{
    private static readonly SemaphoreSlim CommitGate = new(1, 1);

    internal static bool TryGetCopySlot(ManagedFolder source, out string name)
    {
        name = source.CopyFolderName ?? string.Empty;
        if (source.CopyFolderName is null && !BackupStoragePathService.TryResolveStorageFolderName(null, source.Path, out name))
            return false;
        return FolderCopySession.IsValidOutputName(name);
    }

    internal static string ValidateFreshCopySlots(BackupConfig project, IEnumerable<ManagedFolder> additions)
    {
        foreach (var folder in additions)
        {
            if (!TryGetCopySlot(folder, out var name)) return I18n.GetString("FolderCopy_InvalidSlot");
            var slot = Path.Combine(project.DestinationPath, name);
            try
            {
                if (File.Exists(slot) || Directory.Exists(slot) && Directory.EnumerateFileSystemEntries(slot).Any())
                    return I18n.Format("FolderCopy_SlotInUse", slot);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return I18n.Format("FolderCopy_TargetUnavailable", slot);
            }
        }
        return "";
    }

    // 发现更新保留原三方复核。本边界只提交全新项目，不修改既有规则。
    public static string ValidateNewProjects(IReadOnlyList<BackupConfig> projects)
        => ValidateNewProjects(projects, ConfigService.CurrentConfig.BackupConfigs);

    internal static Task<string> ValidateNewProjectsAsync(IReadOnlyList<BackupConfig> projects, CancellationToken token = default)
    {
        var pending = projects.Select(ConfigSnapshotMapper.Copy).ToArray();
        var existing = ConfigService.CurrentConfig.BackupConfigs.Select(ConfigSnapshotMapper.Copy).ToArray();
        return Task.Run(() => ValidateNewProjects(pending, existing), token);
    }

    private static string ValidateNewProjects(IReadOnlyList<BackupConfig> projects, IEnumerable<BackupConfig> existing)
    {
        var names = existing.Select(c => c.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = existing.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var destinations = existing.Where(c => c.StorageMode == BackupStorageMode.VersionHistory)
            .Select(c => FolderNameConflictService.NormalizeDestinationPath(c.DestinationPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var config in projects)
        {
            if (string.IsNullOrWhiteSpace(config.Name) || !names.Add(config.Name.Trim()) || !ids.Add(config.Id))
                return I18n.GetString("Setup_InvalidName");
            if (string.IsNullOrWhiteSpace(config.DestinationPath) || !Path.IsPathFullyQualified(config.DestinationPath))
                return I18n.GetString("Setup_InvalidDestination");
            if (!Enum.IsDefined(config.StorageMode)) return I18n.GetString("FolderCopy_InvalidMode");
            var copy = config.StorageMode == BackupStorageMode.FolderCopy;
            var root = config.DestinationPath;
            if (!copy && !destinations.Add(FolderNameConflictService.NormalizeDestinationPath(root)))
                return I18n.GetString("GameDiscovery_Draft_DuplicateDestination");
            if (config.SourceFolders.Count == 0) return I18n.GetString("Setup_NoSources");
            if (!FolderCopyProjectLayout.SourcesOutsideOtherCopies(config.Id, config.SourceFolders, existing.Concat(projects)))
                return I18n.GetString("Setup_PathOverlap");
            if (copy)
            {
                var layoutError = FolderCopyProjectLayout.Validate(config, existing.Concat(projects), initializing: true);
                if (layoutError.Length != 0) return layoutError;
            }
            var sourceError = ValidateSources(config, config.SourceFolders, [], root);
            if (sourceError.Length != 0) return sourceError;
        }
        return string.Empty;
    }

    internal static string ValidateSources(BackupConfig config, IEnumerable<ManagedFolder> sources, IEnumerable<ManagedFolder> retained,
        string? destination = null, ConfirmedHandoffSourceBinding? confirmedHandoff = null)
    {
        destination ??= config.DestinationPath;
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var storageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in retained)
        {
            if (Path.IsPathFullyQualified(source.Path)) roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Path)));
            if (config.StorageMode == BackupStorageMode.FolderCopy)
            {
                if (TryGetCopySlot(source, out var slot)) storageNames.Add(slot);
                continue;
            }
            if (BackupStoragePathService.TryResolveBackupStoragePaths(destination, source.DisplayName, source.Path,
                out var name, out _, out _)) storageNames.Add(name);
        }
        foreach (var source in sources)
        {
            if (!Path.IsPathFullyQualified(source.Path) || !Directory.Exists(source.Path) && confirmedHandoff?.IsSource(source) != true)
                return I18n.GetString("Setup_SourceUnavailable");
            if (BackupSourceRootSafetyPolicy.IsBroadRoot(source.Path) && source.SourceScope.Mode == BackupSourceScopeMode.All)
                return I18n.GetString("Setup_BroadRoot");
            if (!roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Path)))) return I18n.GetString("Setup_DuplicateSource");
            if (config.StorageMode == BackupStorageMode.FolderCopy)
            {
                if (!TryGetCopySlot(source, out var slot)) return I18n.GetString("FolderCopy_InvalidSlot");
                if (!storageNames.Add(slot)) return I18n.GetString("Setup_DuplicateSource");
                if (!BackupPathOverlapPolicy.Validate(source.Path, Path.Combine(destination, slot)).IsSafe) return I18n.GetString("Setup_PathOverlap");
                continue;
            }
            if (!BackupStoragePathService.TryResolveBackupStoragePaths(destination, source.DisplayName, source.Path,
                    out var storageName, out var archivePath, out var metadataPath)
                || !storageNames.Add(storageName)) return I18n.GetString("Setup_DuplicateSource");
            if (!BackupPathOverlapPolicy.Validate(source.Path, destination, archivePath, metadataPath).IsSafe)
                return I18n.GetString("Setup_PathOverlap");
        }
        return string.Empty;
    }

    internal static async Task AddSourcesAsync(BackupConfig config, string expectedSignature,
        IReadOnlyList<ManagedFolder> sources, CancellationToken token = default,
        Func<bool>? requireCurrent = null, DiscoveryOrigin? reviewedOrigin = null, RecipeCommit? recipe = null)
    {
        if (sources.Count == 0) return;
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token);
        void RequireCurrent()
        {
            if (!ConfigService.CurrentConfig.BackupConfigs.Contains(config) || NativeHistoryConfigLease.Signature(config) != expectedSignature
                || requireCurrent?.Invoke() == false)
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
            ConfigMutationProtection.RequireWritable(config);
        }
        RequireCurrent();
        var error = ValidateSources(config, sources, config.SourceFolders);
        if (error.Length != 0) throw new InvalidOperationException(error);
        if (!FolderCopyProjectLayout.SourcesOutsideOtherCopies(config.Id, sources, ConfigService.CurrentConfig.BackupConfigs))
            throw new InvalidOperationException(I18n.GetString("Setup_PathOverlap"));
        var draft = BackupConfigCloneService.CloneForRuntimeMutation(config, I18n.GetString("Common_Failed"));
        if (config.StorageMode == BackupStorageMode.FolderCopy)
            foreach (var source in sources)
                if (TryGetCopySlot(source, out var slot)) source.CopyFolderName = slot;
        foreach (var source in sources) draft.SourceFolders.Add(source);
        foreach (var source in sources)
        {
            var resolved = await PluginV3BackupSourceResolver.ResolveAsync(draft, source, token);
            if (resolved.IsBoundaryBlocked) throw new InvalidOperationException(string.Join("; ", resolved.Diagnostics.Select(d => d.Code)));
        }
        token.ThrowIfCancellationRequested();
        RequireCurrent();
        error = ValidateSources(config, sources, config.SourceFolders);
        if (error.Length != 0) throw new InvalidOperationException(error);
        if (config.StorageMode == BackupStorageMode.FolderCopy)
        {
            error = FolderCopyProjectLayout.Validate(draft, ConfigService.CurrentConfig.BackupConfigs);
            if (error.Length == 0) error = await Task.Run(() => ValidateFreshCopySlots(draft, sources), token);
            if (error.Length != 0) throw new InvalidOperationException(error);
        }
        using var storage = config.StorageMode == BackupStorageMode.FolderCopy ? null : await ProjectArchiveStorage.Ownership.PinAsync(
            new(config.Id), sources.SelectMany(source => GetStorageSlots(config.DestinationPath, source)).ToArray(), token, includeOwnRegistrations: false);
        var previousRevision = config.ConfigRevision;
        var previousOrigin = config.DiscoveryOrigin;
        var applying = false;
        await ConfigEditTransaction.ApplyAsync(() =>
        {
            RequireCurrent();
            applying = true;
            recipe?.Apply();
            foreach (var source in sources) config.SourceFolders.Add(source);
            if (reviewedOrigin != null) config.DiscoveryOrigin = reviewedOrigin;
            config.ConfigRevision = Guid.NewGuid().ToString("N");
        }, () =>
        {
            if (!applying) return;
            recipe?.Rollback();
            foreach (var source in sources) config.SourceFolders.Remove(source);
            if (reviewedOrigin != null) config.DiscoveryOrigin = previousOrigin;
            config.ConfigRevision = previousRevision;
        }, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
    }

    internal static async Task<BackupSetupCommitResult> CommitAsync(IReadOnlyList<BackupConfig> projects,
        IReadOnlyDictionary<string, string>? passwords = null, CancellationToken token = default, Func<bool>? requireCurrent = null,
        RecipeCommit? recipe = null)
    {
        await CommitGate.WaitAsync(token);
        var newCredentials = new List<string>();
        var roots = new List<(BackupConfig Config, string Parent, ProjectBackupRootReservation Reservation)>();
        var keepRoots = false;
        try
        {
            if (recipe != null) await recipe.ValidateAsync(token);
            var error = await ValidateNewProjectsAsync(projects, token);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            foreach (var config in projects)
            {
                var parent = config.DestinationPath;
                if (config.StorageMode == BackupStorageMode.VersionHistory)
                {
                    ProjectBackupRootReservation root;
                    try { root = await Task.Run(() => ProjectBackupRootReservation.Reserve(parent, new(config.Id)), token); }
                    catch (Exception storageError) when (storageError is IOException or UnauthorizedAccessException)
                    { throw new IOException(I18n.GetString("BackupStorage_OwnershipUnavailable"), storageError); }
                    roots.Add((config, parent, root));
                    config.DestinationPath = root.Root;
                }
                foreach (var source in config.SourceFolders)
                {
                    if (config.StorageMode == BackupStorageMode.FolderCopy && TryGetCopySlot(source, out var slot))
                        source.CopyFolderName = slot;
                    var resolved = await PluginV3BackupSourceResolver.ResolveAsync(config, source, token);
                    if (resolved.IsBoundaryBlocked) throw new InvalidOperationException(
                        string.Join("; ", resolved.Diagnostics.Select(d => d.Code)));
                }
                if (config.IsEncrypted)
                {
                    if (passwords is null || !passwords.TryGetValue(config.Id, out var password) || string.IsNullOrEmpty(password))
                        throw new InvalidOperationException(I18n.GetString("BackupService_MissingEncryptionPassword"));
                    newCredentials.Add(config.Id);
                    EncryptionService.StorePassword(config.Id, password);
                    if (!EncryptionService.VerifyPassword(config.Id, password)) throw new IOException(I18n.GetString("Common_Failed"));
                }
            }
            // 异步校验期间可能有其他入口写入，最终提交前再次检查。
            token.ThrowIfCancellationRequested();
            error = ValidateNewProjects(projects);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            var configDirectory = ConfigService.ConfigDirectory;
            foreach (var item in roots)
            {
                using var storage = await ProjectArchiveStorage.Ownership.PinAsync(new(item.Config.Id), [item.Reservation.Root], token);
                await Task.Run(() => item.Reservation.Record(configDirectory), token);
            }
            var configs = ConfigService.CurrentConfig.BackupConfigs;
            await ConfigEditTransaction.ApplyAsync(
                () =>
                {
                    if (requireCurrent?.Invoke() == false) throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
                    recipe?.Apply();
                    foreach (var config in projects) configs.Add(config);
                },
                () => { recipe?.Rollback(); foreach (var config in projects) configs.Remove(config); },
                () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
            newCredentials.Clear();
            keepRoots = true;
            return new(projects.Select(c => c.Id).ToArray());
        }
        catch (ConfigEditRollbackException)
        {
            // 持久化结果不确定时保留可能仍被已排队快照引用的密码。
            newCredentials.Clear();
            keepRoots = true;
            throw;
        }
        finally
        {
            foreach (var item in roots)
            {
                if (keepRoots) item.Reservation.Keep();
                else item.Config.DestinationPath = item.Parent;
                item.Reservation.Dispose();
            }
            foreach (var id in newCredentials) EncryptionService.RemovePassword(id);
            CommitGate.Release();
        }
    }

    internal static IEnumerable<string> GetStorageSlots(string destination, ManagedFolder source)
    {
        if (!BackupStoragePathService.TryResolveBackupStoragePaths(destination, source.DisplayName, source.Path, out _, out var archive, out var metadata))
            throw new IOException("The source has no safe backup storage slot.");
        yield return archive;
        yield return metadata;
    }
}
