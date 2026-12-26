using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins.V3;

/// <summary>
/// A private, detached project for one resolution pass. Only the immutable plugin projection is shared.
/// A new pass is required after coordination admission, including on retry.
/// </summary>
internal sealed class PluginV3BackupPolicySnapshot
{
    private readonly BackupConfig _project;
    private readonly Dictionary<Guid, int> _positions;
    private readonly bool _supportsExperimental;

    internal PluginV3BackupPolicySnapshot(BackupConfig config)
    {
        _project = BackupConfigCloneService.CloneForRuntimeMutation(config, "Could not clone the backup configuration for a v3 operation.");
        PluginView = PluginV3ModelMapper.ToSnapshot(_project);
        _positions = PluginView.Folders.Select((f, index) => (f.FolderId, index)).ToDictionary(x => x.FolderId, x => x.index);
        _supportsExperimental = NativeHistoryArtifactTransformPolicy.IsExperimentalEnabled(_project.ArtifactTransformPolicy)
            && ExperimentalArtifactPolicyService.SupportsConfiguration(_project);
    }

    internal ConfigSnapshot PluginView { get; }

    // The transform policy and folder-copy readiness can turn an otherwise valid boundary into a blocker.
    internal bool RequiresProjectCheck => _project.ArtifactTransformPolicy is not null || _project.StorageMode == BackupStorageMode.FolderCopy;

    internal ValueTask<HistorySourceBoundaryResolution> ResolveBoundaryAsync(ManagedFolder folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Guid.TryParse(folder.Id, out var id) || !_positions.TryGetValue(id, out var index)
            || !StringComparer.OrdinalIgnoreCase.Equals(folder.Id, _project.SourceFolders[index].Id))
            throw new InvalidDataException("The operation folder is missing from the cloned configuration.");
        return HistorySourceBoundaryResolver.ResolveFrozenAsync(_project, ConfigSnapshotMapper.Copy(_project.SourceFolders[index]),
            PluginView, PluginView.Folders[index], token);
    }

    // Keep provider lookup live. Only the project-wide scope test is stable across the pass.
    internal string? ExperimentalUnavailableReason(BackupConfig source)
        => ExperimentalArtifactPolicyService.UnavailableReason(_supportsExperimental ? source : _project);

    // Never register this per-source view or expose it to a plugin as the whole project.
    internal BackupConfig CreateCaptureConfig(HistorySourceBoundaryResolution boundary) => new()
    {
        Id = _project.Id,
        Name = _project.Name,
        ConfigRevision = _project.ConfigRevision,
        DestinationPath = _project.DestinationPath,
        StorageMode = _project.StorageMode,
        IsEncrypted = _project.IsEncrypted,
        Kind = ConfigSnapshotMapper.Copy(_project.Kind),
        RequiredPluginId = _project.RequiredPluginId,
        ConsistencyIntent = _project.ConsistencyIntent,
        SourceFolders = [boundary.EffectiveFolder],
        Archive = ConfigSnapshotMapper.Copy(_project.Archive),
        Filters = boundary.EffectiveFilters,
        BackupScope = boundary.EffectiveScope,
        OperationBackupScopeOverride = ConfigSnapshotMapper.Copy(_project.OperationBackupScopeOverride),
        MinecraftRegionBackupEnabled = _project.MinecraftRegionBackupEnabled,
        MinecraftRegionSelectionResetUtc = _project.MinecraftRegionSelectionResetUtc,
        ArtifactTransformPolicy = ConfigSnapshotMapper.Copy(_project.ArtifactTransformPolicy)
    };
}
