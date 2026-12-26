using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Storage;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Retention;

public sealed record HistoryRewriteRetiredFile(string Path, long Size, string StorageSha256,
    ImmutableArray<RepresentationId> Representations);
public sealed record HistoryRewriteMapping(RepresentationId PreviousId, VersionRepresentation Replacement, string Path, int DeltaDepth,
    bool StorageRelocationOnly = false);
public sealed record HistoryRewriteFileWitness(string Path, long Size, string StorageSha256);
public sealed record HistoryChainRewriteJournal(HistoryTransactionId OperationId, PackId? PackId,
    bool StateApplied, bool Complete, ImmutableArray<HistoryRewriteRetiredFile> RetiredFiles,
    ImmutableArray<HistoryRewriteMapping> Mappings,
    ImmutableArray<HistoryRewriteFileWitness> VerifiedFiles = default,
    string? BackupRoot = null,
    Plugin.Runtime.IO.DirectoryObjectIdentity? BackupRootIdentity = null)
{
    public ImmutableArray<HistoryNativeRetentionWitness> NativeWitnesses { get; init; } = [];
}

public sealed class HistoryChainRewriteJournalStore(HistoryRuntime history, Action<string>? checkpoint = null, string? backupRoot = null)
{
    internal const string WitnessProtected = "The selected archive is required by pending history reclamation.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private string Root => Path.Combine(history.Repository.Paths.LocalStateRoot, "chain-rewrites");
    public string? BackupRoot { get; } = backupRoot is null ? null : HistoryRewriteStoragePaths.NormalizeBackupRoot(backupRoot);
    internal bool WitnessVerificationFailed { get; private set; }
    internal bool SharedStorageProtected { get; private set; }
    public string WorkRoot(HistoryTransactionId id) => WorkRootAt(id, BackupRoot);
    public string PayloadRoot(HistoryTransactionId id) => PayloadRootAt(id, BackupRoot);
    private string WorkRootAt(HistoryTransactionId id, string? destination) => destination is null
        ? Path.Combine(history.Repository.Paths.TransactionsRoot, "rewrite-" + id)
        : Path.Combine(HistoryRewriteStoragePaths.OperationRoot(destination, history.ConfigId, id), "work");
    private string PayloadRootAt(HistoryTransactionId id, string? destination) => destination is null
        ? Path.Combine(history.Repository.Paths.RepositoryRoot, "payloads", "rewrite-" + id)
        : Path.Combine(HistoryRewriteStoragePaths.OperationRoot(destination, history.ConfigId, id), "payloads");
    private string PathFor(HistoryTransactionId id) => Path.Combine(Root, id + ".json");
    public void Save(HistoryChainRewriteJournal journal)
        => AtomicFileService.Write(PathFor(journal.OperationId), stream => JsonSerializer.Serialize(stream,
            journal with { VerifiedFiles = journal.VerifiedFiles.IsDefault ? [] : journal.VerifiedFiles,
                NativeWitnesses = journal.NativeWitnesses.IsDefault ? [] : journal.NativeWitnesses }, Json));

    public static void RequireRecovered(string localStateRoot)
    {
        var root = Path.Combine(localStateRoot, "chain-rewrites");
        if (!Directory.Exists(root)) return;
        foreach (var path in Directory.EnumerateFiles(root, "*.json"))
        {
            var journal = Read(path);
            if (journal.PackId is not null && !journal.StateApplied && !journal.Complete)
                throw new InvalidOperationException("An interrupted backup chain rewrite requires recovery.");
        }
    }

    internal static bool HasPending(string localStateRoot, HistoryTransactionId? exceptOperation = null)
    {
        var root = Path.Combine(localStateRoot, "chain-rewrites");
        return Directory.Exists(root) && Directory.EnumerateFiles(root, "*.json")
            .Select(Read).Any(journal => !journal.Complete && journal.OperationId != exceptOperation);
    }
    internal static HashSet<RepresentationId> PendingRetiredRepresentations(string localStateRoot)
    {
        var root = Path.Combine(localStateRoot, "chain-rewrites");
        return !Directory.Exists(root) ? [] : Directory.EnumerateFiles(root, "*.json").Select(Read)
            .Where(j => !j.Complete && j.StateApplied).SelectMany(j => j.RetiredFiles)
            .SelectMany(f => f.Representations).ToHashSet();
    }

    internal static HashSet<string> ProtectedWitnessPaths(string localStateRoot, HistoryTransactionId? exceptOperation = null)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = Path.Combine(localStateRoot, "chain-rewrites");
        if (!Directory.Exists(root)) return paths;
        foreach (var journal in Directory.EnumerateFiles(root, "*.json").Select(Read))
        {
            if (journal.Complete || journal.PackId is null || journal.OperationId == exceptOperation || journal.VerifiedFiles.IsDefault)
                continue;
            foreach (var witness in journal.VerifiedFiles)
            {
                if (!Path.IsPathFullyQualified(witness.Path)) throw new InvalidDataException("An archive witness requires an absolute path.");
                paths.Add(Path.GetFullPath(witness.Path));
            }
        }
        return paths;
    }

    internal static IEnumerable<Plugin.Abstractions.ArtifactId> ProtectedNativeRoots(string localStateRoot)
    {
        var root = Path.Combine(localStateRoot, "chain-rewrites");
        if (!Directory.Exists(root)) yield break;
        foreach (var journal in Directory.EnumerateFiles(root, "*.json").Select(Read))
            if (!journal.Complete && journal.PackId is not null && !journal.NativeWitnesses.IsDefault)
                foreach (var witness in journal.NativeWitnesses)
                    yield return new(witness.ArtifactRoot);
    }

    internal static IEnumerable<string> ActiveStoragePaths(string localStateRoot)
    {
        var root = Path.Combine(localStateRoot, "chain-rewrites");
        if (!Directory.Exists(root)) yield break;
        foreach (var journal in Directory.EnumerateFiles(root, "*.json").Select(Read).Where(j => !j.Complete))
        {
            foreach (var file in journal.RetiredFiles) yield return file.Path;
            foreach (var mapping in journal.Mappings) yield return mapping.Path;
            foreach (var witness in journal.VerifiedFiles.IsDefault ? [] : journal.VerifiedFiles) yield return witness.Path;
        }
    }

    internal static IEnumerable<RepresentationId> ProtectedRepresentations(string localStateRoot, LocalReplicaCatalog? catalog)
    {
        if (catalog is null) return [];
        var paths = ProtectedWitnessPaths(localStateRoot);
        return catalog.Entries.Where(e => e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath && paths.Contains(e.Locator.AbsolutePath))
            .Select(e => e.RepresentationId).ToArray();
    }

    internal static void RequireUnprotected(string localStateRoot, IEnumerable<LocalReplicaCatalogEntry> entries,
        HistoryTransactionId? exceptOperation = null)
    {
        var paths = ProtectedWitnessPaths(localStateRoot, exceptOperation);
        if (entries.Any(e => e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath && paths.Contains(e.Locator.AbsolutePath)))
            throw new InvalidOperationException(WitnessProtected);
    }

    public Task<bool> RecoverAsync(CancellationToken token = default, bool insideMutationGate = false, bool reclaim = true)
        => RecoverAsync(token, insideMutationGate, reclaim, null);

    internal sealed class MaintenanceRecovery(IReadOnlySet<string> deferredGroups)
    {
        internal IReadOnlySet<string> DeferredSources { get; } = deferredGroups.SelectMany(g => g.Split(',')).ToHashSet();
        internal Dictionary<SourceId, HistoryCleanupIssue> Blocked { get; } = [];
        internal bool MoreWork { get; set; }
    }

    internal async Task<MaintenanceRecovery> RecoverMaintenanceAsync(IReadOnlySet<string> deferredGroups, CancellationToken token)
    {
        var result = new MaintenanceRecovery(deferredGroups);
        await RecoverAsync(token, false, true, result).ConfigureAwait(false);
        return result;
    }

    private async Task<bool> RecoverAsync(CancellationToken token, bool insideMutationGate, bool reclaim, MaintenanceRecovery? maintenance)
    {
        WitnessVerificationFailed = false;
        SharedStorageProtected = false;
        if (!Directory.Exists(Root)) return true;
        var complete = true;
        Dictionary<RepresentationId, SourceId>? owners = null;
        foreach (var path in Directory.EnumerateFiles(Root, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            var journal = Read(path);
            if (journal.Complete) continue;
            var sources = new HashSet<SourceId>();
            if (maintenance != null && journal.StateApplied && journal.PackId is { } pack
                && File.Exists(history.Repository.Paths.GetPackPath(pack)) && !journal.RetiredFiles.IsEmpty)
            {
                if (owners == null)
                {
                    var versions = (await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false)).ToDictionary(v => v.VersionId);
                    owners = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false))
                        .ToDictionary(r => r.RepresentationId, r => versions[r.VersionId].SourceId);
                }
                foreach (var file in journal.RetiredFiles)
                {
                    if (file.Representations.IsDefaultOrEmpty) { sources.Clear(); break; }
                    foreach (var id in file.Representations) sources.Add(owners[id]);
                }
                if (sources.Any(s => maintenance.DeferredSources.Contains(s.ToString()))) { complete = false; continue; }
            }
            var before = maintenance == null ? 0 : journal.RetiredFiles.Count(f => File.Exists(f.Path));
            if (await FinishAsync(journal, token, insideMutationGate, reclaim).ConfigureAwait(false)) continue;
            complete = false;
            if (maintenance == null) continue;
            if (sources.Count == 0) throw new InvalidDataException("Cannot prove the scope of pending archive reclamation.");
            if (journal.RetiredFiles.Count(f => File.Exists(f.Path)) < before) { maintenance.MoreWork = true; continue; }
            var code = WitnessVerificationFailed ? "WitnessUnavailable" : SharedStorageProtected ? "SharedArchiveProtected" : "ReclamationBlocked";
            foreach (var source in sources) maintenance.Blocked[source] = new(code);
            WitnessVerificationFailed = SharedStorageProtected = false;
        }
        return complete;
    }

    public Task<bool> FinishAsync(HistoryChainRewriteJournal journal, CancellationToken token = default, bool insideMutationGate = false,
        bool reclaim = true)
        => FinishAsync(journal, token, insideMutationGate, reclaim, null);

    internal async Task<bool> FinishAsync(HistoryChainRewriteJournal journal, CancellationToken token,
        bool insideMutationGate, bool reclaim, ArchiveRestoreVerificationContext? verification, NativeRetentionReadSet? preparedNative = null)
    {
        await using var protectionGate = insideMutationGate ? null : await history.MutationGate.EnterForRecoveryAsync(token).ConfigureAwait(false);
        // Recovery uses the transaction's destination, not a possibly changed current configuration.
        if (journal.BackupRoot is not null
            && !Directory.Exists(Path.GetPathRoot(HistoryRewriteStoragePaths.NormalizeBackupRoot(journal.BackupRoot)))) return false;
        if (journal.BackupRootIdentity is not null && !Directory.Exists(journal.BackupRoot)) return false;
        using var backupRoot = journal.BackupRootIdentity is null ? null : new Plugin.Runtime.IO.DirectoryPathLease(journal.BackupRoot!);
        if (backupRoot is not null && backupRoot.Identity != journal.BackupRootIdentity) return false;
        var committed = journal.PackId is { } pack && File.Exists(history.Repository.Paths.GetPackPath(pack));
        if (!committed)
        {
            if (!reclaim) return true;
            var payloadsClean = await CleanupOperationTreeAsync(journal.OperationId, true, journal.BackupRoot, token).ConfigureAwait(false);
            var workClean = await CleanupOperationTreeAsync(journal.OperationId, false, journal.BackupRoot, token).ConfigureAwait(false);
            if (!payloadsClean || !workClean) return false;
            Save(journal with { Complete = true });
            return true;
        }
        // The repository journal must have applied Catalog before this recovery phase.
        if (!journal.StateApplied)
        {
            await RepairBaselinesAsync(journal, token).ConfigureAwait(false);
            checkpoint?.Invoke("cache-repaired");
            journal = journal with { StateApplied = true };
            Save(journal);
        }
        if (!reclaim) return true;
        try { history.CloudJobs.RequireCleanupSafe(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException) { return false; }
        var catalog = (await history.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false));
        if (catalog.Status != DeviceLocalStateStatus.Valid || catalog.Value is null)
            throw new InvalidDataException("Cannot reclaim archives while Catalog requires recovery.");
        // A crash can be followed by external damage. Never reclaim the fallback bytes if a
        // previously verified retained chain has changed or disappeared since preparation.
        using var ownedReads = preparedNative is null ? new NativeRetentionReadSet() : null;
        var nativeReads = preparedNative ?? ownedReads!;
        if (!journal.NativeWitnesses.IsDefaultOrEmpty)
        {
            var graphById = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(r => r.RepresentationId);
            var versions = (await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false)).ToDictionary(v => v.VersionId);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var witness in journal.NativeWitnesses)
                {
                    if (!graphById.TryGetValue(witness.RepresentationId, out var rep) || rep.VersionId != witness.VersionId
                        || !versions.TryGetValue(rep.VersionId, out var version)
                        || !catalog.Value.Entries.Any(e => e.RepresentationId == witness.RepresentationId
                            && e.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
                            && StringComparer.OrdinalIgnoreCase.Equals(e.Locator.AbsolutePath, witness.RegisteredPath)))
                        return DeferForUnverifiedWitness();
                    var current = await nativeReads.BindAsync(rep, history.ConfigId, version.SourceId, witness.RegisteredPath, files, token).ConfigureAwait(false);
                    if (current != witness) return DeferForUnverifiedWitness();
                }
                if (journal.VerifiedFiles.IsDefault || !files.IsSubsetOf(journal.VerifiedFiles.Select(f => f.Path)))
                    return DeferForUnverifiedWitness();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                or KeyNotFoundException or JsonException or UnauthorizedAccessException or ArgumentException)
            { return DeferForUnverifiedWitness(); }
        }
        using var protectedFiles = new RetainedFileProtection();
        foreach (var witness in journal.VerifiedFiles.IsDefault ? [] : journal.VerifiedFiles)
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(witness.Path) || !File.Exists(witness.Path)) return DeferForUnverifiedWitness();
            if (nativeReads.Protects(witness)) continue;
            if (verification?.ProtectsRetainedArchive(witness.Path, witness.Size, witness.StorageSha256) == true) continue;
            try
            {
                var stream = protectedFiles.Open(witness.Path);
                if (stream.Length != witness.Size
                    || await HistoryMaintenanceExecution.HashAsync(stream, token).ConfigureAwait(false) != witness.StorageSha256)
                    return DeferForUnverifiedWitness();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DeferForUnverifiedWitness(); }
        }
        var graph = await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var protectedIds = history.MergeSessions.ProtectedRepresentations(graph).ToHashSet();
        protectedIds.UnionWith(await history.Offline.ProtectedAsync(graph, token).ConfigureAwait(false));
        var protectedPaths = ProtectedWitnessPaths(history.Repository.Paths.LocalStateRoot, journal.OperationId);
        var complete = true;
        int visited = 0;
        checkpoint?.Invoke("before-reclamation");
        foreach (var file in journal.RetiredFiles)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(file.Path) && visited++ >= (HistoryMaintenanceExecution.Current?.BatchSize ?? int.MaxValue))
            { complete = false; break; }
            if (!Path.IsPathFullyQualified(file.Path)) throw new InvalidDataException("Archive reclamation requires an absolute path.");
            // Stable-root registrations cannot be resolved here; conservatively defer reclamation.
            if (catalog.Value.Entries.Any(e => e.Locator.Kind != LocalReplicaLocatorKind.ControlledAbsolutePath
                    || StringComparer.OrdinalIgnoreCase.Equals(e.Locator.AbsolutePath, file.Path))
                || protectedPaths.Contains(Path.GetFullPath(file.Path))
                || file.Representations.Any(protectedIds.Contains))
            { complete = false; continue; }
            try
            {
                if (history.Repository.StorageOwnership is { } ownership)
                {
                    history.CloudJobs.RequireCleanupSafe();
                    await ownership.DeleteVerifiedAsync(history.ConfigId, file, token).ConfigureAwait(false);
                    checkpoint?.Invoke("file-reclaimed");
                    continue;
                }
                if (!File.Exists(file.Path)) continue;
                var info = new FileInfo(file.Path);
                if (info.Length != file.Size || !StringComparer.Ordinal.Equals(await HashAsync(file.Path, token).ConfigureAwait(false), file.StorageSha256))
                { complete = false; continue; }
                File.SetAttributes(file.Path, FileAttributes.Normal);
                history.CloudJobs.RequireCleanupSafe();
                File.Delete(file.Path);
                checkpoint?.Invoke("file-reclaimed");
            }
            catch (HistoryStorageConflictException) { complete = false; SharedStorageProtected = true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; }
        }
        complete &= await CleanupOperationTreeAsync(journal.OperationId, false, journal.BackupRoot, token).ConfigureAwait(false);
        Save(journal with { Complete = complete });
        return complete;
    }

    private bool DeferForUnverifiedWitness()
    {
        WitnessVerificationFailed = true;
        return false;
    }

    private async Task RepairBaselinesAsync(HistoryChainRewriteJournal journal, CancellationToken token)
    {
        var versions = await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false);
        var mapping = journal.Mappings.ToDictionary(m => m.PreviousId);
        foreach (var source in versions.Select(v => v.SourceId).Distinct())
        {
            var baseline = await history.CaptureBaselines.LoadAsync(source, token).ConfigureAwait(false);
            if (baseline is null) continue;
            if (mapping.TryGetValue(baseline.BaseRepresentationId, out var replacement))
            {
                // FileStates describe the historical version, never the current live folder.
                await history.CaptureBaselines.SaveAsync(source,
                    new Capture.SourceCaptureBaselineCandidate(baseline.Revision, replacement.Path,
                        replacement.DeltaDepth, baseline.FileStates, baseline.BoundaryFingerprint),
                    baseline.BaseVersionId, replacement.Replacement, token).ConfigureAwait(false);
            }
            else if (journal.RetiredFiles.Any(f => StringComparer.OrdinalIgnoreCase.Equals(f.Path, baseline.PayloadPath)))
                await history.CaptureBaselines.RemoveAsync(source, baseline.Revision, token).ConfigureAwait(false);
        }
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        using var timing = HistoryOperationDiagnostics.Current?.Measure("retention-storage-hash");
        HistoryOperationDiagnostics.Current?.Count("retention-storage-hash-calls");
        return await HistoryMaintenanceExecution.HashAsync(path, token).ConfigureAwait(false);
    }

    private sealed class RetainedFileProtection : IDisposable
    {
        private readonly System.Collections.Generic.List<IDisposable> _guards = [];
        internal FileStream Open(string path)
        {
            _guards.Add(new WindowsDirectoryReadLease(path));
            var stream = WindowsDirectoryReadLease.OpenPayload(path);
            _guards.Add(stream);
            return stream;
        }
        public void Dispose() { for (int i = _guards.Count - 1; i >= 0; i--) _guards[i].Dispose(); }
    }

    internal Task<bool> CleanupOwnedTreeAsync(string path, CancellationToken token = default)
    {
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(history.Repository.Paths.RepositoryRoot, full);
        if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new InvalidDataException("Rewrite cleanup escapes the repository.");
        return DeleteTreeAsync(full, history.Repository.Paths.RepositoryRoot, token);
    }

    internal Task<bool> CleanupOperationTreeAsync(HistoryTransactionId id, bool payloads, CancellationToken token)
        => CleanupOperationTreeAsync(id, payloads, BackupRoot, token);

    internal Task<bool> CleanupWorkSubtreeAsync(HistoryTransactionId id, string path, CancellationToken token = default)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(WorkRoot(id)));
        if (StringComparer.OrdinalIgnoreCase.Equals(full, work) || !HistoryRewriteStoragePaths.IsWithin(full, work))
            throw new InvalidDataException("Rewrite cleanup escapes its owned work directory.");
        return DeleteTreeAsync(full, BackupRoot ?? history.Repository.Paths.RepositoryRoot, token);
    }

    private Task<bool> CleanupOperationTreeAsync(HistoryTransactionId id, bool payloads, string? destination, CancellationToken token)
    {
        var path = payloads ? PayloadRootAt(id, destination) : WorkRootAt(id, destination);
        if (destination is null) return CleanupOwnedTreeAsync(path, token); // Existing pre-fix journals.
        var operationRoot = HistoryRewriteStoragePaths.OperationRoot(destination, history.ConfigId, id);
        if (!HistoryRewriteStoragePaths.IsWithin(path, operationRoot)
            || StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(path), operationRoot))
            throw new InvalidDataException("Rewrite cleanup escapes its owned operation directory.");
        return DeleteTreeAsync(path, destination, token);
    }

    private async Task<bool> DeleteTreeAsync(string full, string trustedRoot, CancellationToken token)
    {
        using var storage = HistoryRewriteStoragePaths.BindStorage(full, trustedRoot);
        try
        {
            if ((File.GetAttributes(full) & FileAttributes.Directory) == 0)
                throw new IOException("Rewrite cleanup expected an owned directory.");
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        var directories = new System.Collections.Generic.Stack<string>();
        var entities = new List<(string Path, RestoreObjectIdentity Identity)>();
        directories.Push(full);
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Rewrite cleanup refuses linked directories.");
            entities.Add((directory, WindowsRestoreFileSystem.Identity(directory)));
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Rewrite cleanup refuses filesystem aliases inside its owned tree.");
                if ((entry.Attributes & FileAttributes.Directory) != 0) directories.Push(entry.FullName);
                else entities.Add((entry.FullName, WindowsRestoreFileSystem.Identity(entry.FullName)));
            }
        }
        var ownership = history.Repository.StorageOwnership;
        using var permission = ownership is null ? null : await ownership.TryPinCollectionAsync(history.ConfigId, full, token,
            includeOwnRegistrations: true).ConfigureAwait(false);
        if (ownership is not null && permission is null) { SharedStorageProtected = true; return false; }
        // Retire only the observed entities. Additions or substitutions leave the operation
        // pending and cannot be included in an implicit recursive delete.
        for (var index = entities.Count - 1; index >= 0; index--)
        {
            token.ThrowIfCancellationRequested();
            var entity = entities[index];
            WindowsRestoreFileSystem.DeleteOwned(entity.Path, entity.Identity);
        }
        return true;
    }

    private static HistoryChainRewriteJournal Read(string path)
        => JsonSerializer.Deserialize<HistoryChainRewriteJournal>(File.ReadAllBytes(path), Json)
           ?? throw new InvalidDataException("Invalid chain rewrite journal.");
}
