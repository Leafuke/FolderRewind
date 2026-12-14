using System;
using System.IO;
using System.Threading;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService
{
    private const string SharedStorageUnavailable = "Interop_MsixSharedStorageUnavailable";
    private static string? _storageProblem;

    internal static string Root =>
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE || TEXTREWIND_ACCEPTANCE
        _fixtureRoot ??
#endif
        Path.Combine(UserProfile(), "FolderRewind", "interop-v3");

    private static string UserProfile()
    {
        var profile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrWhiteSpace(profile) || !Path.IsPathFullyQualified(profile))
            throw new IOException("USERPROFILE is unavailable.");
        return profile;
    }

    private static string EndpointsDirectory => Path.Combine(Root, "endpoints");
    internal static string GuardDirectory => Path.Combine(Root, "guards");
    internal static bool HasGuardDirectory => Directory.Exists(GuardDirectory);

    internal static bool IsEndpointRegistered => Current is { } service && Volatile.Read(ref service._registered);
    internal static string EndpointStatusKey => Volatile.Read(ref _storageProblem)
        ?? (IsEndpointRegistered ? "Interop_EndpointReady" : "Interop_EndpointOffline");

    private static void PrepareSharedStorage()
    {
        try
        {
            Directory.CreateDirectory(GuardDirectory);
            Directory.CreateDirectory(EndpointsDirectory);
            Volatile.Write(ref _storageProblem, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Volatile.Write(ref _storageProblem, SharedStorageUnavailable);
            throw new IOException(I18n.GetString(SharedStorageUnavailable), error);
        }
    }
}
