using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Interop;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService
{
    private static readonly string[] Supported = ["backup","catalog","branchCheckout","branchBackupCatalog","cloudUpload","cloudHistoryPull","restoreCloud","hotBackup","restoreIntegrated","restoreSidecar",
        "protect","importance","backupAll","selectedRegions","restorePreservePaths","preservePlayerData","backupOverrides","folderCopy"];

    private static BackupConfig[] Configs() => ConfigService.CurrentConfig?.BackupConfigs
        .Where(c => PluginV3ModelMapper.ToKind(c).OwnerId.Value == PluginV3OfflineUpgradeService.MineRewindId
            && PluginV3ModelMapper.ToKind(c).KindId == "minecraft-saves").ToArray() ?? [];

    private static (BackupConfig Config, ManagedFolder? Folder) Resolve(string target, bool entireConfig = false)
    {
        var configs = Configs();
        if (entireConfig)
            return (configs.SingleOrDefault(c => c.Id == target) ?? throw new InteropError("target_not_found"),null);
        if (!TryParseSourceTargetRef(target, out var configId, out var sourceId)) throw new InteropError("target_not_found");
        var config = configs.SingleOrDefault(c => c.Id == configId) ?? throw new InteropError("target_not_found");
        var folder = config.SourceFolders.SingleOrDefault(f => Guid.TryParse(f.Id, out var id) && id == sourceId)
            ?? throw new InteropError("target_not_found");
        return (config,folder);
    }

    private async Task<JsonObject> CatalogAsync(JsonObject body)
    {
        var view = body.Required("view");
        if (view == "branchBackups") return await BranchBackupsAsync(body).ConfigureAwait(false);
        if (view is "branches" or "branch")
            return await BranchCatalogAsync(body, view == "branch").ConfigureAwait(false);
        body.Only("view","configRef","targetRef","backupRef","cursor","limit");
        switch (view)
        {
            case "status": return new() { ["accepting"] = !_stop.IsCancellationRequested, ["activeOperations"] = _work.Count };
            case "configs":
                return Page(body,Configs().Select(c => new JsonObject { ["configRef"] = c.Id, ["label"] = c.Name }));
            case "targets":
            case "config":
                var config = Resolve(body.Required("configRef"),true).Config;
                if (view == "config") return new() { ["configRef"] = config.Id, ["label"] = config.Name };
                return Page(body, config.SourceFolders.Select(f => new JsonObject { ["targetRef"] = SourceTargetRef(config.Id, Guid.Parse(f.Id)),
                    ["label"] = f.DisplayName, ["scope"] = System.IO.File.Exists(System.IO.Path.Combine(f.Path,"level.dat")) ? "world" : "container" }));
            case "importance":
            case "latest":
            case "backups":
                var (c,f) = Resolve(body.Required("targetRef"));
                if (c.StorageMode != BackupStorageMode.VersionHistory) throw new InteropError("unsupported_option");
                var versions = await NativeHistoryCoreGateway.ListVersionsAsync(c.Id,new(Guid.Parse(f!.Id)),cancellationToken:_token)
                    .ConfigureAwait(false);
                if (view == "importance")
                {
                    var key = body.Uuid("backupRef");
                    var version = versions.SingleOrDefault(v => v.VersionId.Value.ToString("D") == key) ?? throw new InteropError("stale_ref");
                    return new() { ["backupRef"] = key, ["important"] = version.IsPinned };
                }
                if (view == "latest")
                {
                    var latest = await NativeHistoryApplicationService.PrepareVersionRestoreAsync(c,f,null,BackupService.RestoreMode.Clean,_token)
                        .ConfigureAwait(false);
                    var selected = versions.SingleOrDefault(v => v.VersionId == latest.Target?.Version.VersionId)
                        ?? throw new InteropError("stale_ref");
                    return MinecraftBackupCatalog.CreateEntry(selected);
                }
                var allowCloudRestore = NativeHistoryApplicationService.CanDownloadBeforeRestore(c);
                return Page(body,versions.Select(version => MinecraftBackupCatalog.CreateEntry(version, allowCloudRestore)));
            default: throw new InteropError("unsupported_option");
        }
    }

    private static JsonObject Page(JsonObject request,IEnumerable<JsonObject> source)
    {
        var limit = request["limit"]?.GetValue<int>() ?? 100;
        if (limit is < 1 or > 100) throw new InteropError("invalid_message");
        var rows = source.ToArray();
        var query = (JsonObject)request.DeepClone();
        query.Remove("cursor");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(MinecraftWire.Utf8.GetBytes(query.ToJsonString()));
        foreach (var row in rows) digest.AppendData(MinecraftWire.Utf8.GetBytes(row.ToJsonString()));
        var prefix = Convert.ToHexString(digest.GetHashAndReset())[..16] + ".";
        int index = 0;
        if (request["cursor"] is not null)
        {
            var cursor = request.Required("cursor");
            if (!cursor.StartsWith(prefix,StringComparison.Ordinal) ||
                !int.TryParse(cursor.AsSpan(prefix.Length),NumberStyles.None,CultureInfo.InvariantCulture,out index) || index >= rows.Length)
                throw new InteropError("cursor_expired");
        }
        var items = new JsonArray();
        var result = new JsonObject { ["items"] = items };
        var used = 0;
        while (index < rows.Length && items.Count < limit)
        {
            var bytes = MinecraftWire.Utf8.GetByteCount(MinecraftWire.Encode(rows[index])) + 1;
            if (used + bytes > MinecraftBackupCatalog.PageBudget)
            {
                if (items.Count == 0) throw new InteropError("invalid_message");
                break;
            }
            used += bytes;
            items.Add(rows[index++]);
        }
        if (index < rows.Length) result["nextCursor"] = prefix + index.ToString(CultureInfo.InvariantCulture);
        return result;
    }
}
