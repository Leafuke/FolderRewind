using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record HistoryComparisonProvider(string Key, string Name, PluginId PluginId, string LocalId, string Version, string PackageSha256);

internal static class PluginV3FileComparison
{
    internal static IReadOnlyList<HistoryComparisonProvider> Options(ConfigKindRef kind)
    {
        var providers = new List<HistoryComparisonProvider>();
        foreach (var plugin in PluginV3RuntimeService.GetActivePlugins())
        {
            var manifest = PluginV3RuntimeService.FindManifest(plugin);
            if (manifest is null || PluginV3PackageService.GetActivePackageSha256(plugin, manifest.Version) is not { } hash) continue;
            foreach (var item in manifest.FileComparisonProviders.Where(item => item.CompatibleConfigKinds.Contains(kind)))
                providers.Add(new(plugin + "/" + item.ProviderId, I18n.PickBest(item.DisplayName.Translations, item.DisplayName.Default) ?? item.DisplayName.Default,
                    plugin, item.ProviderId, manifest.Version, hash));
        }
        return providers.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
    }

    internal static async Task<FileComparisonResult?> CompareAsync(HistoryComparisonProvider selected, ConfigKindRef kind, Guid sourceId,
        string path, ComparisonInputFile left, ComparisonInputFile right, CancellationToken token)
    {
        var lease = PluginV3RuntimeService.Runtime.TryAcquire<IFileComparisonCapability>(selected.PluginId,
            provider => provider.ProviderId == selected.LocalId, token) ?? throw new InvalidOperationException(I18n.GetString("Preview_ProviderUnavailable"));
        try
        {
            var manifest = PluginV3RuntimeService.FindManifest(selected.PluginId);
            if (manifest?.Version != selected.Version || PluginV3PackageService.GetActivePackageSha256(selected.PluginId, selected.Version) != selected.PackageSha256
                || !manifest.FileComparisonProviders.Any(p => p.ProviderId == selected.LocalId && p.CompatibleConfigKinds.Contains(kind)))
                throw new InvalidOperationException(I18n.GetString("Preview_ProviderUnavailable"));
        }
        catch { lease.Dispose(); throw; }
        return await FileComparisonInvocation.RunAsync(lease.Capability, lease.Context, lease, kind, sourceId, path, left, right, token).ConfigureAwait(false);
    }
}
