using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Retention;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Storage;

internal sealed record HistoryStorageSource(SourceId Id, string DisplayName, string Path);
internal sealed record HistoryStorageProject(HistoryConfigId Id, string Name, string BackupRoot,
    HistoryRepositoryPaths Repository, IReadOnlyList<HistoryStorageSource> Sources, string? StoredConfigId = null,
    string? ConfigDirectory = null)
{
    internal IReadOnlyList<string>? FolderCopySlots { get; init; }
}
internal sealed record HistoryStorageConflict(string Path, HistoryStorageProject Project, bool OwnershipUnknown);
internal sealed class HistoryStorageConflictException(HistoryStorageConflict conflict)
    : IOException(conflict.OwnershipUnknown ? "Local backup ownership could not be verified." : "Another project or source owns the local backup storage.")
{
    internal HistoryStorageConflict Conflict { get; } = conflict;
}

/// <summary>Resolves existing storage by handle identity and future children under their nearest physical parent.</summary>
internal sealed class HistoryArchiveStorageOwnership(Func<CancellationToken, Task<IReadOnlyList<HistoryStorageProject>>> readProjects)
{
    // Callers take their own project and History gates first. No foreign project gate is taken
    // while reading claims. The short final mutation and Catalog publication share this gate.
    private static readonly SemaphoreSlim References = new(1, 1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<IDisposable> EnterReferenceMutationAsync(CancellationToken token)
    {
        await References.WaitAsync(token).ConfigureAwait(false);
        return new ReferenceLease();
    }

    internal async Task<IDisposable> PinAsync(HistoryConfigId owner, IReadOnlyList<string> paths, CancellationToken token,
        SourceId? source = null, bool includeRegistrations = true, IReadOnlySet<LocalReplicaId>? releasing = null, bool includeOwnRegistrations = true)
    {
        using var phase = HistoryOperationDiagnostics.Current?.Measure("storage-pin");
        HistoryOperationDiagnostics.Current?.Count("storage-pins");
        var targets = new List<StorageLocation>();
        try
        {
            foreach (var path in paths) targets.Add(StorageLocation.Bind(path));
            if (targets.Count != 0)
                await RequireExclusiveAsync(owner, targets, source, includeRegistrations, releasing, includeOwnRegistrations, token).ConfigureAwait(false);
            return new LocationsLease(targets);
        }
        catch
        {
            foreach (var target in targets) target.Dispose();
            throw;
        }
    }

    internal async Task DeleteVerifiedAsync(HistoryConfigId owner, HistoryRewriteRetiredFile file, CancellationToken token)
    {
        using var target = StorageLocation.Bind(file.Path);
        if (target.Identity is null) return;
        await WindowsRestoreFileSystem.DeleteVerifiedFileAsync(target.PhysicalPath, target.Identity, file.Size, file.StorageSha256,
            HistoryMaintenanceExecution.HashAsync, RecheckAsync, token).ConfigureAwait(false);

        async Task<IDisposable> RecheckAsync(CancellationToken cancellation)
        {
            var references = await EnterReferenceMutationAsync(cancellation).ConfigureAwait(false);
            try
            {
                await RequireExclusiveAsync(owner, [target], null, true, null, true, cancellation).ConfigureAwait(false);
                return references;
            }
            catch { references.Dispose(); throw; }
        }
    }

    internal async Task<IDisposable?> TryPinCollectionAsync(HistoryConfigId owner, string path, CancellationToken token,
        bool includeOwnRegistrations = false)
    {
        var references = await EnterReferenceMutationAsync(token).ConfigureAwait(false);
        DirectoryPathLease? parents = null;
        try
        {
            parents = DirectoryPathLease.BindExistingAncestor(Path.GetDirectoryName(Path.GetFullPath(path))!);
            if (Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reclamation does not follow linked entities.");
            var paths = Directory.Exists(path)
                ? Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions
                    { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }).Prepend(path).ToArray()
                : [path];
            // Final names must be removable. Keep the outside parent and reference gate after
            // inspection, then the deleting caller checks its own exact entity identities.
            using (await PinAsync(owner, paths, token, includeOwnRegistrations: includeOwnRegistrations).ConfigureAwait(false)) { }
            return new CollectionLease(parents, references);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { parents?.Dispose(); references.Dispose(); return null; }
        catch { parents?.Dispose(); references.Dispose(); throw; }
    }

    internal async Task DeleteOwnedArchiveAsync(HistoryConfigId owner, string path, RestoreObjectIdentity expected, CancellationToken token,
        RestoreObjectIdentity? expectedParent = null)
    {
        using var permission = await TryPinCollectionAsync(owner, path, token, includeOwnRegistrations: true).ConfigureAwait(false);
        if (permission is not null && Exists(path)
            && (expectedParent is null || WindowsRestoreFileSystem.Identity(Path.GetDirectoryName(path)!) == expectedParent))
            WindowsRestoreFileSystem.DeleteOwned(path, expected);
    }

    private async Task RequireExclusiveAsync(HistoryConfigId owner, IReadOnlyList<StorageLocation> targets, SourceId? source,
        bool includeRegistrations, IReadOnlySet<LocalReplicaId>? releasing, bool includeOwnRegistrations, CancellationToken token)
    {
        var projects = await readProjects(token).ConfigureAwait(false);
        foreach (var project in projects)
        {
            token.ThrowIfCancellationRequested();
            var own = project.Id == owner;
            if (own && project.ConfigDirectory is { } configDirectory
                && Path.IsPathFullyQualified(project.BackupRoot)
                && UsesConfiguredRoot(project.BackupRoot, targets))
                ProjectBackupRootReservation.RequireRecordedOwnership(project.BackupRoot, owner, configDirectory);
            if (!own || source is not null)
                CompareSlots(project, targets, own ? source : null, token);
            if (project.FolderCopySlots is not null || !includeRegistrations || own && !includeOwnRegistrations) continue;
            if (Exists(project.Repository.LocalStateRoot))
            {
                using var store = new LocalReplicaCatalogStore(project.Id, Path.Combine(project.Repository.LocalStateRoot, "replicas.json"));
                var load = await store.LoadAsync(token).ConfigureAwait(false);
                if (load.Status is DeviceLocalStateStatus.Corrupt or DeviceLocalStateStatus.Inaccessible)
                    throw Conflict(project, targets[0].LogicalPath, true);
                foreach (var entry in load.Value?.Entries ?? [])
                    if (!own || releasing?.Contains(entry.LocalReplicaId) != true)
                        CompareLocator(project, entry.Locator, targets);
            }
            if (own) continue;
            try
            {
                if (Path.IsPathFullyQualified(project.BackupRoot)
                    && Exists(Path.Combine(project.BackupRoot, ".folderrewind", "artifact-ledger.v2.json")))
                {
                    var ledger = await new FileArtifactLedgerStore(project.BackupRoot).LoadAsync(token).ConfigureAwait(false);
                    foreach (var entry in ledger.Artifacts.Where(a => project.Id.Matches(a.ConfigId)))
                        Compare(project, Path.Combine(project.BackupRoot, entry.ContentRelativePath.Replace('/', Path.DirectorySeparatorChar)), targets);
                }
                if (new HistoryMigrationStateStore(project.Id, project.Repository.LocalStateRoot).Load() is { InitializationPending: true } migration)
                    CompareIntents(project, migration.Intents, targets);
                foreach (var path in HistoryChainRewriteJournalStore.ActiveStoragePaths(project.Repository.LocalStateRoot))
                    Compare(project, path, targets);
                var journals = new HistoryTransactionJournalStore(project.Repository);
                foreach (var journalPath in journals.EnumerateJournalPaths())
                {
                    token.ThrowIfCancellationRequested();
                    var journal = journals.Load(journalPath);
                    if (journal.Phase == HistoryTransactionPhase.Complete) continue;
                    foreach (var path in journal.StagedPayloadCleanupHandles) Compare(project, path, targets);
                    CompareIntents(project, journal.LocalStateIntents, targets);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                if (error is HistoryStorageConflictException) throw;
                throw Conflict(project, targets[0].LogicalPath, true);
            }
        }
    }

    private static void CompareIntents(HistoryStorageProject project, IEnumerable<HistoryLocalStateIntent> intents, IReadOnlyList<StorageLocation> targets)
    {
        foreach (var intent in intents.Where(i => i.StateKind == HistoryLocalStateJournalRecovery.LocalReplicaCatalogStateKind))
        {
            var catalog = intent.Delta.Deserialize<LocalReplicaCatalog>(Json)
                ?? throw new InvalidDataException("Transaction replica catalog is missing.");
            if (catalog.ConfigId != project.Id) throw new InvalidDataException("Transaction replica catalog crosses projects.");
            foreach (var entry in catalog.Entries) CompareLocator(project, entry.Locator, targets);
        }
    }

    // This synchronous pass ends before reading registrations or awaiting any other operation.
    // Re-open every leaf, even when it was absent on a previous check.
    private static void CompareSlots(HistoryStorageProject project, IReadOnlyList<StorageLocation> targets,
        SourceId? skip, CancellationToken token)
    {
        var diagnostics = HistoryOperationDiagnostics.Current;
        using var phase = diagnostics?.Measure("storage-slot-checks");
        using var parents = skip is not null && project.FolderCopySlots is null && project.Sources.Count > 1
            ? SlotParents.TryCreate(project.BackupRoot) : null;
        var checkedCount = 0;
        var fastCount = 0;
        try
        {
            foreach (var slot in StorageSlots(project, skip, includeProjectSlots: skip is null))
            {
                token.ThrowIfCancellationRequested();
                checkedCount++;
                if (parents is not null && parents.TryCompare(slot, targets, out var conflict))
                {
                    fastCount++;
                    if (conflict is not null) throw Conflict(project, conflict.LogicalPath, false);
                }
                else Compare(project, slot, targets);
            }
        }
        finally
        {
            diagnostics?.Count("storage-slot-comparisons", checkedCount);
            diagnostics?.Count("storage-pinned-parent-comparisons", fastCount);
        }
    }

    private sealed class SlotParents(string root, DirectoryPathLease lease) : IDisposable
    {
        private readonly string _metadata = Path.Combine(root, "_metadata");
        private DirectoryPathLease? _metadataLease;

        internal static SlotParents? TryCreate(string path)
        {
            if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                return null;
            try
            {
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (DirectoryPathBoundary.FindRedirectedEntry(root, Path.GetPathRoot(root)!) is not null) return null;
                return new(root, new DirectoryPathLease(root));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        }

        internal bool TryCompare(string slot, IReadOnlyList<StorageLocation> targets, out StorageLocation? conflict)
        {
            conflict = null;
            try
            {
                var parent = Path.GetDirectoryName(slot);
                if (parent != root && parent != _metadata) return false;
                var pinned = lease;
                var suffix = Path.GetFileName(slot);
                if (parent == _metadata)
                {
                    if (_metadataLease is null)
                    {
                        using var entry = WindowsRestoreFileSystem.OpenStorageEntry(_metadata);
                        if (entry is null)
                        {
                            // Missing metadata is not cached. Its nearest existing parent is the root.
                            return CompareMissing(root, lease, Path.Combine("_metadata", suffix), targets, out conflict);
                        }
                        WindowsRestoreFileSystem.RequireOrdinary(entry);
                        _metadataLease = new DirectoryPathLease(_metadata);
                    }
                    pinned = _metadataLease;
                }
                using var child = WindowsRestoreFileSystem.OpenStorageEntry(slot);
                if (child is null) return CompareMissing(parent, pinned, suffix, targets, out conflict);
                var attributes = WindowsRestoreFileSystem.Attributes(child);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return false;
                var physical = WindowsRestoreFileSystem.StorageVolumePath(child);
                if (Path.GetDirectoryName(physical) != pinned.PhysicalPath) return false;
                var identity = WindowsRestoreFileSystem.Identity(child);
                foreach (var target in targets)
                    if (target.Overlaps(physical, identity)) { conflict = target; break; }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        private static bool CompareMissing(string path, DirectoryPathLease parent, string suffix,
            IReadOnlyList<StorageLocation> targets, out StorageLocation? conflict)
        {
            conflict = null;
            // Confirm the logical parent still names the pinned ordinary directory.
            using var handle = WindowsRestoreFileSystem.OpenStorageEntry(path);
            if (handle is null) return false;
            WindowsRestoreFileSystem.RequireOrdinary(handle);
            var current = WindowsRestoreFileSystem.Identity(handle);
            if (!current.Directory || current.Volume != parent.Identity.Volume
                || current.Low != parent.Identity.Low || current.High != parent.Identity.High) return false;
            var physical = Path.Combine(parent.PhysicalPath, suffix);
            foreach (var target in targets)
                if (target.Overlaps(physical, null)) { conflict = target; break; }
            return true;
        }

        public void Dispose() { _metadataLease?.Dispose(); lease.Dispose(); }
    }

    private static IEnumerable<string> StorageSlots(HistoryStorageProject project, SourceId? skip, bool includeProjectSlots)
    {
        if (!Path.IsPathFullyQualified(project.BackupRoot)) yield break;
        if (project.FolderCopySlots is { } copySlots)
        {
            foreach (var slot in copySlots) yield return slot;
            yield break;
        }
        foreach (var source in project.Sources.Where(s => s.Id != skip))
            if (BackupStoragePathService.TryResolveBackupStoragePaths(project.BackupRoot, source.DisplayName, source.Path, out _, out var archive, out var metadata))
            {
                yield return archive;
                yield return metadata;
            }
        if (!includeProjectSlots) yield break;
        yield return NativeArtifactStore.ForConfig(project.BackupRoot, project.StoredConfigId ?? project.Id.Value);
        yield return HistoryRewriteStoragePaths.ManagedRoot(project.BackupRoot, project.Id);
    }

    private static void CompareLocator(HistoryStorageProject project, LocalReplicaLocator locator, IReadOnlyList<StorageLocation> targets)
    {
        if (locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath)
            Compare(project, locator.AbsolutePath, targets);
        else if (targets.Any(target => MayReferTo(target.LogicalPath, project.BackupRoot)))
            throw Conflict(project, targets[0].LogicalPath, true);
    }

    private static void Compare(HistoryStorageProject project, string reference, IReadOnlyList<StorageLocation> targets)
    {
        StorageLocation location;
        try { location = StorageLocation.Bind(reference); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var uncertain = targets.FirstOrDefault(target => MayReferTo(target.LogicalPath, reference));
            if (uncertain is not null) throw Conflict(project, uncertain.LogicalPath, true);
            return;
        }
        using (location)
        {
            var affected = targets.FirstOrDefault(target => target.Overlaps(location));
            if (affected is not null) throw Conflict(project, affected.LogicalPath, false);
        }
    }

    private static HistoryStorageConflictException Conflict(HistoryStorageProject project, string path, bool unknown)
        => new(new(path, project, unknown));

    private static bool MayReferTo(string target, string reference)
        => !Path.IsPathFullyQualified(reference) || StringComparer.OrdinalIgnoreCase.Equals(Path.GetPathRoot(target), Path.GetPathRoot(reference))
            || Overlaps(target, reference);

    private static bool Overlaps(string first, string second)
        => DirectoryPathBoundary.Contains(first, second) || DirectoryPathBoundary.Contains(second, first);

    private static bool UsesConfiguredRoot(string root, IReadOnlyList<StorageLocation> targets)
    {
        if (targets.Any(target => DirectoryPathBoundary.Contains(root, target.LogicalPath))) return true;
        try
        {
            using var configured = StorageLocation.Bind(root);
            return targets.Any(target => DirectoryPathBoundary.Contains(configured.PhysicalPath, target.PhysicalPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private sealed class StorageLocation(string logical, string physical, RestoreObjectIdentity? identity, DirectoryPathLease lease) : IDisposable
    {
        internal string LogicalPath { get; } = logical;
        internal string PhysicalPath { get; } = physical;
        internal RestoreObjectIdentity? Identity { get; } = identity;

        internal static StorageLocation Bind(string path)
        {
            if (!Path.IsPathFullyQualified(path)) throw new IOException("Local backup storage needs an absolute path.");
            var logical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var current = logical;
            while (!Exists(current))
                current = Path.GetDirectoryName(current) ?? throw new DirectoryNotFoundException(logical);
            var attributes = File.GetAttributes(current);
            var directory = (attributes & FileAttributes.Directory) != 0;
            if (!directory && ((attributes & FileAttributes.ReparsePoint) != 0 || current != logical))
                throw new IOException("Local backup path is redirected or has a file in its parent chain.");
            var bound = directory ? current : Path.GetDirectoryName(current)!;
            var lease = new DirectoryPathLease(bound);
            try
            {
                var relative = Path.GetRelativePath(bound, logical);
                var physical = relative == "." ? lease.PhysicalPath : Path.Combine(lease.PhysicalPath, relative);
                var identity = current == logical && OperatingSystem.IsWindows() ? WindowsRestoreFileSystem.Identity(physical) : null;
                return new(logical, physical, identity, lease);
            }
            catch { lease.Dispose(); throw; }
        }

        internal bool Overlaps(StorageLocation other)
            => Overlaps(other.PhysicalPath, other.Identity);
        internal bool Overlaps(string physical, RestoreObjectIdentity? identity)
            => Identity is not null && Identity == identity
                || HistoryArchiveStorageOwnership.Overlaps(PhysicalPath, physical);
        public void Dispose() => lease.Dispose();
    }

    private sealed class LocationsLease(List<StorageLocation> locations) : IDisposable
    {
        public void Dispose() { foreach (var location in locations) location.Dispose(); }
    }

    private sealed class CollectionLease(IDisposable locations, IDisposable references) : IDisposable
    {
        public void Dispose() { try { locations.Dispose(); } finally { references.Dispose(); } }
    }

    private sealed class ReferenceLease : IDisposable
    {
        private bool _disposed;
        public void Dispose() { if (!_disposed) { _disposed = true; References.Release(); } }
    }
}
