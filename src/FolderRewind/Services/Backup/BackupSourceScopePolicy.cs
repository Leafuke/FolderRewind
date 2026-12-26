using FolderRewind.Models;

namespace FolderRewind.Services;

internal static class BackupSourceScopePolicy
{
    internal static BackupScopeSettings? SelectPluginScope(BackupConfig config, ManagedFolder folder) =>
        MinecraftRegionBackupPolicy.AppliesTo(config)
            ? MinecraftRegionBackupPolicy.SelectRegionScope(config, folder)
            : folder.BackupScopeOverride ?? config.BackupScope;

    internal static bool HasPluginRestriction(BackupConfig config, ManagedFolder folder) =>
        MinecraftRegionBackupPolicy.UsesSavedSelection(config, folder)
        || SelectPluginScope(config, folder)?.IsPluginScopeEnabled == true;

    internal static bool IsPartial(BackupConfig config, ManagedFolder folder) =>
        folder.SourceScope.IsPartial || HasPluginRestriction(config, folder);
}
