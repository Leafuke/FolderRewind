using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace FolderRewind.Services;

internal static class MinecraftRegionBackupPolicy
{
    internal static bool AppliesTo(BackupConfig config) =>
        config.Kind.OwnerId == ConfigSchema.MineRewindPluginId && config.Kind.KindId == ConfigSchema.MineRewindKindId;

    internal static bool IsRegionScope(BackupScopeSettings scope) =>
        scope.OwnerId == ConfigSchema.MineRewindPluginId && scope.ScopeId == ConfigSchema.MineRewindSelectedRegionsScopeId;

    internal static BackupScopeSettings? SelectRegionScope(BackupConfig config, ManagedFolder source) =>
        config.OperationBackupScopeOverride
            ?? (config.MinecraftRegionBackupEnabled == true ? source.MinecraftRegionSelection : null);

    internal static bool UsesSavedSelection(BackupConfig config, ManagedFolder source) =>
        AppliesTo(config) && config.OperationBackupScopeOverride is null
        && config.MinecraftRegionBackupEnabled == true && source.MinecraftRegionSelection is not null;

    internal static string ParametersDigest(IEnumerable<KeyValuePair<string, string>> values) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values.OrderBy(p => p.Key, StringComparer.Ordinal))));

    internal static SpatialScopeSelectionMetadata? ReadSelection(BackupScopeSettings? scope) =>
        scope?.SpatialSelection is { } metadata && !metadata.Selections.IsDefaultOrEmpty
        && metadata.ParametersDigest == ParametersDigest(scope.Parameters) ? metadata : null;

    internal static string? SelectionWorld(SpatialPreviewDescription description) =>
        description.Worlds is [{ } world] && description.Layers.Count > 0
        && !description.Diagnostics.Any(d => d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error)
            ? world.Id : null;

    internal static bool MatchesWorld(SpatialScopeSelectionMetadata selection, string? world) => world is not null
        && selection.Selections.All(area => string.Equals(area.WorldId, world, StringComparison.Ordinal));
}
