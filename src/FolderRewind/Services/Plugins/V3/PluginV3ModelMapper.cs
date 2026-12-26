using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Services.Plugins.V3;

internal static class PluginV3ModelMapper
{
    public static ConfigKindRef ToKind(BackupConfig config)
        => new(
            new OwnerId(config.Kind?.OwnerId ?? "folderrewind.core"),
            config.Kind?.KindId ?? "default");

    public static ConfigSnapshot ToSnapshot(BackupConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var kind = ToKind(config);
        var folders = config.SourceFolders.Select(folder => ToSnapshot(config.Id, folder)).ToImmutableArray();
        HistoryOperationDiagnostics.Current?.Count("plugin-config-snapshots");
        HistoryOperationDiagnostics.Current?.Count("plugin-config-snapshot-folders", folders.Length);
        return new ConfigSnapshot(
            config.Id,
            new ConfigRevision(config.ConfigRevision),
            kind,
            config.Name,
            folders,
            ToStates(config.Id, null, config.ProviderStates));
    }

    public static FolderSnapshot ToSnapshot(string configId, ManagedFolder folder)
    {
        if (!Guid.TryParse(folder.Id, out var folderId) || folderId == Guid.Empty)
        {
            throw new InvalidDataException("ManagedFolder requires a stable GUID before entering the v3 runtime.");
        }
        return new FolderSnapshot(
            folderId,
            folder.Path,
            folder.DisplayName,
            ToStates(configId, folderId, folder.ProviderStates));
    }

    private static IReadOnlyDictionary<StateOwnerId, ProviderStateSnapshot> ToStates(
        string configId,
        Guid? folderId,
        IEnumerable<KeyValuePair<string, ProviderStatePayload>>? states)
    {
        var result = new Dictionary<StateOwnerId, ProviderStateSnapshot>();
        foreach (var (ownerValue, payload) in states ?? new Dictionary<string, ProviderStatePayload>())
        {
            var owner = new StateOwnerId(ownerValue);
            result.Add(owner, new ProviderStateSnapshot(
                new ProviderStateLocation(configId, folderId),
                owner,
                payload.SchemaVersion,
                payload.Data.Clone()));
        }
        return result.ToFrozenDictionary();
    }
}
