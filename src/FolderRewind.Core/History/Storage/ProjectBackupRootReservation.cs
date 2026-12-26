using FolderRewind.History.Domain;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FolderRewind.History.Storage;

/// <summary>The selected directory is the project root. Ownership is bound to its physical identity.</summary>
internal sealed class ProjectBackupRootReservation : IDisposable
{
    private const string MarkerName = ".folderrewind-project.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DirectoryPathLease _parent;
    private readonly DirectoryPathLease _rootHold;
    private readonly RootOwnership _ownership;
    private readonly RestoreObjectIdentity? _createdMarker;
    private (string Path, RestoreObjectIdentity Identity)? _createdBinding;
    private readonly bool _createdRoot;
    private bool _keep;
    private bool _disposed;

    private sealed record RootOwnership(int FormatVersion, HistoryConfigId ConfigId, RestoreObjectIdentity Directory, Guid CreationId);

    private ProjectBackupRootReservation(string root, DirectoryPathLease parent, RootOwnership ownership, RestoreObjectIdentity? createdMarker, bool createdRoot = false)
    {
        _createdRoot = createdRoot; Root = root; _parent = parent; _ownership = ownership; _createdMarker = createdMarker;
        _rootHold = new DirectoryPathLease(root);
        try { Verify(); }
        catch { _rootHold.Dispose(); throw; }
    }

    internal string Root { get; }

    internal static string NormalizeRoot(string selectedDirectory)
    {
        if (!Path.IsPathFullyQualified(selectedDirectory)) throw new ArgumentException("The backup folder must be an absolute path.", nameof(selectedDirectory));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedDirectory));
    }

    internal static ProjectBackupRootReservation Reserve(string selectedDirectory, HistoryConfigId id)
    {
        var root = NormalizeRoot(selectedDirectory);
        var parent = Path.GetDirectoryName(root) ?? throw new IOException("Choose a project directory inside the volume.");
        using var ancestor = DirectoryPathLease.BindExistingAncestor(parent);
        Directory.CreateDirectory(parent);
        var parentLease = new DirectoryPathLease(parent);
        try
        {
            var physical = Path.Combine(parentLease.PhysicalPath, Path.GetFileName(root));
            var existing = WindowsRestoreFileSystem.TryIdentity(physical);
            if (existing is not null && File.Exists(Path.Combine(physical, MarkerName)))
            {
                var owner = RequireOwnership(physical, id, existing);
                return new(root, parentLease, owner, null);
            }
            using var existingHold = existing is null ? null : new DirectoryPathLease(root);
            if (existing is not null && (!existing.Directory || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0
                || Directory.EnumerateFileSystemEntries(physical).Any()))
                throw new IOException("Choose an empty directory or the existing directory owned by this project.");
            var created = existing is null ? WindowsRestoreFileSystem.CreateDirectoryNew(root,
                WindowsRestoreFileSystem.Identity(parentLease.PhysicalPath)) : default;
            var ownership = new RootOwnership(1, id, existing ?? created.Identity, Guid.NewGuid());
            var marker = Path.Combine(physical, MarkerName);
            RestoreObjectIdentity? markerId = null;
            try
            {
                using (created.Handle)
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    markerId = WindowsRestoreFileSystem.Identity(stream.SafeFileHandle);
                    JsonSerializer.Serialize(stream, ownership, Json);
                    stream.Flush(flushToDisk: true);
                }
                return new(root, parentLease, ownership, markerId, existing is null);
            }
            catch
            {
                try
                {
                    if (markerId is not null) WindowsRestoreFileSystem.DeleteOwned(marker, markerId);
                    if (existing is null) WindowsRestoreFileSystem.DeleteOwned(physical, created.Identity);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
        catch { parentLease.Dispose(); throw; }
    }

    internal void Verify()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var physical = Path.Combine(_parent.PhysicalPath, Path.GetFileName(Root));
        if (RequireOwnership(physical, _ownership.ConfigId, WindowsRestoreFileSystem.Identity(physical)) != _ownership)
            throw new IOException("The owned backup directory changed before configuration commit.");
    }

    internal void Keep() => _keep = true;

    internal void Record(string configDirectory)
    {
        Verify();
        var path = BindingPath(configDirectory, Root, _ownership.ConfigId);
        if (LoadBinding(path) is { } existing)
        {
            if (existing != _ownership) throw new IOException("The backup destination has a different recorded physical identity.");
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        RestoreObjectIdentity? created = null;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = WindowsRestoreFileSystem.Identity(stream.SafeFileHandle);
                JsonSerializer.Serialize(stream, _ownership, Json);
                stream.Flush(flushToDisk: true);
            }
            WindowsRestoreFileSystem.MoveOwnedNoReplace(temporary, path, created);
            _createdBinding = (path, created);
        }
        finally
        {
            if (created is not null && WindowsRestoreFileSystem.TryIdentity(temporary) == created)
                WindowsRestoreFileSystem.DeleteOwned(temporary, created);
        }
    }

    internal static void RequireRecordedOwnership(string root, HistoryConfigId id, string configDirectory)
    {
        if (!Path.IsPathFullyQualified(root)) return;
        var recorded = LoadBinding(BindingPath(configDirectory, root, id));
        if (recorded is null && !File.Exists(Path.Combine(root, MarkerName))) return;
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        using var hold = new DirectoryPathLease(normalized);
        // Inspect the logical entry as well so a link to the old physical folder cannot replace it.
        if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A configured owned backup directory was redirected.");
        var marker = RequireOwnership(hold.PhysicalPath, id, WindowsRestoreFileSystem.Identity(hold.PhysicalPath));
        if (recorded is not null && recorded != marker)
            throw new IOException("The configured backup destination no longer matches its local ownership record.");
    }

    private static string BindingPath(string configDirectory, string root, HistoryConfigId id)
        => Path.Combine(configDirectory, "backup-roots", HistoryRepositoryPaths.EncodeConfigPathSegment(id),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant()))) + ".json");

    private static RootOwnership? LoadBinding(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<RootOwnership>(ArtifactMetadataFile.ReadBytes(path, 16 * 1024), Json)
                ?? throw new InvalidDataException("Backup directory ownership record is empty.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static RootOwnership RequireOwnership(string root, HistoryConfigId id, RestoreObjectIdentity actual)
    {
        if (!actual.Directory || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The backup destination is not an ordinary owned directory.");
        RootOwnership? owner;
        try { owner = JsonSerializer.Deserialize<RootOwnership>(ArtifactMetadataFile.ReadBytes(Path.Combine(root, MarkerName), 16 * 1024), Json); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { throw new IOException("The existing backup directory has no readable ownership record.", error); }
        if (owner is not { FormatVersion: 1 } || owner.ConfigId != id || owner.Directory != actual || owner.CreationId == Guid.Empty)
            throw new IOException("The existing backup directory belongs to a different project or physical directory.");
        return owner;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _rootHold.Dispose();
            if (_keep || _createdMarker is null) return;
            var physical = Path.Combine(_parent.PhysicalPath, Path.GetFileName(Root));
            if (RequireOwnership(physical, _ownership.ConfigId, WindowsRestoreFileSystem.Identity(physical)) != _ownership
                || Directory.EnumerateFileSystemEntries(physical).Any(path => Path.GetFileName(path) != MarkerName)) return;
            WindowsRestoreFileSystem.DeleteOwned(Path.Combine(physical, MarkerName), _createdMarker);
            if (_createdRoot) WindowsRestoreFileSystem.DeleteOwned(physical, _ownership.Directory);
            if (_createdBinding is { } binding)
                WindowsRestoreFileSystem.DeleteOwned(binding.Path, binding.Identity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally { _parent.Dispose(); }
    }
}
