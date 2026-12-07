using CommunityToolkit.Mvvm.Input;
using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.Services.Hotkeys;
using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel;

namespace FolderRewind.ViewModels
{
    public sealed partial class SettingsPageViewModel : ViewModelBase, IDisposable
    {
        public void RefreshCoreValidationState()
        {
            OnPropertyChanged(nameof(IsCoreValidationRunning));
            OnPropertyChanged(nameof(IsCoreValidationIdle));
            OnPropertyChanged(nameof(HasCoreValidationReport));
            OnPropertyChanged(nameof(CoreValidationStatusText));
            OnPropertyChanged(nameof(CoreValidationLastRunText));
            OnPropertyChanged(nameof(CoreValidationLastSummaryText));
        }

        public void RefreshSponsorState()
        {
            RefreshAppearanceSchemeState();
            OnPropertyChanged(nameof(IsSponsorUnlocked));
            OnPropertyChanged(nameof(IsSponsorLocked));
            OnPropertyChanged(nameof(SponsorStatusText));
            OnPropertyChanged(nameof(Settings));
            OnPropertyChanged(nameof(SponsorBackgroundImageOpacityPercent));
            OnPropertyChanged(nameof(SponsorBackgroundOverlayOpacityPercent));
            ClearSponsorBackgroundCommand.NotifyCanExecuteChanged();
            ClearCustomCompletionSoundCommand.NotifyCanExecuteChanged();
        }

        public void RefreshHotkeyBindingsView()
        {
            HotkeyBindingsView.Clear();

            var defs = HotkeyManager.GetDefinitionsSnapshot();
            var overrides = Settings?.Hotkeys?.Bindings ?? new Dictionary<string, string>();

            // 构建纯展示模型，避免页面直接依赖 HotkeyDefinition 内部结构。
            foreach (var def in defs)
            {
                var effective = HotkeyManager.GetEffectiveGestureString(def.Id);
                var hasOverride = overrides.ContainsKey(def.Id);

                var scopeText = def.Scope == HotkeyScope.GlobalHotkey
                    ? I18n.GetString("Hotkeys_Scope_Global")
                    : I18n.GetString("Hotkeys_Scope_Shortcut");

                var ownerText = string.IsNullOrWhiteSpace(def.OwnerPluginId)
                    ? I18n.GetString("Hotkeys_Owner_Core")
                    : I18n.Format("Hotkeys_Owner_Plugin", def.OwnerPluginName ?? def.OwnerPluginId);

                HotkeyBindingsView.Add(new HotkeyBindingItem
                {
                    Id = def.Id,
                    DisplayName = def.DisplayName,
                    Description = def.Description,
                    ScopeText = scopeText,
                    OwnerText = ownerText,
                    CurrentGesture = string.IsNullOrWhiteSpace(effective) ? I18n.GetString("Hotkeys_Unbound") : effective,
                    DefaultGesture = I18n.Format("Hotkeys_Default", string.IsNullOrWhiteSpace(def.DefaultGesture) ? I18n.GetString("Hotkeys_Unbound") : def.DefaultGesture),
                    IsOverridden = hasOverride,
                });
            }
        }

        public HotkeyDefinition? FindHotkeyDefinition(string id)
        {
            return HotkeyManager.GetDefinitionsSnapshot().FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public async Task SetHotkeyOverrideAsync(string hotkeyId, string gesture)
        {
            try { await HotkeyManager.SetGestureOverrideAsync(hotkeyId, gesture); }
            catch (Exception ex) { NotificationService.ShowError(ex.Message); }
            RefreshHotkeyBindingsView();
        }

        public async Task ResetHotkeyOverrideAsync(string hotkeyId)
        {
            try { await HotkeyManager.ResetGestureOverrideAsync(hotkeyId); }
            catch (Exception ex) { NotificationService.ShowError(ex.Message); }
            RefreshHotkeyBindingsView();
        }

        public void UpdateKnotLinkStatus()
        {
            var state = KnotLinkSettingsPolicy.GetStatus(Settings.EnableKnotLink, KnotLinkService.IsInitialized,
                KnotLinkService.IsResponserRunning, KnotLinkService.IsSenderRunning);
            KnotLinkStatus = state switch
            {
                KnotLinkConnectionStatus.Disabled => SemanticStatus.Neutral,
                KnotLinkConnectionStatus.Connected => SemanticStatus.Success,
                KnotLinkConnectionStatus.Failed => SemanticStatus.Error,
                _ => SemanticStatus.Warning
            };
            KnotLinkStatusMessage = state switch
            {
                KnotLinkConnectionStatus.Disabled => I18n.GetString("SettingsPage_KnotLinkStatus_Disabled"),
                KnotLinkConnectionStatus.Connected => I18n.GetString("SettingsPage_KnotLinkStatus_Connected"),
                KnotLinkConnectionStatus.Failed => I18n.GetString("SettingsPage_KnotLinkStatus_InitFailed"),
                KnotLinkConnectionStatus.Partial => I18n.Format("SettingsPage_KnotLinkStatus_Partial",
                    KnotLinkService.IsResponserRunning ? "✓" : "✗", KnotLinkService.IsSenderRunning ? "✓" : "✗"),
                _ => I18n.GetString("SettingsPage_KnotLinkStatus_NotInitialized")
            };
            if (state != KnotLinkConnectionStatus.Disabled)
                KnotLinkStatusMessage += Environment.NewLine + I18n.GetString(MinecraftInteropService.EndpointStatusKey);
        }


        private void HotkeyManager_DefinitionsChanged(object? sender, EventArgs e)
        {
            if (!_active || !_initializedSections.Contains(SettingsSection.Hotkeys)) return;
            EnqueuePresentationUpdate(RefreshHotkeyBindingsView);
        }

        private void CoreFeatureValidationService_StateChanged()
        {
            EnqueuePresentationUpdate(RefreshCoreValidationState);
        }

        private void SponsorService_StateChanged()
        {
            EnqueuePresentationUpdate(RefreshSponsorState);
        }

        private void EnqueuePresentationUpdate(Action update)
        {
            var generation = _presentationGeneration;
            EnqueueOnUiThread(() =>
            {
                if (_active && generation == _presentationGeneration) update();
            });
        }
    }
}
