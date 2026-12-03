using FolderRewind.Models;
using System;

namespace FolderRewind.Services.Plugins
{
    /// <summary>
    /// 插件商店列表项（用于 XAML x:DataType）。
    /// </summary>
    public class PluginStoreAssetItem : ObservableObject
    {
        private bool _isBusy;
        private string _status = string.Empty;
        private bool _isInstalled;
        private bool _canEnableNow;
        private bool _requiresRestart;
        private bool _isOperationAllowed = true;

        public string Name { get; set; } = string.Empty;
        public string PluginId { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string DownloadUrl { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public int PluginApiMajor { get; set; }
        public int PluginApiMinor { get; set; }
        public string Channel { get; set; } = string.Empty;
        public string TrustClassification { get; set; } = string.Empty;
        public string[] Architectures { get; set; } = Array.Empty<string>();
        public long SizeBytes { get; set; }
        public long DownloadCount { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
        public string? ReleaseTag { get; set; }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanInstall));
                    OnPropertyChanged(nameof(CanOperate));
                }
            }
        }

        public bool IsOperationAllowed
        {
            get => _isOperationAllowed;
            set
            {
                if (SetProperty(ref _isOperationAllowed, value))
                {
                    OnPropertyChanged(nameof(CanInstall));
                    OnPropertyChanged(nameof(CanOperate));
                }
            }
        }

        private string _displayName = "", _installedVersion = "";
        private bool _enabled;
        public string DisplayName => string.IsNullOrWhiteSpace(_displayName) ? Name : _displayName;
        private bool SameVersion => string.Equals(_installedVersion, Version, StringComparison.Ordinal);
        private bool IsUpdate => FolderRewind.Plugin.Runtime.Packaging.PluginSemanticVersion.TryComparePrecedence(Version, _installedVersion, out var comparison) && comparison > 0;
        public string InstallLabel => I18n.GetString(!IsInstalled ? "PluginStorePage_Install.Content" : SameVersion ? "PluginStore_Reinstall" : IsUpdate ? "PluginStore_Update" : "PluginStore_Older");
        public string VersionSummary => IsInstalled ? I18n.Format("PluginStore_Versions", _installedVersion, Version,
            I18n.GetString(_enabled ? "PluginStore_On" : "PluginStore_Off")) + (SameVersion ? " · " + I18n.GetString("PluginStore_Current") : "")
            : I18n.Format("PluginStore_Version", Version);
        public void RefreshInstallation(FolderRewind.Models.InstalledPluginInfo? installed)
        {
            _displayName = installed?.Name ?? "";
            _installedVersion = installed?.Version ?? "";
            _enabled = installed?.IsEnabled == true;
            IsInstalled = installed is not null;
            RequiresRestart = installed?.RequiresRestart == true;
            CanEnableNow = installed is { IsEnabled: false, RequiresRestart: false };
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(VersionSummary));
            OnPropertyChanged(nameof(InstallLabel));
            OnPropertyChanged(nameof(CanInstall));
        }
        public bool CanOperate => !IsBusy && IsOperationAllowed;
        public bool CanInstall => CanOperate && (!IsInstalled || SameVersion || IsUpdate);

        public bool IsInstalled
        {
            get => _isInstalled;
            set => SetProperty(ref _isInstalled, value);
        }

        public bool CanEnableNow
        {
            get => _canEnableNow;
            set => SetProperty(ref _canEnableNow, value);
        }

        public bool RequiresRestart
        {
            get => _requiresRestart;
            set => SetProperty(ref _requiresRestart, value);
        }

        public string Status
        {
            get => _status;
            set => SetProperty(ref _status, value);
        }

        public string SizeDisplay => SizeBytes <= 0
            ? string.Empty
            : $"{UserDisplayFormatter.Number(SizeBytes / 1024.0 / 1024.0, 2)} MB";

        public string DownloadCountDisplay => DownloadCount <= 0 ? "-" : UserDisplayFormatter.Number(DownloadCount);

        public string UpdatedDisplay => UpdatedAt.HasValue
            ? UserDisplayFormatter.Date(UpdatedAt.Value.LocalDateTime)
            : "-";

        public string FileType => "FRPLUGIN";
    }
}
