using FolderRewind.Services;
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace FolderRewind;

internal static class Program
{
    internal const string AppUserModelId = "Leafuke.FolderRewind.Msi";
    internal static SingleInstanceCoordinator? Instance { get; private set; }
    internal static bool RestartSafeModeOnExit { get; set; }
    internal static bool RestartOnExit { get; set; }

    [STAThread]
    private static int Main(string[] args)
    {
#if TEXTREWIND_ACCEPTANCE
        if (args.Length == 2 && args[0] == "--textrewind-acceptance")
            return Services.Development.NativeArtifactAcceptance.RunTextRewindAsync(args[1]).GetAwaiter().GetResult();
#endif
#if NATIVE_ARTIFACT_ACCEPTANCE
        if (args.Length == 2 && args[0] == "--recipe-acceptance")
            return Services.Development.RecipeAcceptance.RunAsync(args[1]).GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--folder-copy-acceptance")
            return Services.Development.FolderCopyAcceptance.RunAsync(args[1]).GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--ui-round2-acceptance")
            return Services.Development.UiUxRoundTwoAcceptance.RunAsync(args[1]).GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--native-artifact-acceptance")
            return Services.Development.NativeArtifactAcceptance.RunAsync(args[1]).GetAwaiter().GetResult();
#endif
        StartupTimingService.Start();
        try
        {
            using var userIdentity = WindowsIdentity.GetCurrent();
            // Share the guard across builds and installation paths for this user.
            string identity = "Leafuke.FolderRewind." + (userIdentity.User?.Value ?? Environment.UserName);
#if NATIVE_ARTIFACT_ACCEPTANCE
            if (AppRuntimeInfo.IsMsiDistribution && Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_DATA_ROOT") is { Length: > 0 } testData)
            {
                var testRoot = System.IO.Path.GetFullPath(testData);
                identity += ".acceptance." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(testRoot.ToUpperInvariant())));
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE
                Services.KnotLink.MinecraftInteropService.ConfigureGameFixtureEndpoint(
                    System.IO.Path.Combine(testRoot, "FolderRewind", "interop-v3"));
#endif
            }
#endif
            using var instance = SingleInstanceCoordinator.TryAcquire(identity);
            if (instance == null)
            {
                bool startup = IsStartupLaunch(args);
                bool accepted = SingleInstanceCoordinator.NotifyAsync(identity,
                    startup,
                    allowForeground: process => AllowSetForegroundWindow(process)).GetAwaiter().GetResult();
                if (!accepted && !startup) MessageBox(IntPtr.Zero, "现有实例正在启动或退出，请稍后重试。\nThe running instance is starting or closing. Please try again shortly.", "FolderRewind", 0x30);
                return accepted ? 0 : 2;
            }
            Instance = instance;
#if FOLDERREWIND_MSI
            Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppUserModelId));
#else
            // AppNotificationManager 必须在主实例首次读取激活参数之前注册。
            WinRT.ComWrappersSupport.InitializeComWrappers();
            App.RegisterAppNotifications();
#endif
            if (!IsStartupLaunch(args, primary: true) || !App.TryRunSilentStartup(args))
                XamlGeneratedProgram.XamlGeneratedMain();
        }
        catch (Exception error)
        {
            MessageBox(IntPtr.Zero, error.Message, "FolderRewind", 0x10);
            return 1;
        }
        finally { Instance = null; }
        if ((RestartOnExit || RestartSafeModeOnExit) && Environment.ProcessPath is { } executable)
        {
            try { using var child = Process.Start(new ProcessStartInfo(executable) { Arguments = RestartSafeModeOnExit ? "--safe-mode" : "", UseShellExecute = !AppRuntimeInfo.IsMsiDistribution }); }
            catch (Exception error) { MessageBox(IntPtr.Zero, "重新启动失败 / Restart failed:\n" + error.Message, "FolderRewind", 0x10); return 1; }
        }
        return 0;
    }

    private static bool IsStartupLaunch(string[] args, bool primary = false)
    {
        if ((!primary || AppRuntimeInfo.IsMsiDistribution)
            && args.Any(value => string.Equals(value, StartupService.ClassicStartupArgument, StringComparison.OrdinalIgnoreCase)))
            return true;
#if !FOLDERREWIND_MSI
        try
        {
            if (!primary) WinRT.ComWrappersSupport.InitializeComWrappers();
            return Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs()?.Kind
                == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask;
        }
        catch { }
#endif
        return false;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")] private static extern int MessageBox(IntPtr window, string text, string caption, uint type);
}
