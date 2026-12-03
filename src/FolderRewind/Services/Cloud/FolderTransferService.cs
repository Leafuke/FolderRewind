using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record FolderTransferTarget(string ProfileId, string ProfileRevision, string RemoteRoot, string CredentialRevision);
internal sealed record FolderTransferSend(Guid Id, string Source, FolderTransferTarget Target, string ManifestSha256, bool Published);
internal sealed partial class FolderTransferService(string journalRoot, Action<long, long>? reportProgress = null)
{
    private const string ManifestFile = "complete.v1.json";
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);
    private string Job(Guid id) => Path.Combine(journalRoot, id.ToString("N"));
    private string Journal(Guid id) => Path.Combine(Job(id), "send.json");
    private string ManifestPath(Guid id) => Path.Combine(Job(id), ManifestFile);
    private static string Remote(RcloneExecutionContext context, Guid id) =>
        CloudRemotePath.Append(context.RemoteRoot, "_folderrewind/transfers/v1", id.ToString("N"));
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static void Save<T>(string path, T value) =>
        AtomicFileService.Write(path, stream => JsonSerializer.Serialize(stream, value, FolderTransferManifest.Json));

    public IEnumerable<FolderTransferSend> Pending()
    {
        if (!Directory.Exists(journalRoot)) yield break;
        foreach (var path in Directory.EnumerateDirectories(journalRoot))
        {
            if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var id) || !File.Exists(Journal(id))) continue;
            var send = ReadIntent(id);
            if (!send.Published) yield return send;
        }
    }

    private FolderTransferSend ReadIntent(Guid id)
    {
        using var stream = File.OpenRead(Journal(id));
        var send = JsonSerializer.Deserialize<FolderTransferSend>(stream, FolderTransferManifest.Json);
        return send?.Id == id ? send : throw FolderTransferManifest.Invalid();
    }

    public async Task<(FolderTransferSend Send, FolderTransferManifest Manifest)> PrepareAsync(
        string source, FolderTransferTarget target, CancellationToken token)
    {
        using var root = new DirectoryPathLease(source);
        using (var parent = new DirectoryPathLease(Path.GetDirectoryName(Path.GetFullPath(journalRoot))!))
            RequireSeparate(root.PhysicalPath, Path.Combine(parent.PhysicalPath, Path.GetFileName(journalRoot)));
        HostArtifactWorkspace.CreatePrivateDirectory(journalRoot);
        using var jobs = new DirectoryPathLease(journalRoot);
        RequireSeparate(root.PhysicalPath, jobs.PhysicalPath);
        var id = Guid.NewGuid();
        var job = Job(id);
        var created = WindowsRestoreFileSystem.CreateDirectoryNew(job, WindowsRestoreFileSystem.Identity(jobs.PhysicalPath));
        created.Handle.Dispose();
        using var owned = new DirectoryPathLease(job);
        var files = Path.Combine(job, "files");
        Directory.CreateDirectory(files);
        var entries = new List<FolderTransferEntry>();
        var bytes = 0L;
        try
        {
            await SnapshotAsync(root.PhysicalPath, "", token).ConfigureAwait(false);
            var manifest = new FolderTransferManifest(1, id, new DirectoryInfo(root.PhysicalPath).Name,
                entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToArray());
            manifest.Validate(id);
            await VerifyTreeAsync(root.PhysicalPath, manifest, token).ConfigureAwait(false);
            var serialized = JsonSerializer.SerializeToUtf8Bytes(manifest, FolderTransferManifest.Json);
            if (serialized.Length > FolderTransferManifest.MaximumManifestBytes) throw FolderTransferManifest.Invalid();
            AtomicFileService.Write(ManifestPath(id), s => s.Write(serialized));
            var send = new FolderTransferSend(id, root.PhysicalPath, target, Hash(serialized), false);
            Save(Journal(id), send);
            return (send, manifest);
        }
        catch
        {
            owned.Dispose();
            if (WindowsRestoreFileSystem.TryIdentity(job) == created.Identity) HostArtifactWorkspace.DeleteOwnedDirectory(job);
            throw;
        }

        async Task SnapshotAsync(string directory, string prefix, CancellationToken ct)
        {
            using var pinned = new DirectoryPathLease(directory);
            if (!string.Equals(pinned.PhysicalPath, directory, StringComparison.OrdinalIgnoreCase))
                throw new IOException(I18n.GetString("FolderTransfer_InvalidName"));
            foreach (var child in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                FolderTransferManifest.RequireName(child.Name);
                var relative = prefix + child.Name;
                if (entries.Count >= FolderTransferManifest.MaximumEntries || relative.Length > 4096
                    || (child.Attributes & FileAttributes.ReparsePoint) != 0) throw FolderTransferManifest.Invalid();
                if (child is DirectoryInfo)
                {
                    entries.Add(new(relative, true, 0, null));
                    await SnapshotAsync(child.FullName, relative + "/", ct).ConfigureAwait(false);
                    continue;
                }
                var local = ArtifactPathRules.ResolveUnderRoot(files, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                using var handle = WindowsRestoreFileSystem.Open(child.FullName, 0x80000080, 1);
                WindowsRestoreFileSystem.RequireOrdinary(handle);
                using var input = new FileStream(handle, FileAccess.Read);
                var length = input.Length;
                if (length > FolderTransferManifest.MaximumBytes - bytes) throw FolderTransferManifest.Invalid();
                bytes += length;
                using var space = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(local, length));
                await using var output = new FileStream(local, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                output.Flush(true);
                output.Position = 0;
                entries.Add(new(relative, false, length, Convert.ToHexString(await SHA256.HashDataAsync(output, ct).ConfigureAwait(false))));
            }
        }
    }

    internal static void RequireSeparate(string first, string second)
    {
        static bool Contains(string root, string path)
        {
            var relative = Path.GetRelativePath(root, path);
            return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        if (Contains(first, second) || Contains(second, first)) throw new IOException(I18n.GetString("FolderTransfer_Overlap"));
    }

    private static async Task VerifyTreeAsync(string root, FolderTransferManifest manifest, CancellationToken token)
    {
        var expected = manifest.Entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            using var current = new DirectoryPathLease(directory);
            if (!current.PhysicalPath.Equals(directory, StringComparison.OrdinalIgnoreCase)) throw FolderTransferManifest.Invalid();
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetRelativePath(root, path).Replace('\\', '/');
                var attributes = File.GetAttributes(path);
                if (!expected.Remove(name, out var entry) || (attributes & FileAttributes.ReparsePoint) != 0
                    || entry.Directory != attributes.HasFlag(FileAttributes.Directory)) throw FolderTransferManifest.Invalid();
                if (entry.Directory) { directories.Push(path); continue; }
                using var handle = WindowsRestoreFileSystem.Open(path, 0x80000080, 1);
                WindowsRestoreFileSystem.RequireOrdinary(handle);
                using var input = new FileStream(handle, FileAccess.Read);
                if (input.Length != entry.Size || entry.Sha256 is not null &&
                    !entry.Sha256.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, token)), StringComparison.OrdinalIgnoreCase))
                    throw FolderTransferManifest.Invalid();
            }
        }
        if (expected.Count != 0) throw FolderTransferManifest.Invalid();
    }

    public async Task PublishAsync(Guid id, FolderTransferTarget target, RcloneExecutionContext context, CancellationToken token)
    {
        using var directory = new DirectoryPathLease(Job(id));
        using var gate = new FileStream(Path.Combine(Job(id), "active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var send = ReadIntent(id);
        if (send.Target != target || context.RemoteRoot != target.RemoteRoot ||
            (context.RevisionEvidence != target.CredentialRevision &&
             !RcloneCredentialRefresh.AcceptsFrozenRevision(context.ConfigPath, target.CredentialRevision, context.SourceBytes)))
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        if (send.Published) return;
        using var remoteRoot = await GuardLocalRemoteAsync(context, send.Source, "_folderrewind/transfers/v1/" + id.ToString("N"), token).ConfigureAwait(false);
        var serialized = await File.ReadAllBytesAsync(ManifestPath(id), token).ConfigureAwait(false);
        if (serialized.Length > FolderTransferManifest.MaximumManifestBytes || Hash(serialized) != send.ManifestSha256)
            throw FolderTransferManifest.Invalid();
        var manifest = Deserialize(serialized, id);
        var remote = Remote(context, id);
        var marker = CloudRemotePath.Append(remote, ManifestFile);
        var previous = await ReadMarkerAsync(context, marker, token).ConfigureAwait(false);
        if (previous is null)
        {
            foreach (var entry in manifest.Entries.Where(e => !e.Directory))
            {
                var local = ArtifactPathRules.ResolveUnderRoot(Path.Combine(Job(id), "files"), entry.Path);
                var destination = CloudRemotePath.Append(remote, "files", entry.Path);
                using var pinned = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (pinned.Length != entry.Size || Convert.ToHexString(await SHA256.HashDataAsync(pinned, token)) != entry.Sha256)
                    throw FolderTransferManifest.Invalid();
                await UploadOnceAsync(context, local, destination, token).ConfigureAwait(false);
                var verify = Path.Combine(Job(id), "verify-" + Guid.NewGuid().ToString("N"));
                try { await FetchAsync(context, destination, verify, entry, token).ConfigureAwait(false); }
                finally { File.Delete(verify); }
            }
            await UploadOnceAsync(context, ManifestPath(id), marker, token).ConfigureAwait(false);
            previous = await ReadMarkerAsync(context, marker, token).ConfigureAwait(false);
        }
        if (previous is null || !previous.AsSpan().SequenceEqual(serialized)) throw FolderTransferManifest.Invalid();
        Save(Journal(id), send with { Published = true });
        try { HostArtifactWorkspace.DeleteOwnedDirectory(Path.Combine(Job(id), "files")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(FolderTransferService)); }
    }

    private static Task<string> UploadOnceAsync(RcloneExecutionContext context, string local, string remote, CancellationToken token)
        => RcloneConnectionService.RunAsync(context.CreateStartInfo(["copyto", local, remote, "--immutable", "--ignore-existing"]), Timeout, token);

    private static async Task<DirectoryPathLease?> GuardLocalRemoteAsync(RcloneExecutionContext context, string localPath,
        string relative, CancellationToken token)
    {
        var bytes = await RcloneConnectionService.RunBytesAsync(context.CreateStartInfo(["backend", "features", context.RemoteRoot]),
            Timeout, token, 512 * 1024).ConfigureAwait(false);
        using var features = JsonDocument.Parse(bytes);
        if (!features.RootElement.GetProperty("Features").GetProperty("IsLocal").GetBoolean()) return null;
        var remote = features.RootElement.GetProperty("Root").GetString()?.Replace('/', Path.DirectorySeparatorChar);
        if (remote is null || !Path.IsPathFullyQualified(remote)) throw new IOException(I18n.GetString("FolderTransfer_Overlap"));
        remote = ArtifactPathRules.ResolveUnderRoot(remote, relative);
        var path = remote;
        while (true)
        {
            try { _ = File.GetAttributes(path); break; }
            catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
            { path = Path.GetDirectoryName(path) ?? throw new IOException(I18n.GetString("FolderTransfer_Overlap")); }
        }
        var pinned = new DirectoryPathLease(path);
        try
        {
            var physical = Path.GetFullPath(Path.Combine(pinned.PhysicalPath, Path.GetRelativePath(path, remote)));
            RequireSeparate(physical, localPath);
            return pinned;
        }
        catch { pinned.Dispose(); throw; }
    }

    private static async Task<byte[]?> ReadMarkerAsync(RcloneExecutionContext context, string marker, CancellationToken token)
    {
        try { return await RcloneConnectionService.RunBytesAsync(context.CreateStartInfo(["cat", marker]), Timeout, token,
            FolderTransferManifest.MaximumManifestBytes).ConfigureAwait(false); }
        catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return null; }
    }

    private static FolderTransferManifest Deserialize(byte[] bytes, Guid expected)
    {
        var result = JsonSerializer.Deserialize<FolderTransferManifest>(bytes, FolderTransferManifest.Json) ?? throw FolderTransferManifest.Invalid();
        result.Validate(expected);
        return result;
    }

    private static async Task FetchAsync(RcloneExecutionContext context, string remote, string destination, FolderTransferEntry entry,
        CancellationToken token, Action<long>? reportBytes = null)
    {
        using var space = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(destination, entry.Size));
        await RcloneConnectionService.RunToNewFileAsync(context.CreateStartInfo(["cat", remote]), Timeout, token,
            destination, (input, output, ct) => CopyFileAsync(input, output, entry.Size, ct, reportBytes)).ConfigureAwait(false);
        if (entry.Sha256 is null) return;
        using var stream = File.OpenRead(destination);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        if (!StringComparer.OrdinalIgnoreCase.Equals(actual, entry.Sha256)) throw FolderTransferManifest.Invalid();
    }

    internal static async Task CopyFileAsync(Stream input, Stream output, long expected, CancellationToken token, Action<long>? reportBytes = null)
    {
        if (expected is < 0 or > FolderTransferManifest.MaximumBytes) throw FolderTransferManifest.Invalid();
        var buffer = new byte[65536];
        var length = expected;
        while (expected != 0)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(expected, buffer.Length)), token).ConfigureAwait(false);
            if (read == 0) throw FolderTransferManifest.Invalid();
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            expected -= read;
            reportBytes?.Invoke(length - expected);
        }
        if (await input.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0) throw FolderTransferManifest.Invalid();
    }
}
