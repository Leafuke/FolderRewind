using FolderRewind.History.Application;
using FolderRewind.History.Domain;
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

internal sealed record ManagedFolderLocalEntry(string Path, RestoreObjectIdentity Identity, string? Hash);
internal sealed record ManagedFolderDownload(FolderTransferOffer Offer, string Target, RestoreObjectIdentity Identity,
    ManagedFolderLocalEntry[] Local, int Added, int Replaced, int Retained);
internal sealed record FolderPrepareReceipt(string Stage, RestoreObjectIdentity StageIdentity, RestoreObjectIdentity TargetIdentity);
internal sealed record FolderPublishedFile(string RelativePath, RestoreObjectIdentity Identity, string Sha256);
internal sealed record FolderInstallReceipt(string Target, RestoreObjectIdentity Identity, RestorePlanProof Proof, bool Committed)
{
    public FolderPublishedFile[] Files { get; init; } = [];
}

internal sealed partial class FolderTransferService
{
    private const string RootSessionLock = "session.lock";

    private static bool IsRootSessionLockPath(string relativePath) =>
        relativePath.Equals(RootSessionLock, StringComparison.OrdinalIgnoreCase)
        || relativePath.StartsWith(RootSessionLock + "/", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> WithRootSessionLockFilter(IReadOnlyList<string> arguments, bool excludeRootSessionLock) =>
        excludeRootSessionLock
            ? [.. arguments, "--ignore-case", "--exclude", "/" + RootSessionLock, "--exclude", "/" + RootSessionLock + "/**"]
            : arguments;

    internal static string OrdinaryPath(string root, string relative)
    {
        foreach (var part in relative.Split('/'))
        {
            FolderTransferManifest.RequireName(part);
            if (part.Equals("_folderrewind", StringComparison.OrdinalIgnoreCase)) throw FolderTransferManifest.Invalid();
        }
        if (CloudRemotePath.Split(root).Suffix.Split('/').Contains("_folderrewind", StringComparer.OrdinalIgnoreCase))
            throw FolderTransferManifest.Invalid();
        return CloudRemotePath.Append(root, relative);
    }

    internal static async Task UploadOrdinaryAsync(RcloneExecutionContext context, string source, string relative, CancellationToken token,
        Action<long, long>? progress = null)
    {
        using var directory = new DirectoryPathLease(source);
        var remote = OrdinaryPath(context.RemoteRoot, relative);
        using var localRemote = context.MayUseLocalBackend ? await GuardLocalRemoteAsync(context, directory.PhysicalPath, relative, token).ConfigureAwait(false) : null;
        // The confirmed operation overwrites matching names and never deletes destination-only entries.
        await RcloneConnectionService.RunAsync(context.CreateStartInfo(["copy", directory.PhysicalPath, remote,
            "--ignore-times", "--ignore-checksum", "--create-empty-src-dirs"]), Timeout, token, progress: progress).ConfigureAwait(false);
    }

    internal static async Task<ManagedFolderDownload> PreviewIntoSourceAsync(RcloneExecutionContext context, string relative,
        string target, CancellationToken token, bool excludeRootSessionLock = false)
    {
        var remote = OrdinaryPath(context.RemoteRoot, relative);
        var offer = await PreviewOrdinaryAsync(context, relative, token, excludeRootSessionLock).ConfigureAwait(false);
        // Some WebDAV backends omit content hashes from directory listings.
        if (offer.Manifest.Entries.Any(e => !e.Directory && e.Sha256 is null))
        {
            var digests = new Dictionary<string, string>(StringComparer.Ordinal);
            var arguments = WithRootSessionLockFilter(["hashsum", "SHA-256", remote, "--download"], excludeRootSessionLock);
            await RcloneConnectionService.RunLinesAsync(context.CreateStartInfo(arguments),
                Timeout, token, line =>
                {
                    if (line.Length < 67 || line[64..66] != "  " || !line[..64].All(Uri.IsHexDigit)
                        || digests.Count >= FolderTransferManifest.MaximumEntries || !digests.TryAdd(line[66..], line[..64]))
                        throw FolderTransferManifest.Invalid();
                }).ConfigureAwait(false);
            var entries = offer.Manifest.Entries.Select(e => e.Directory || e.Sha256 is not null ? e :
                e with { Sha256 = digests.TryGetValue(e.Path, out var digest) ? digest : throw FolderTransferManifest.Invalid() }).ToArray();
            offer = offer with { Manifest = offer.Manifest with { Entries = entries } };
        }
        using var root = new DirectoryPathLease(target);
        using var localRemote = await GuardLocalRemoteAsync(context, root.PhysicalPath, relative, token).ConfigureAwait(false);
        var incoming = offer.Manifest.Entries.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var local = new List<ManagedFolderLocalEntry>();
        int retained = 0, replaced = 0;
        var pending = new Stack<string>();
        pending.Push(root.PhysicalPath);
        while (pending.TryPop(out var dir))
        {
            using var leased = new DirectoryPathLease(dir);
            if (!StringComparer.OrdinalIgnoreCase.Equals(dir, leased.PhysicalPath)) throw FolderTransferManifest.Invalid();
            foreach (var file in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetRelativePath(root.PhysicalPath, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (excludeRootSessionLock && IsRootSessionLockPath(name)) continue;
                bool isDir = file is DirectoryInfo;
                var matched = incoming.Remove(name, out var entry);
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (matched) throw FolderTransferManifest.Invalid();
                    continue;
                }
                if (isDir) pending.Push(file.FullName);
                if (!matched) { if (!isDir) retained++; continue; }
                if (entry!.Directory != isDir || !StringComparer.Ordinal.Equals(name, entry.Path))
                    throw new InvalidDataException(I18n.Format("ManagedFolder_PathConflict", name));
                using var handle = WindowsRestoreFileSystem.Open(file.FullName, isDir ? 0x80u : 0x80000080u, 1);
                WindowsRestoreFileSystem.RequireOrdinary(handle);
                var identity = WindowsRestoreFileSystem.Identity(handle);
                string? hash = null;
                if (!isDir)
                {
                    using var stream = new FileStream(handle, FileAccess.Read);
                    hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                    if (!StringComparer.OrdinalIgnoreCase.Equals(hash, entry.Sha256)) replaced++;
                }
                local.Add(new(name, identity, hash));
            }
        }
        return new(offer, root.PhysicalPath, WindowsRestoreFileSystem.Identity(root.PhysicalPath),
            local.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray(), incoming.Values.Count(e => !e.Directory), replaced, retained);
    }

    internal async Task InstallIntoSourceAsync(RcloneExecutionContext context, ManagedFolderDownload reviewed, Guid jobId,
        SourceId sourceId, Func<CancellationToken, Task> beforeWrite, CancellationToken token)
    {
        HostArtifactWorkspace.CreatePrivateDirectory(journalRoot);
        var record = Path.Combine(journalRoot, jobId.ToString("N") + ".install.json");
        using var gate = new FileStream(record + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var target = new DirectoryPathLease(reviewed.Target);
        var root = target.PhysicalPath;
        if (WindowsRestoreFileSystem.Identity(root) != reviewed.Identity) throw Changed();
        var parent = Path.GetDirectoryName(root) ?? throw Changed();
        using var parentLease = new DirectoryPathLease(parent);
        var stagePrefix = Path.Combine(parent, ".folderrewind-transfer-" + jobId.ToString("N"));
        string preparation = record + ".prepare";
        bool OwnedStage(string path) => string.Equals(path, stagePrefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(stagePrefix + "-", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(path[(stagePrefix.Length + 1)..], "N", out _);
        var tx = new HistoryTransactionId(jobId);
        if (File.Exists(record))
        {
            var receipt = JsonSerializer.Deserialize<FolderInstallReceipt>(File.ReadAllBytes(record), FolderTransferManifest.Json) ?? throw Changed();
            if (receipt.Identity != reviewed.Identity || !string.Equals(receipt.Target, root, StringComparison.OrdinalIgnoreCase)) throw Changed();
            var previous = HistoryRestoreFileSystemPlanStore.Load(receipt.Proof, tx);
            if (previous.Containers.Count != 1 || !OwnedStage(previous.Containers[0])) throw Changed();
            await beforeWrite(token).ConfigureAwait(false);
            if (!receipt.Committed)
            {
                await RequireUnchangedPublicationAsync(receipt, previous, token).ConfigureAwait(false);
                HistoryRestoreFileSystemPlanStore.Rollback(previous);
            }
            HistoryRestoreFileSystemPlanStore.Cleanup(previous, receipt.Committed, allowMissing: true);
            File.Delete(preparation);
            if (receipt.Committed) return;
            File.Delete(record);
        }

        if (File.Exists(preparation))
        {
            var partial = JsonSerializer.Deserialize<FolderPrepareReceipt>(File.ReadAllBytes(preparation), FolderTransferManifest.Json) ?? throw Changed();
            if (partial.TargetIdentity != reviewed.Identity || !OwnedStage(partial.Stage)) throw Changed();
            if (WindowsRestoreFileSystem.TryIdentity(partial.Stage) is { } actual)
            {
                if (actual != partial.StageIdentity) throw Changed();
                HostArtifactWorkspace.DeleteOwnedDirectory(partial.Stage);
            }
            File.Delete(preparation);
        }
        var stage = stagePrefix + "-" + Guid.NewGuid().ToString("N");
        var refreshed = await PreviewIntoSourceAsync(context, reviewed.Offer.OrdinaryRoot!, root, token,
            reviewed.Offer.ExcludeRootSessionLock).ConfigureAwait(false);
        if (refreshed.Offer.Evidence != reviewed.Offer.Evidence || refreshed.Identity != reviewed.Identity ||
            !refreshed.Local.SequenceEqual(reviewed.Local) || !refreshed.Offer.Manifest.Entries.SequenceEqual(reviewed.Offer.Manifest.Entries)) throw Changed();
        var created = WindowsRestoreFileSystem.CreateDirectoryNew(stage, WindowsRestoreFileSystem.Identity(parent));
        using (created.Handle)
        {
            Save(preparation, new FolderPrepareReceipt(stage, created.Identity, reviewed.Identity));
            HistoryRestorePreparationSession.SecureNewContainer(stage);
        }
        var planSaved = false;
        try
        {
            string incoming = Path.Combine(stage, "incoming"), old = Path.Combine(stage, "original");
            Directory.CreateDirectory(old);
            await ReceiveAsync(context, reviewed.Offer, incoming, token).ConfigureAwait(false);
            await beforeWrite(token).ConfigureAwait(false);
            var plan = BuildOverlayPlan(tx, sourceId, reviewed, stage, incoming, old);
            var proof = HistoryRestoreFileSystemPlanStore.Save(record + ".plan", plan);
            var receipt = new FolderInstallReceipt(root, reviewed.Identity, proof, false)
            {
                Files = reviewed.Offer.Manifest.Entries.Where(e => !e.Directory).Select(e => new FolderPublishedFile(e.Path,
                    WindowsRestoreFileSystem.Identity(ArtifactPathRules.ResolveUnderRoot(incoming, e.Path)), e.Sha256 ?? throw Changed())).ToArray()
            };
            Save(record, receipt); planSaved = true;
            try
            {
                // Deny concurrent edits of existing files between final content comparison and publication.
                using var reads = new CompositeReadHandles();
                foreach (var file in reviewed.Local.Where(x => x.Hash is not null))
                {
                    var path = ArtifactPathRules.ResolveUnderRoot(root, file.Path);
                    var stream = reads.Open(path);
                    if (WindowsRestoreFileSystem.Identity(stream.SafeFileHandle) != file.Identity ||
                        Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != file.Hash) throw Changed();
                }
                using var installed = HistoryRestoreFileSystemPlanStore.Execute(plan, record + ".progress", token);
                Save(record, receipt with { Committed = true, Files = [] });
            }
            catch
            {
                await RequireUnchangedPublicationAsync(receipt, plan, CancellationToken.None).ConfigureAwait(false);
                HistoryRestoreFileSystemPlanStore.Rollback(plan);
                HistoryRestoreFileSystemPlanStore.Cleanup(plan, applied: false, allowMissing: true);
                File.Delete(record);
                throw;
            }
            HistoryRestoreFileSystemPlanStore.Cleanup(plan, applied: true, allowMissing: true);
            File.Delete(preparation);
        }
        finally
        {
            if (!planSaved && WindowsRestoreFileSystem.TryIdentity(stage) == created.Identity)
            {
                HostArtifactWorkspace.DeleteOwnedDirectory(stage);
                File.Delete(preparation);
            }
        }
    }

    private static async Task RequireUnchangedPublicationAsync(FolderInstallReceipt receipt, HistoryRestoreFileSystemPlan plan, CancellationToken token)
    {
        // Preserve files edited or added by another application after an interrupted installation.
        var final = HistoryRestoreFileSystemPlanStore.FinalLocations(plan, applied: true);
        foreach (var move in plan.Actions.Where(a => a.Identity.Directory && WindowsRestoreFileSystem.TryIdentity(a.To) == a.Identity))
            foreach (var member in HistoryRestoreFileSystemPlanStore.CaptureTree(move.To))
                if (!final.TryGetValue(member.Path, out var known) || known.Identity != member.Identity) throw Changed();
        foreach (var item in receipt.Files)
        {
            token.ThrowIfCancellationRequested();
            var path = ArtifactPathRules.ResolveUnderRoot(receipt.Target, item.RelativePath);
            if (WindowsRestoreFileSystem.TryIdentity(path) != item.Identity) continue;
            using var file = File.OpenRead(path);
            if (!Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw Changed();
        }
    }

    private sealed class CompositeReadHandles : IDisposable
    {
        private readonly List<FileStream> _files = [];
        internal FileStream Open(string path)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            _files.Add(stream);
            return stream;
        }
        public void Dispose() { foreach (var file in _files) file.Dispose(); }
    }

    private static IOException Changed() => new(I18n.GetString("ManagedFolder_Changed"));

    private static HistoryRestoreFileSystemPlan BuildOverlayPlan(HistoryTransactionId tx, SourceId source,
        ManagedFolderDownload reviewed, string stage, string incoming, string old)
    {
        var objects = HistoryRestoreFileSystemPlanStore.CaptureTree(stage).ToDictionary(o => o.Path, StringComparer.OrdinalIgnoreCase);
        RestorePlanObject Add(string path)
        {
            if (!objects.TryGetValue(path, out var o))
                objects.Add(path, o = new(path, WindowsRestoreFileSystem.Identity(path), File.GetAttributes(path)));
            return o;
        }
        var actions = new List<RestoreMoveAction>();
        void Move(string from, string to, bool publish)
        {
            var item = Add(from);
            actions.Add(new(actions.Count, source, from, to, item.Identity, Add(Path.GetDirectoryName(from)!).Identity,
                Add(Path.GetDirectoryName(to)!).Identity, ResetPublishedInheritance: publish));
        }
        Add(Path.GetDirectoryName(stage)!); Add(reviewed.Target);
        var local = reviewed.Local.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
        void AddChildren(string path, string relative)
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(path))
            {
                var name = relative + Path.GetFileName(item);
                if (reviewed.Offer.ExcludeRootSessionLock && IsRootSessionLockPath(name)) throw Changed();
                var dest = ArtifactPathRules.ResolveUnderRoot(reviewed.Target, name);
                if (local.TryGetValue(name, out var existing))
                {
                    if (Add(dest).Identity != existing.Identity) throw Changed();
                    if (existing.Identity.Directory) { AddChildren(item, name + "/"); continue; }
                    using var downloaded = File.OpenRead(item);
                    if (Convert.ToHexString(SHA256.HashData(downloaded)) == existing.Hash) continue;
                    Move(dest, Path.Combine(old, actions.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)), false);
                }
                else if (Path.Exists(dest)) throw Changed();
                Move(item, dest, true);
            }
        }
        AddChildren(incoming, "");
        return new(tx, [stage], objects.Values.ToArray(), actions);
    }
}
