using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class ProjectBackupRelocationService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions LedgerJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private sealed record CopiedFile(string RelativePath, long Size, string Hash);
    private sealed record MoveJournal(int FormatVersion, HistoryConfigId ConfigId, string OldRoot, string NewRoot, long CatalogRevision,
        LocalReplicaCatalog? Catalog, ImmutableArray<CopiedFile> VerifiedFiles, bool Complete = false);

    internal static async Task<string> MoveAsync(BackupConfig config, string selectedParent, CancellationToken token)
    {
        var identity = new HistoryConfigId(config.Id);
        var expected = NativeHistoryConfigLease.Signature(config);
        var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token);
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token);
        var configs = ConfigService.CurrentConfig.BackupConfigs;
        var live = configs.SingleOrDefault(item => identity.Matches(item.Id));
        if (live is null || NativeHistoryConfigLease.Signature(live) != expected)
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        ConfigMutationProtection.RequireWritable(live);
        var snapshot = ConfigSnapshotMapper.Copy(live);
        var directory = ConfigService.ConfigDirectory;
        return await Task.Run(async () =>
        {
            var oldRoot = Path.GetFullPath(snapshot.DestinationPath);
            var nextRoot = ProjectBackupRootReservation.PreviewPath(selectedParent, identity);
            if (SamePath(oldRoot, nextRoot)) return oldRoot;
            using var source = new DirectoryPathLease(oldRoot);
            ProjectBackupRootReservation.RequireRecordedOwnership(oldRoot, identity, directory);
            await using var mutation = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
            history.CloudJobs.RequireCleanupSafe();
            if (HistoryChainRewriteJournalStore.HasPending(history.Repository.Paths.LocalStateRoot))
                throw new IOException(I18n.GetString("BackupStorage_MovePendingHistory"));
            var path = JournalPath(directory, identity);
            var previous = Read(path);
            if (previous is { Complete: false } && (!SamePath(previous.OldRoot, oldRoot) || !SamePath(previous.NewRoot, nextRoot)))
                throw new IOException(I18n.GetString("BackupStorage_ResumeMove"));
            var error = BackupSetupCoordinator.ValidateSources(snapshot, snapshot.SourceFolders, [], nextRoot);
            if (error.Length > 0) throw new IOException(error);
            using var destination = ProjectBackupRootReservation.Reserve(selectedParent, identity);
            using (await ProjectArchiveStorage.Ownership.PinAsync(identity, [destination.Root], token).ConfigureAwait(false)) { }
            var load = await history.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false);
            if (load.Status != DeviceLocalStateStatus.Valid || load.Value is not { } catalog)
                throw new InvalidDataException("The local archive catalog is unavailable.");
            var journal = new MoveJournal(1, identity, oldRoot, destination.Root, catalog.CatalogRevision, null, []);
            destination.Record(directory);
            Save(path, journal);
            destination.Keep();
            var result = await CopyStorageAsync(history, snapshot, oldRoot, destination.Root, catalog, token).ConfigureAwait(false);
            journal = journal with { Catalog = result.Catalog, VerifiedFiles = result.Files };
            await VerifyFilesAsync(journal, directory, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Save(path, journal);

            // Once configuration commits, the archive catalog can finish from the durable decision.
            // Original bytes survive both boundaries, including a compensated or uncertain save.
            await UiDispatcherService.RunOnUiAsync(async () =>
            {
                if (!configs.Contains(live) || NativeHistoryConfigLease.Signature(live) != expected)
                    throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
                var replacement = ConfigSnapshotMapper.Copy(live);
                replacement.DestinationPath = destination.Root;
                replacement.ConfigRevision = Guid.NewGuid().ToString("N");
                await ConfigEditTransaction.ReplaceItemAsync(configs, live, replacement, () => ConfigService.SaveAsync(),
                    I18n.GetString("Common_Failed"));
            }).ConfigureAwait(false);
            await CompleteAsync(path, journal, history, directory, CancellationToken.None).ConfigureAwait(false);
            HistoryMaintenanceService.ConfigurationChanged(config.Id);
            return destination.Root;
        }, token);
    }

    internal static async Task RecoverAsync(BackupConfig config, HistoryRuntime history, CancellationToken token, bool insideOperation = false)
    {
        var directory = ConfigService.ConfigDirectory;
        var path = JournalPath(directory, history.ConfigId);
        if (Read(path) is not { Complete: false } journal || !SamePath(config.DestinationPath, journal.NewRoot)) return;
        await using var operation = insideOperation ? null : await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token);
        await using var mutation = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        journal = Read(path) ?? throw new InvalidDataException("The backup relocation record disappeared.");
        if (!journal.Complete) await CompleteAsync(path, journal, history, directory, token).ConfigureAwait(false);
    }

    private static async Task CompleteAsync(string path, MoveJournal journal, HistoryRuntime history, string directory, CancellationToken token)
    {
        if (journal.ConfigId != history.ConfigId || journal.Catalog is not { } catalog)
            throw new InvalidDataException("The configured backup root has no complete relocation decision.");
        await VerifyFilesAsync(journal, directory, token).ConfigureAwait(false);
        await history.LocalReplicaCatalogStore.SaveAsync(catalog, journal.CatalogRevision, token).ConfigureAwait(false);
        history.ChangeFeed.Publish(history.ConfigId, HistoryChangeKind.LocalStateChanged);
        Save(path, journal with { Complete = true });
    }

    private sealed record CopyResult(LocalReplicaCatalog Catalog, ImmutableArray<CopiedFile> Files);

    private static async Task<CopyResult> CopyStorageAsync(HistoryRuntime history, BackupConfig config, string oldRoot, string newRoot,
        LocalReplicaCatalog catalog, CancellationToken token)
    {
        var graph = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(r => r.RepresentationId);
        var archive = new SevenZipHistoryArchiveBackend(config);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ledgers = new Dictionary<string, ArtifactLedgerDocument>(StringComparer.OrdinalIgnoreCase);
        var nativeRoot = NativeArtifactStore.ForConfig(oldRoot, config.Id);
        var nativePrefix = Path.GetRelativePath(oldRoot, nativeRoot).Replace('\\', '/');
        var entries = new List<LocalReplicaCatalogEntry>();
        foreach (var entry in catalog.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Locator.Kind != LocalReplicaLocatorKind.ControlledAbsolutePath || !graph.TryGetValue(entry.RepresentationId, out var representation))
                throw new InvalidDataException("Backup relocation requires known, registered local archive paths.");
            var path = entry.Locator.AbsolutePath;
            var relative = Path.GetRelativePath(oldRoot, path).Replace('\\', '/');
            if (representation.Kind != RepresentationKind.PluginArtifact)
            {
                using var archiveParent = new DirectoryPathLease(Path.GetDirectoryName(path)!);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("An archive locator is a filesystem alias.");
                if (!HistoryMigrationBundleService.IsPortablePath(relative))
                    relative = $"migrated-archives/{entry.RepresentationId}/{entry.LocalReplicaId}/{Path.GetFileName(path)}";
                HistoryMigrationBundleService.ValidateRelativePath(relative);
                var verified = await archive.VerifyAsync(representation, path, token).ConfigureAwait(false);
                if (!verified.Success) throw new InvalidDataException(verified.Diagnostic);
                AddFile(relative, path);
            }
            else if (!HistoryRepositoryPaths.IsSafeRepositoryRelativePath(relative) || !DirectoryPathBoundary.Contains(oldRoot, path))
                throw new IOException("An Artifact locator is outside the project backup directory.");
            entries.Add(entry with { Locator = LocalReplicaLocator.ControlledAbsolute(Resolve(newRoot, relative)) });
        }
        foreach (var source in config.SourceFolders)
        {
            var metadata = BackupSetupCoordinator.GetStorageSlots(oldRoot, source).Last();
            if (!Directory.Exists(metadata)) continue;
            using var proof = await ProjectArchiveStorage.Ownership.PinAsync(history.ConfigId, [metadata], token, new SourceId(Guid.Parse(source.Id)),
                includeRegistrations: false).ConfigureAwait(false);
            AddTree(metadata, Path.GetRelativePath(oldRoot, metadata).Replace('\\', '/'));
        }

        var registered = catalog.Entries.Select(e => graph[e.RepresentationId]).DistinctBy(r => r.RepresentationId).ToArray();
        var native = registered.Where(NativePluginArtifactBackend.IsSupported).ToArray();
        var legacy = registered.Where(r => r.Kind == RepresentationKind.PluginArtifact && !NativePluginArtifactBackend.IsSupported(r)).ToArray();
        if (native.Length > 0)
        {
            var store = Plugins.V3.NativeArtifactHostService.Store(config, archive, deferGarbage: true);
            if (store.Pending().Count > 0 || store.HasPendingCollections)
                throw new IOException(I18n.GetString("BackupStorage_MovePendingHistory"));
            await AddLedgerAsync(nativeRoot, nativePrefix, native).ConfigureAwait(false);
        }
        if (legacy.Length > 0) await AddLedgerAsync(oldRoot, "", legacy).ConfigureAwait(false);

        foreach (var relative in directories.OrderBy(p => p.Length))
        {
            token.ThrowIfCancellationRequested();
            EnsureParent(newRoot, Resolve(newRoot, relative));
        }
        var verifiedFiles = ImmutableArray.CreateBuilder<CopiedFile>();
        foreach (var file in files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            using var fromParent = new DirectoryPathLease(Path.GetDirectoryName(file.Value)!);
            if ((File.GetAttributes(file.Value) & FileAttributes.ReparsePoint) != 0) throw new IOException("An archive locator is a filesystem alias.");
            var facts = await HistoryReplicaRecoveryService.ReadFileFactsAsync(file.Value, token).ConfigureAwait(false);
            var target = Resolve(newRoot, file.Key);
            await CopyFileAsync(newRoot, target, async (output, cancellation) =>
            {
                await using var input = File.OpenRead(file.Value);
                await input.CopyToAsync(output, cancellation).ConfigureAwait(false);
            }, facts, token).ConfigureAwait(false);
            verifiedFiles.Add(new(file.Key, facts.Size, facts.Hash));
        }
        foreach (var ledger in ledgers)
        {
            var content = JsonSerializer.SerializeToUtf8Bytes(ledger.Value, LedgerJson);
            var facts = (Size: (long)content.Length, Hash: HistoryMigrationBundleService.Hash(content));
            await CopyFileAsync(newRoot, Resolve(newRoot, ledger.Key), (output, cancellation) => output.WriteAsync(content, cancellation).AsTask(),
                facts, token).ConfigureAwait(false);
            verifiedFiles.Add(new(ledger.Key, facts.Size, facts.Hash));
        }
        foreach (var entry in entries)
            if (!Path.Exists(entry.Locator.AbsolutePath)) throw new IOException("An archive locator is absent from the copied closure.");
        return new(new(history.ConfigId, checked(catalog.CatalogRevision + 1), entries), verifiedFiles.ToImmutable());

        void AddFile(string relative, string path)
        {
            if (!files.TryAdd(relative, path) && !SamePath(files[relative], path))
                throw new IOException("Two backup entities have the same target path.");
        }

        void AddTree(string path, string relative)
        {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Backup relocation refuses linked entries inside an owned tree.");
            if ((attributes & FileAttributes.Directory) == 0) { AddFile(relative, path); return; }
            directories.Add(relative);
            foreach (var child in Directory.EnumerateFileSystemEntries(path)) AddTree(child, relative + "/" + Path.GetFileName(child));
        }

        async Task AddLedgerAsync(string root, string prefix, VersionRepresentation[] selection)
        {
            var ledgerPath = Path.Combine(root, ".folderrewind", "artifact-ledger.v2.json");
            if (!File.Exists(ledgerPath)) throw new FileNotFoundException("Registered Artifacts have no local ledger.", ledgerPath);
            var store = new FileArtifactLedgerStore(root);
            var ledger = await store.LoadAsync(token).ConfigureAwait(false);
            var ids = selection.Select(r => new ArtifactId(Guid.Parse(r.RepresentationSpecificMetadata["artifactRootId"])));
            var closure = ArtifactLedgerValidator.BuildClosure(ledger, ids).Reachable;
            var filtered = ledger with { Artifacts = ledger.Artifacts.Where(a => closure.Contains(a.ArtifactId)).ToArray() };
            if (filtered.Artifacts.Any(a => !history.ConfigId.Matches(a.ConfigId)))
                throw new InvalidDataException("A backup Artifact closure crosses project ownership.");
            await store.VerifyArtifactsAsync(filtered, closure, token).ConfigureAwait(false);
            if (prefix.Length > 0) prefix += "/";
            foreach (var node in filtered.Artifacts)
                AddTree(Resolve(root, node.ContentRelativePath), prefix + node.ContentRelativePath);
            ledgers.Add(prefix + ".folderrewind/artifact-ledger.v2.json", filtered);
        }
    }

    private static async Task CopyFileAsync(string root, string target, Func<Stream, CancellationToken, Task> write,
        (long Size, string Hash) facts, CancellationToken token)
    {
        EnsureParent(root, Path.GetDirectoryName(target)!);
        using var parent = new DirectoryPathLease(Path.GetDirectoryName(target)!);
        DirectoryPathBoundary.RequireUnlinkedPath(target, root);
        if (File.Exists(target))
        {
            if (await HistoryReplicaRecoveryService.ReadFileFactsAsync(target, token).ConfigureAwait(false) != facts)
                throw new IOException("Different bytes already occupy a backup relocation target.");
            return;
        }
        var staged = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        RestoreObjectIdentity? created = null;
        try
        {
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                created = WindowsRestoreFileSystem.Identity(output.SafeFileHandle);
                await write(output, token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            if (await HistoryReplicaRecoveryService.ReadFileFactsAsync(staged, token).ConfigureAwait(false) != facts)
                throw new IOException("Backup relocation bytes changed during the copy.");
            WindowsRestoreFileSystem.MoveOwnedNoReplace(staged, target, created);
        }
        finally
        {
            if (created is not null && WindowsRestoreFileSystem.TryIdentity(staged) == created)
                WindowsRestoreFileSystem.DeleteOwned(staged, created);
        }
    }

    private static async Task VerifyFilesAsync(MoveJournal journal, string directory, CancellationToken token)
    {
        ProjectBackupRootReservation.RequireRecordedOwnership(journal.NewRoot, journal.ConfigId, directory);
        foreach (var file in journal.VerifiedFiles)
        {
            token.ThrowIfCancellationRequested();
            var path = Resolve(journal.NewRoot, file.RelativePath);
            HistoryReplicaRecoveryService.RequireRegularPath(journal.NewRoot, path);
            if (await HistoryReplicaRecoveryService.ReadFileFactsAsync(path, token).ConfigureAwait(false) != (file.Size, file.Hash))
                throw new IOException("Backup relocation no longer matches the verified copy.");
        }
    }

    private static void EnsureParent(string root, string path)
    {
        using var ancestor = DirectoryPathLease.BindExistingAncestor(path);
        DirectoryPathBoundary.RequireUnlinkedPath(path, root);
        Directory.CreateDirectory(path);
        DirectoryPathBoundary.RequireUnlinkedPath(path, root);
    }

    private static string Resolve(string root, string relative) => HistoryReplicaRecoveryService.ResolveUnderRoot(root, relative);
    private static bool SamePath(string first, string second) => StringComparer.OrdinalIgnoreCase.Equals(
        FolderNameConflictService.NormalizeDestinationPath(first), FolderNameConflictService.NormalizeDestinationPath(second));
    private static string JournalPath(string directory, HistoryConfigId id)
        => Path.Combine(directory, "backup-roots", HistoryRepositoryPaths.EncodeConfigPathSegment(id), "relocation.json");
    private static MoveJournal? Read(string path)
    {
        if (!File.Exists(path)) return null;
        var result = JsonSerializer.Deserialize<MoveJournal>(ArtifactMetadataFile.ReadBytes(path, 64 * 1024 * 1024), Json);
        return result is { FormatVersion: 1 } && !result.VerifiedFiles.IsDefault ? result : throw new InvalidDataException("Invalid backup relocation record.");
    }
    private static void Save(string path, MoveJournal journal)
        => AtomicFileService.Write(path, stream => JsonSerializer.Serialize(stream, journal, Json));
}
