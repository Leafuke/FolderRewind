using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed class ProjectSettingsRemote(RcloneExecutionContext connection, HistoryConfigId id)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly RcloneNativeHistoryTransport _transport = new(connection, timeoutSeconds: 60);
    private string Prefix => CloudRemotePath.Append(connection.RemoteRoot, "_folderrewind", "project-settings", "v1",
        HistoryRepositoryPaths.EncodeConfigPathSegment(id));
    private string ObjectPath(string id) => CloudRemotePath.Append(Prefix, id + ".json");

    internal async Task RequireRepositoryAsync(CancellationToken token)
    {
        var descriptor = await _transport.ReadDescriptorAsync(id, token).ConfigureAwait(false);
        if (descriptor is null || !descriptor.AsSpan().SequenceEqual(HistoryRepositoryDescriptor.Create(id).ToCanonicalBytes()))
            throw new InvalidDataException(I18n.GetString("CloudRecovery_OriginalRepositoryMissing"));
    }

    internal async Task<ProjectSettingsCatalog> ReadCatalogAsync(CancellationToken token)
    {
        await RequireRepositoryAsync(token).ConfigureAwait(false);
        var listed = await ListAsync(token).ConfigureAwait(false);
        var snapshots = new List<ProjectSettingsSnapshot>();
        foreach (var snapshotId in listed.Order(StringComparer.Ordinal))
            snapshots.Add(await ReadAsync(snapshotId, token).ConfigureAwait(false));
        if (!listed.SetEquals(await ListAsync(token).ConfigureAwait(false)))
            throw new InvalidDataException(I18n.GetString("CloudProjectSettings_RequireFresh"));
        await RequireRepositoryAsync(token).ConfigureAwait(false);
        return ProjectSettingsSnapshotCodec.Project(snapshots);
    }

    internal async Task<ProjectSettingsSnapshot> ReadAsync(string snapshotId, CancellationToken token)
    {
        if (!ProjectSettingsSnapshotCodec.IsId(snapshotId)) throw new InvalidDataException("Invalid settings snapshot identity.");
        var bytes = await RcloneConnectionService.RunBytesAsync(connection.CreateStartInfo(["cat", ObjectPath(snapshotId)]), Timeout,
            token, ProjectSettingsSnapshotCodec.MaxSnapshotBytes).ConfigureAwait(false);
        return ProjectSettingsSnapshotCodec.Decode(bytes, id, snapshotId);
    }

    internal async Task WriteOnceAsync(ProjectSettingsSnapshot snapshot, byte[] bytes, Action validate, CancellationToken token)
    {
        _ = ProjectSettingsSnapshotCodec.Decode(bytes, id, snapshot.SnapshotId);
        _transport.BeforeLocalUpload = async ct =>
        {
            await RequireRepositoryAsync(ct).ConfigureAwait(false);
            validate();
        };
        await _transport.WriteOnceAsync(ObjectPath(snapshot.SnapshotId), bytes, token).ConfigureAwait(false);
        validate();
    }

    private async Task<HashSet<string>> ListAsync(CancellationToken token)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await RcloneConnectionService.RunLinesAsync(connection.CreateStartInfo(["lsf", Prefix, "--files-only"]), Timeout, token, name =>
            {
                if (!name.EndsWith(".json", StringComparison.Ordinal)) return;
                if (!ProjectSettingsSnapshotCodec.IsId(name[..^5]) || !ids.Add(name[..^5]) || ids.Count > ProjectSettingsSnapshotCodec.MaxSnapshots)
                    throw new InvalidDataException(I18n.GetString("CloudProjectSettings_RequireFresh"));
            }).ConfigureAwait(false);
        }
        catch (RcloneProcessException ex) when (ids.Count == 0 && ex.ExitCode is 3 or 4
            && (ex.Message.Contains("directory not found", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("object not found", StringComparison.OrdinalIgnoreCase))) { }
        return ids;
    }
}
