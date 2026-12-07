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
    private const string SharedGuardsUnavailable = "Interop_MsixSharedGuardsUnavailable";
    private const string LegacyGuardRecoveryRequired = "Interop_MsixGuardRecoveryRequired";
    internal const string SetupFallbackStatusKey = "Interop_MsixSetupFallback";
    private const uint NoPackageRedirection = 0x00010000;
    private static readonly Guid LocalAppData = new("f1b32785-6fba-4fcf-9d55-7b8e7f157091");
    private static readonly object StorageGate = new();
    private static bool _sharedGuardsReady;
    private static bool _sharedEndpointsReady;
    private static string? _guardStorageProblem;
    private static string? _endpointStorageProblem;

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
        (UsesMsixStorage ? SharedMsixRoot : InteropRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    private static string SharedMsixRoot => InteropRoot(GetUnredirectedLocalAppData());
    private static string EndpointsDirectory => Path.Combine(Root, "endpoints");
    private static string GuardDirectory => Path.Combine(Root, "guards");
    private static string LegacyMsixRoot => InteropRoot(Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "Local"));

    internal static bool HasGuardDirectory => Directory.Exists(GuardDirectory) ||
        UsesMsixStorage && WindowsRestoreFileSystem.TryIdentity(Path.Combine(LegacyMsixRoot, "guards")) is not null;

    internal static string RequireGuardDirectory()
    {
        PrepareGuardStorage();
        return GuardDirectory;
    }

    internal static bool IsEndpointRegistered => Current is { } service && Volatile.Read(ref service._registered);

    internal static string EndpointStatusKey => (Volatile.Read(ref _guardStorageProblem) ?? Volatile.Read(ref _endpointStorageProblem)) switch
    {
        SharedStorageUnavailable or SharedGuardsUnavailable when !SupportsScopedMsixSharing => SetupFallbackStatusKey,
        { } problem => problem,
        _ => IsEndpointRegistered ? "Interop_EndpointReady" : "Interop_EndpointOffline"
    };

    private static string InteropRoot(string localAppData) => Path.Combine(localAppData, "FolderRewind", "interop-v3");

    private static void PrepareSharedStorage()
    {
        PrepareGuardStorage();
        if (!UsesMsixStorage || Volatile.Read(ref _sharedEndpointsReady)) return;
        lock (StorageGate)
        {
            if (_sharedEndpointsReady) return;
            try
            {
                VerifySharedDirectory("endpoints");
                Volatile.Write(ref _endpointStorageProblem, null);
                Volatile.Write(ref _sharedEndpointsReady, true);
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                ReportStorageProblem(ref _endpointStorageProblem, SharedStorageUnavailable, ex);
                throw new IOException(I18n.GetString(SharedStorageUnavailable), ex);
            }
        }
    }

    private static void PrepareGuardStorage()
    {
        if (!UsesMsixStorage || Volatile.Read(ref _sharedGuardsReady)) return;
        lock (StorageGate)
        {
            if (_sharedGuardsReady) return;
            var problem = SharedGuardsUnavailable;
            try
            {
                VerifySharedDirectory("guards");
                problem = LegacyGuardRecoveryRequired;
                MinecraftTargetGuard.MigratePrivateGuards(Path.Combine(LegacyMsixRoot, "guards"), Path.Combine(SharedMsixRoot, "guards"));
                Volatile.Write(ref _guardStorageProblem, null);
                Volatile.Write(ref _sharedGuardsReady, true);
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                ReportStorageProblem(ref _guardStorageProblem, problem, ex);
                var messageKey = problem == SharedGuardsUnavailable && !SupportsScopedMsixSharing ? SetupFallbackStatusKey : problem;
                throw new IOException(I18n.GetString(messageKey), ex);
            }
        }
    }

    private static bool IsStorageError(Exception error) => error is IOException or UnauthorizedAccessException or ExternalException
        or InteropError or InvalidOperationException or ArgumentException;

    private static void ReportStorageProblem(ref string? current, string problem, Exception error)
    {
        if (Volatile.Read(ref current) != problem)
        {
            var reason = error is InteropError ? error.Message : error.GetType().Name;
            LogService.LogWarning($"Minecraft interop storage: {problem} ({reason}).", "KnotLink");
        }
        Volatile.Write(ref current, problem);
    }

    private static void VerifySharedDirectory(string child)
    {
        var localAppData = GetUnredirectedLocalAppData();
        var root = InteropRoot(localAppData);
        var physicalRoot = InteropRoot(MinecraftTargetGuard.Canonical(localAppData));
        var directory = Path.Combine(root, child);
        var expectedDirectory = Path.Combine(physicalRoot, child);
        if (SupportsScopedMsixSharing)
        {
            Directory.CreateDirectory(root);
            VerifyDirectoryLocation(root, physicalRoot);
            Directory.CreateDirectory(directory);
        }

        // Older packaged apps can create private shadows of missing directories. A failed
        // probe must leave those directories absent so ordinary file projects can continue.
        VerifyDirectoryLocation(directory, expectedDirectory);
        var name = $".folderrewind-{Guid.NewGuid():N}.tmp";
        using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete, bufferSize: 1, FileOptions.DeleteOnClose);
        var actual = MinecraftTargetGuard.ResolveWindowsPath(file.SafeFileHandle);
        if (!string.Equals(actual, Path.Combine(expectedDirectory, name), StringComparison.OrdinalIgnoreCase) ||
            WindowsRestoreFileSystem.TryIdentity(Path.Combine(LegacyMsixRoot, child, name)) is not null)
            throw new InteropError("storage_redirected");
    }

    private static void VerifyDirectoryLocation(string path, string expected)
    {
        using var directory = WindowsRestoreFileSystem.Open(path, 0x80, 7);
        WindowsRestoreFileSystem.RequireOrdinary(directory);
        if (!WindowsRestoreFileSystem.Identity(directory).Directory ||
            !string.Equals(MinecraftTargetGuard.ResolveWindowsPath(directory), expected, StringComparison.OrdinalIgnoreCase))
            throw new InteropError("storage_redirected");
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
