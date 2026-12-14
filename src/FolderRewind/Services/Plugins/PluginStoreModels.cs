using System;

namespace FolderRewind.Services.Plugins
{
    public sealed class PluginStoreAssetItem
    {
        public string Author { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string? IconHash { get; init; }
        public string Name { get; init; } = string.Empty;
        public string PluginId { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string DownloadUrl { get; init; } = string.Empty;
        public string Sha256 { get; init; } = string.Empty;
        public int PluginApiMajor { get; init; }
        public int PluginApiMinor { get; init; }
        public string Channel { get; init; } = string.Empty;
        public string TrustClassification { get; init; } = string.Empty;
        public string[] Architectures { get; init; } = Array.Empty<string>();
    }
}
