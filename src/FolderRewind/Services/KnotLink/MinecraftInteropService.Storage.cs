using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FolderRewind.History.Storage;
using FolderRewind.Interop;
using Windows.Storage;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService
{
    private const string SharedStorageUnavailable = "Interop_MsixSharedStorageUnavailable";
    private const string LegacyGuardRecoveryRequired = "Interop_MsixGuardRecoveryRequired";
    internal const string SetupFallbackStatusKey = "Interop_MsixSetupFallback";
    private const uint NoPackageRedirection = 0x00010000;
    private static readonly Guid LocalAppData = new("f1b32785-6fba-4fcf-9d55-7b8e7f157091");
    private static readonly object StorageGate = new();
    private static bool _sharedStorageReady;
    private static string? _storageProblem;

    private static bool UsesMsixStorage =>
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE || TEXTREWIND_ACCEPTANCE
        _fixtureRoot is null &&
#endif
        AppRuntimeInfo.IsPackaged;

    private static bool SupportsScopedMsixSharing => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    internal static string Root =>
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE || TEXTREWIND_ACCEPTANCE
        _fixtureRoot ??
#endif
        (UsesMsixStorage && (SupportsScopedMsixSharing || Volatile.Read(ref _sharedStorageReady))
            ? SharedMsixRoot : InteropRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    private static string SharedMsixRoot => InteropRoot(GetUnredirectedLocalAppData());
    private static string EndpointsDirectory => Path.Combine(Root, "endpoints");
    private static string GuardDirectory => Path.Combine(Root, "guards");
    private static string LegacyMsixRoot => InteropRoot(Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "Local"));

    internal static bool HasGuardDirectory => Directory.Exists(GuardDirectory) ||
        UsesMsixStorage && WindowsRestoreFileSystem.TryIdentity(Path.Combine(LegacyMsixRoot, "guards")) is not null;

    internal static string RequireGuardDirectory()
    {
        PrepareSharedStorage(allowLegacyGuards: true);
        return GuardDirectory;
    }

    internal static string EndpointStatusKey => Volatile.Read(ref _storageProblem) switch
    {
        SharedStorageUnavailable when !SupportsScopedMsixSharing => SetupFallbackStatusKey,
        { } problem => problem,
        _ => Current is { } service && Volatile.Read(ref service._registered)
            ? "Interop_EndpointReady" : "Interop_EndpointOffline"
    };

    private static string InteropRoot(string localAppData) => Path.Combine(localAppData, "FolderRewind", "interop-v3");

    private static void PrepareSharedStorage(bool allowLegacyGuards = false)
    {
        if (!UsesMsixStorage || Volatile.Read(ref _sharedStorageReady)) return;
        lock (StorageGate)
        {
            if (_sharedStorageReady) return;
            var problem = SharedStorageUnavailable;
            try
            {
                var root = SharedMsixRoot;
                var physicalRoot = InteropRoot(MinecraftTargetGuard.Canonical(GetUnredirectedLocalAppData()));
                var legacyRoot = LegacyMsixRoot;
                VerifySharedDirectory(root, physicalRoot, legacyRoot, "endpoints");
                VerifySharedDirectory(root, physicalRoot, legacyRoot, "guards");
                problem = LegacyGuardRecoveryRequired;
                MinecraftTargetGuard.MigratePrivateGuards(Path.Combine(legacyRoot, "guards"), Path.Combine(root, "guards"));
                Volatile.Write(ref _storageProblem, null);
                Volatile.Write(ref _sharedStorageReady, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or
                InteropError or InvalidOperationException or ArgumentException)
            {
                if (Volatile.Read(ref _storageProblem) != problem)
                {
                    var reason = ex is InteropError ? ex.Message : ex.GetType().Name;
                    LogService.LogWarning($"Minecraft interop storage: {problem} ({reason}).", "KnotLink");
                }
                Volatile.Write(ref _storageProblem, problem);
                // Preserve desktop operations using their old local guards on systems
                // without scoped sharing. Publication always requires both shared folders.
                if (allowLegacyGuards && !SupportsScopedMsixSharing && problem == SharedStorageUnavailable) return;
                throw new IOException(I18n.GetString(problem), ex);
            }
        }
    }

    private static void VerifySharedDirectory(string root, string physicalRoot, string legacyRoot, string child)
    {
        var name = $".folderrewind-{Guid.NewGuid():N}.tmp";
        var path = Path.Combine(root, child, name);
        AtomicFileService.Write(path, stream => stream.WriteByte(0));
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = MinecraftTargetGuard.ResolveWindowsPath(file.SafeFileHandle);
            if (!string.Equals(actual, Path.Combine(physicalRoot, child, name), StringComparison.OrdinalIgnoreCase) ||
                WindowsRestoreFileSystem.TryIdentity(Path.Combine(legacyRoot, child, name)) is not null)
                throw new InteropError("storage_redirected");
        }
        finally { File.Delete(path); }
    }

    private static string GetUnredirectedLocalAppData()
    {
        var result = SHGetKnownFolderPath(LocalAppData, NoPackageRedirection, IntPtr.Zero, out var path);
        try
        {
            Marshal.ThrowExceptionForHR(result);
            return Marshal.PtrToStringUni(path) ?? throw new IOException("LocalAppData is unavailable.");
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);
}
