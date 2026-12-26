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

internal sealed record FolderTransferOffer(FolderTransferManifest Manifest, string? OrdinaryRoot, string Evidence, string RemoteRoot, string CredentialRevision)
{
    internal bool ExcludeRootSessionLock { get; init; }
}
internal sealed record FolderReceiveDecision(RestoreObjectIdentity Parent, RestoreObjectIdentity Stage, string Evidence, bool Ready);

internal sealed partial class FolderTransferService
{
    public static async Task<IReadOnlyList<FolderTransferOffer>> ListAsync(RcloneExecutionContext context, CancellationToken token)
    {
        var root = CloudRemotePath.Append(context.RemoteRoot, "_folderrewind/transfers/v1");
        var ids = new List<Guid>();
        try
        {
            await RcloneConnectionService.RunLinesAsync(context.CreateStartInfo(["lsf", root, "--dirs-only"]), Timeout, token, line =>
            {
                if (Guid.TryParseExact(line.TrimEnd('/'), "N", out var id)) ids.Add(id);
                if (ids.Count > 10_000) throw FolderTransferManifest.Invalid();
            }).ConfigureAwait(false);
        }
        catch (RcloneProcessException error) when (error.ExitCode is 3 or 4) { return []; }
        var offers = new List<FolderTransferOffer>();
        foreach (var id in ids.Distinct())
        {
            var bytes = await ReadMarkerAsync(context, CloudRemotePath.Append(Remote(context, id), ManifestFile), token).ConfigureAwait(false);
            if (bytes is not null) offers.Add(new(Deserialize(bytes, id), null, Hash(bytes), context.RemoteRoot, context.RevisionEvidence));
        }
        return offers;
    }

    public static async Task<FolderTransferOffer> PreviewOrdinaryAsync(RcloneExecutionContext context, string relative,
        CancellationToken token, bool excludeRootSessionLock = false)
    {
        foreach (var part in relative.Split('/')) FolderTransferManifest.RequireName(part);
        var root = CloudRemotePath.Append(context.RemoteRoot, relative);
        var arguments = WithRootSessionLockFilter(["lsjson", root, "--recursive", "--hash", "--no-mimetype"], excludeRootSessionLock);
        var raw = await RcloneConnectionService.RunBytesAsync(context.CreateStartInfo(arguments),
            Timeout, token, FolderTransferManifest.MaximumManifestBytes).ConfigureAwait(false);
        using var document = JsonDocument.Parse(raw);
        var entries = new List<(FolderTransferEntry Entry, string Modified, string Id, SortedDictionary<string, string> Hashes)>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var path = item.GetProperty("Path").GetString() ?? throw FolderTransferManifest.Invalid();
            if (excludeRootSessionLock && IsRootSessionLockPath(path)) continue;
            var directory = item.GetProperty("IsDir").GetBoolean();
            var size = directory ? 0 : item.GetProperty("Size").GetInt64();
            var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (!directory && item.TryGetProperty("Hashes", out var hashObject) && hashObject.ValueKind == JsonValueKind.Object)
                foreach (var hashEntry in hashObject.EnumerateObject())
                    if (hashEntry.Value.GetString() is { Length: > 0 } digest)
                        hashes.Add(hashEntry.Name.Replace("-", "").ToLowerInvariant(), digest.ToLowerInvariant());
            hashes.TryGetValue("sha256", out var hash);
            entries.Add((new(path, directory, size, hash), item.GetProperty("ModTime").GetString() ?? "",
                item.TryGetProperty("ID", out var remoteId) ? remoteId.GetString() ?? "" : "", hashes));
            if (entries.Count > FolderTransferManifest.MaximumEntries) throw FolderTransferManifest.Invalid();
        }
        var sorted = entries.OrderBy(e => e.Entry.Path, StringComparer.Ordinal).ToArray();
        var evidence = Hash(JsonSerializer.SerializeToUtf8Bytes(sorted.Select(e => new { e.Entry, e.Modified, e.Id, e.Hashes }), FolderTransferManifest.Json));
        var id = new Guid(Convert.FromHexString(evidence).AsSpan(0, 16));
        var manifest = new FolderTransferManifest(1, id, relative.Split('/')[^1], sorted.Select(e => e.Entry).ToArray());
        manifest.Validate(id, requireHashes: false);
        return new(manifest, relative, evidence, context.RemoteRoot, context.RevisionEvidence)
        {
            ExcludeRootSessionLock = excludeRootSessionLock
        };
    }

    public async Task ReceiveAsync(RcloneExecutionContext context, FolderTransferOffer offer, string destination, CancellationToken token)
    {
        var manifest = offer.Manifest;
        manifest.Validate(manifest.TransferId, requireHashes: offer.OrdinaryRoot is null);
        var name = Path.GetFileName(destination);
        FolderTransferManifest.RequireName(name);
        using var parent = new DirectoryPathLease(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        HostArtifactWorkspace.CreatePrivateDirectory(journalRoot);
        using var jobs = new DirectoryPathLease(journalRoot);
        var final = Path.Combine(parent.PhysicalPath, name);
        RequireSeparate(final, jobs.PhysicalPath);
        if (offer.RemoteRoot != context.RemoteRoot || (offer.CredentialRevision != context.RevisionEvidence &&
            !RcloneCredentialRefresh.AcceptsFrozenRevision(context.ConfigPath, offer.CredentialRevision, context.SourceBytes)))
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        using var remoteRoot = await GuardLocalRemoteAsync(context, final,
            offer.OrdinaryRoot ?? "_folderrewind/transfers/v1/" + manifest.TransferId.ToString("N"), token).ConfigureAwait(false);
        var key = Hash(JsonSerializer.SerializeToUtf8Bytes(new[] { context.RemoteRoot, context.TargetRevisionEvidence, offer.Evidence, final.ToUpperInvariant() }));
        var record = Path.Combine(journalRoot, key + ".receive.json");
        using var gate = new FileStream(record + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var stage = Path.Combine(parent.PhysicalPath, ".folderrewind-receive-" + key);
        var parentId = WindowsRestoreFileSystem.Identity(parent.PhysicalPath);
        FolderReceiveDecision? saved = null;
        if (File.Exists(record))
        {
            using var input = File.OpenRead(record);
            saved = JsonSerializer.Deserialize<FolderReceiveDecision>(input, FolderTransferManifest.Json) ?? throw FolderTransferManifest.Invalid();
            if (saved.Evidence != offer.Evidence || saved.Parent != parentId) throw FolderTransferManifest.Invalid();
        }
        var present = WindowsRestoreFileSystem.TryIdentity(final);
        if (present is not null)
        {
            if (saved is { Ready: true } && present == saved.Stage) return;
            throw new IOException(I18n.GetString("FolderTransfer_Occupied"));
        }
        if (saved is null)
        {
            var created = WindowsRestoreFileSystem.CreateDirectoryNew(stage, parentId);
            using (created.Handle)
            {
                saved = new(parentId, created.Identity, offer.Evidence, false);
                Save(record, saved);
            }
        }
        using (var lease = new DirectoryPathLease(stage))
        {
            if (WindowsRestoreFileSystem.Identity(lease.PhysicalPath) != saved.Stage) throw FolderTransferManifest.Invalid();
            HostArtifactWorkspace.ValidateOwnedDirectory(stage, token);
            await RecheckOfferAsync(context, offer, token).ConfigureAwait(false);
            var remote = offer.OrdinaryRoot is { } relative ? CloudRemotePath.Append(context.RemoteRoot, relative)
                : CloudRemotePath.Append(Remote(context, manifest.TransferId), "files");
            var totalBytes = manifest.TotalBytes;
            var totalUnits = totalBytes > 0 ? totalBytes : manifest.Entries.Count(entry => !entry.Directory);
            long completed = 0;
            reportProgress?.Invoke(0, totalUnits);
            Action<long>? reportFileBytes = reportProgress is null || totalBytes == 0 ? null : bytes => reportProgress(completed + bytes, totalUnits);
            foreach (var entry in manifest.Entries.OrderBy(e => e.Path, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var local = ArtifactPathRules.ResolveUnderRoot(stage, entry.Path);
                if (entry.Directory) { Directory.CreateDirectory(local); continue; }
                if (File.Exists(local))
                {
                    using var existing = File.OpenRead(local);
                    if (entry.Sha256 is not null && existing.Length == entry.Size &&
                        Convert.ToHexString(await SHA256.HashDataAsync(existing, token)).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        FileCompleted(entry);
                        continue;
                    }
                    existing.Dispose();
                    File.Delete(local);
                }
                await FetchAsync(context, CloudRemotePath.Append(remote, entry.Path), local, entry, token, reportFileBytes).ConfigureAwait(false);
                FileCompleted(entry);
            }
            await RecheckOfferAsync(context, offer, token).ConfigureAwait(false);
            await VerifyTreeAsync(lease.PhysicalPath, manifest, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Save(record, saved with { Ready = true });

            void FileCompleted(FolderTransferEntry entry)
            {
                completed += totalBytes > 0 ? entry.Size : 1;
                reportProgress?.Invoke(completed, totalUnits);
            }
        }
        WindowsRestoreFileSystem.MoveOwnedNoReplace(stage, final, saved.Stage, parentId, parentId);
    }

    private static async Task RecheckOfferAsync(RcloneExecutionContext context, FolderTransferOffer offer, CancellationToken token)
    {
        if (offer.OrdinaryRoot is { } relative)
        {
            if ((await PreviewOrdinaryAsync(context, relative, token, offer.ExcludeRootSessionLock).ConfigureAwait(false)).Evidence != offer.Evidence)
                throw FolderTransferManifest.Invalid();
            return;
        }
        var bytes = await ReadMarkerAsync(context, CloudRemotePath.Append(Remote(context, offer.Manifest.TransferId), ManifestFile), token).ConfigureAwait(false);
        if (bytes is null || Hash(bytes) != offer.Evidence) throw FolderTransferManifest.Invalid();
    }
}
