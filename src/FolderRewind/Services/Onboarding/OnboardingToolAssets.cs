using System;
using System.Runtime.InteropServices;

namespace FolderRewind.Services;

internal sealed record OnboardingToolAsset(string Tool, string Version, Architecture Architecture, string Url, string Sha256)
{
    internal string FileName => System.IO.Path.GetFileName(new Uri(Url).AbsolutePath);
}

internal static class OnboardingToolAssets
{
    internal static OnboardingToolAsset Get(string tool, Architecture osArchitecture)
    {
        var (version, repository, fileName, hash) = (tool, osArchitecture) switch
        {
            ("rclone", Architecture.X64) => ("v1.76.0", "rclone/rclone", "rclone-v1.76.0-windows-amd64.zip", "8b4fd2737ade4e70c057ef4a49deb7cffe94b0fb9d7587c189d149823f21a1dc"),
            ("rclone", Architecture.Arm64) => ("v1.76.0", "rclone/rclone", "rclone-v1.76.0-windows-arm64.zip", "c406c8a69a5a408e50624aa990fbb0a6266b3a4e83782a94de3cb96f50f86f10"),
            ("openlist", Architecture.X64) => ("v" + OpenListInitializer.SupportedVersion, "OpenListTeam/OpenList", "openlist-windows-amd64.zip", "e5317fb186a541558421ffebd4b0b9579d0292f9e884025f0b85994bbf6c7c81"),
            ("openlist", Architecture.Arm64) => ("v" + OpenListInitializer.SupportedVersion, "OpenListTeam/OpenList", "openlist-windows-arm64.zip", "90a695c3e0b2d18bcae14beeda0828980d75419f7b0d2c0d89d03b5f8e1831e1"),
            _ => throw new PlatformNotSupportedException(I18n.GetString("Onboarding_ToolPlatformUnsupported"))
        };
        return new(tool, version, osArchitecture, $"https://github.com/{repository}/releases/download/{version}/{fileName}", hash);
    }
}
