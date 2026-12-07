using FolderRewind.Models;
using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services
{
    public sealed class MinecraftOnboardingResult
    {
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public bool MineBackupModReminderRequired { get; init; }
    }

    public static class MinecraftOnboardingService
    {
        private static readonly HashSet<string> BasicPluginActions = ["install-minerewind", "enable-minerewind"];
        private static readonly HashSet<string> GameBackupActions = [.. BasicPluginActions, "install-knotlink-server", "enable-knotlink-host"];
        private static readonly SemaphoreSlim PresetGate = new(1, 1);

        internal static bool IsMinecraftProject(BackupConfig? config) =>
            config?.Kind is { OwnerId: PluginV3OfflineUpgradeService.MineRewindId, KindId: "minecraft-saves" };

        internal static bool IsKnotLinkConnected =>
            ConfigService.CurrentConfig.GlobalSettings.EnableKnotLink && MinecraftInteropService.IsEndpointRegistered
            && MinecraftInteropService.IsGamePluginReady();

        public static async Task PrepareBasicPluginAsync(CancellationToken ct = default)
        {
            var result = await PluginPresetService.ExecuteAsync(PluginPresetService.MinecraftEnhancedExperiencePath,
                new InteractiveExternalInstallerConsent(), cancellationToken: ct,
                selectedActions: BasicPluginActions);
            if (!result.Success) throw new InvalidOperationException(string.Join(Environment.NewLine, result.Steps.Select(s => s.Message)));
        }

        internal static async Task<MinecraftOnboardingResult> ConfigureGameBackupAsync(IProgress<string> progress, CancellationToken ct)
        {
            if (!await PresetGate.WaitAsync(0, ct)) return PresetBusy();
            try
            {
                if (!PluginV3RuntimeService.IsActive(new(PluginV3OfflineUpgradeService.MineRewindId)))
                    return new() { Message = I18n.GetString("MinecraftGameBackup_PluginRequired") };
                if (!MinecraftInteropService.IsGamePluginReady())
                    return new() { Message = I18n.GetString("MinecraftCheck_PluginInteropUnavailable") };
                if (KnotLinkService.IsInitialized) return await ReadEndpointStatusAsync(ct);

                var result = await ExecutePresetAsync(progress, ct, GameBackupActions);
                if (result.Success) return await ReadEndpointStatusAsync(ct);

                var incomplete = result.Steps.FirstOrDefault(step =>
                    step.Outcome is PluginPresetStepOutcome.Blocked or PluginPresetStepOutcome.Failed);
                return new() { Message = incomplete?.Message ?? I18n.GetString("PluginPreset_KnotLinkConnectionFailed") };
            }
            finally
            {
                PresetGate.Release();
            }
        }

        public static async Task<MinecraftOnboardingResult> InstallPresetAsync(
            IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            try
            {
                if (!await PresetGate.WaitAsync(0, ct)) return PresetBusy();
                PluginPresetRunResult result;
                try
                {
                    result = await ExecutePresetAsync(progress, ct);
                }
                finally
                {
                    PresetGate.Release();
                }

                var message = string.Join(
                    Environment.NewLine,
                    result.Steps.Select(value => I18n.Format(
                        "PluginPreset_StepResult",
                        PluginPresetService.GetActionDisplayName(value.ActionId),
                        value.Message)));
                message += Environment.NewLine + I18n.GetString("Onboarding_GameVerificationPending");
                if (result.Success) NotificationService.ShowInfo(message, I18n.GetString("MinecraftOnboarding_Title"), 8000);
                else NotificationService.ShowError(message, I18n.GetString("MinecraftOnboarding_Title"));
                return new MinecraftOnboardingResult
                {
                    Success = result.Success,
                    Message = message,
                    MineBackupModReminderRequired = true
                };
            }
            catch (OperationCanceledException)
            {
                return new MinecraftOnboardingResult { Success = false, Message = I18n.GetString("Common_Canceled") };
            }
            catch (Exception ex)
            {
                LogService.LogError(ex.Message, nameof(MinecraftOnboardingService), ex);
                return new MinecraftOnboardingResult { Success = false, Message = ex.Message };
            }
        }

        private static ValueTask<PluginPresetRunResult> ExecutePresetAsync(
            IProgress<string>? progress, CancellationToken ct, IReadOnlySet<string>? actions = null)
            => PluginPresetService.ExecuteAsync(PluginPresetService.MinecraftEnhancedExperiencePath,
                new InteractiveExternalInstallerConsent(), progress, ct, actions);

        private static MinecraftOnboardingResult PresetBusy() =>
            new() { Message = I18n.GetString("MinecraftGameBackup_PresetBusy") };

        private static MinecraftOnboardingResult Connected() =>
            new() { Success = true, Message = I18n.GetString("MinecraftGameBackup_Connected") };

        private static async Task<MinecraftOnboardingResult> ReadEndpointStatusAsync(CancellationToken token)
        {
            var deadline = Environment.TickCount64 + 6000;
            while (MinecraftInteropService.EndpointStatusKey == "Interop_EndpointOffline" && Environment.TickCount64 < deadline)
                await Task.Delay(150, token);
            return IsKnotLinkConnected ? Connected() : new() { Message = I18n.GetString(MinecraftInteropService.EndpointStatusKey) };
        }

        private sealed class InteractiveExternalInstallerConsent : IPluginPresetConsentBroker
        {
            public ValueTask<bool> ConfirmExternalDownloadAsync(string name, string url, string sha256, CancellationToken cancellationToken)
                => new(MainWindowService.ConfirmAsync(
                    I18n.Format("PluginPreset_ConsentDownloadTitle", name),
                    I18n.Format("PluginPreset_ConsentDownloadContent", url, sha256),
                    I18n.GetString("PluginPreset_ConsentDownloadButton"), cancellationToken));
            public ValueTask<bool> ConfirmExternalLaunchAsync(string name, string localPath, CancellationToken cancellationToken)
                => new(MainWindowService.ConfirmAsync(
                    I18n.Format("PluginPreset_ConsentLaunchTitle", name),
                    I18n.Format("PluginPreset_ConsentLaunchContent", localPath),
                    I18n.GetString("PluginPreset_ConsentLaunchButton"), cancellationToken));
        }
    }
}
