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

    // 发现更新保留原三方复核。本边界只提交全新项目，不修改既有规则。
    public static string ValidateNewProjects(IReadOnlyList<BackupConfig> projects)
        => ValidateNewProjects(projects, destinationsAreParents: true);

    internal static string ValidateNewProjects(IReadOnlyList<BackupConfig> projects, bool destinationsAreParents)
    {
        var existing = ConfigService.CurrentConfig.BackupConfigs;
        var names = existing.Select(c => c.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = existing.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var destinations = existing.Select(c => FolderNameConflictService.NormalizeDestinationPath(c.DestinationPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var config in projects)
        {
            if (string.IsNullOrWhiteSpace(config.Name) || !names.Add(config.Name.Trim()) || !ids.Add(config.Id))
                return I18n.GetString("Setup_InvalidName");
            if (string.IsNullOrWhiteSpace(config.DestinationPath) || !Path.IsPathFullyQualified(config.DestinationPath))
                return I18n.GetString("Setup_InvalidDestination");
            var root = destinationsAreParents ? ProjectBackupRootReservation.PreviewPath(config.DestinationPath, new(config.Id)) : config.DestinationPath;
            if (!destinations.Add(FolderNameConflictService.NormalizeDestinationPath(root)))
                return I18n.GetString("Setup_InvalidDestination");
            if (config.SourceFolders.Count == 0) return I18n.GetString("Setup_NoSources");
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
            if (BackupStoragePathService.TryResolveBackupStoragePaths(destination, source.DisplayName, source.Path,
                out var name, out _, out _)) storageNames.Add(name);
        }
        foreach (var source in sources)
        {
            if (!Path.IsPathFullyQualified(source.Path) || !Directory.Exists(source.Path) && confirmedHandoff?.IsSource(source) != true)
                return I18n.GetString("Setup_SourceUnavailable");
            if (BackupSourceRootSafetyPolicy.IsBroadRoot(source.Path) && source.SourceScope.Mode == BackupSourceScopeMode.All)
                return I18n.GetString("Setup_BroadRoot");
            if (!roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Path)))
                || !BackupStoragePathService.TryResolveBackupStoragePaths(destination, source.DisplayName, source.Path,
                    out var storageName, out var archivePath, out var metadataPath)
                || !storageNames.Add(storageName)) return I18n.GetString("Setup_DuplicateSource");
            if (!BackupPathOverlapPolicy.Validate(source.Path, destination, archivePath, metadataPath).IsSafe)
                return I18n.GetString("Setup_PathOverlap");
        }
        return string.Empty;
    }

    internal static async Task AddSourcesAsync(BackupConfig config, string expectedSignature,
        IReadOnlyList<ManagedFolder> sources, CancellationToken token = default)
    {
        if (sources.Count == 0) return;
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token);
        void RequireCurrent()
        {
            if (!ConfigService.CurrentConfig.BackupConfigs.Contains(config) || NativeHistoryConfigLease.Signature(config) != expectedSignature)
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
            ConfigMutationProtection.RequireWritable(config);
        }
        RequireCurrent();
        var error = ValidateSources(config, sources, config.SourceFolders);
        if (error.Length != 0) throw new InvalidOperationException(error);
        var draft = BackupConfigCloneService.CloneForRuntimeMutation(config, I18n.GetString("Common_Failed"));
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
        var slots = sources.SelectMany(source => GetStorageSlots(config.DestinationPath, source)).ToArray();
        using var storage = await ProjectArchiveStorage.Ownership.PinAsync(new(config.Id), slots, token, includeOwnRegistrations: false);
        var previousRevision = config.ConfigRevision;
        await ConfigEditTransaction.ApplyAsync(() =>
        {
            foreach (var source in sources) config.SourceFolders.Add(source);
            config.ConfigRevision = Guid.NewGuid().ToString("N");
        }, () =>
        {
            foreach (var source in sources) config.SourceFolders.Remove(source);
            config.ConfigRevision = previousRevision;
        }, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
    }

    internal static async Task<BackupSetupCommitResult> CommitAsync(IReadOnlyList<BackupConfig> projects,
        IReadOnlyDictionary<string, string>? passwords = null, CancellationToken token = default)
    {
        await CommitGate.WaitAsync(token);
        var newCredentials = new List<string>();
        var roots = new List<(BackupConfig Config, string Parent, ProjectBackupRootReservation Reservation)>();
        var keepRoots = false;
        try
        {
            var error = ValidateNewProjects(projects);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            foreach (var config in projects)
            {
                var parent = config.DestinationPath;
                ProjectBackupRootReservation root;
                try { root = await Task.Run(() => ProjectBackupRootReservation.Reserve(parent, new(config.Id)), token); }
                catch (Exception storageError) when (storageError is IOException or UnauthorizedAccessException)
                { throw new IOException(I18n.GetString("BackupStorage_OwnershipUnavailable"), storageError); }
                roots.Add((config, parent, root));
                config.DestinationPath = root.Root;
                foreach (var source in config.SourceFolders)
                {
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
            error = ValidateNewProjects(projects, destinationsAreParents: false);
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            var configDirectory = ConfigService.ConfigDirectory;
            foreach (var item in roots)
            {
                using var storage = await ProjectArchiveStorage.Ownership.PinAsync(new(item.Config.Id), [item.Reservation.Root], token);
                await Task.Run(() => item.Reservation.Record(configDirectory), token);
            }
            var configs = ConfigService.CurrentConfig.BackupConfigs;
            await ConfigEditTransaction.ApplyAsync(
                () => { foreach (var config in projects) configs.Add(config); },
                () => { foreach (var config in projects) configs.Remove(config); },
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
