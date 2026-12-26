using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FolderRewind.Models
{
    public enum BackupStorageMode { VersionHistory = 0, FolderCopy = 1 }

    /// <summary>
    /// 单个备份配置/任务组 (融合了 MineBackup 的 Config 和 SpecialConfig)
    /// </summary>
    public class BackupConfig : ObservableObject, IJsonOnDeserialized
    {
        void IJsonOnDeserialized.OnDeserialized()
        {
            Archive ??= new ArchiveSettings();
            Archive.ApplyDeserializedInputMigration();
        }
        private string _id = Guid.NewGuid().ToString();
        private string _name = I18n.Format("Config_DefaultBackupName");
        private string _destinationPath = "";
        private BackupStorageMode _storageMode;
        private string _iconGlyph = "\uE8B7"; // 默认文件夹图标
        private string _summaryText = I18n.Format("BackupConfig_DefaultSummary");
        private bool _isEncrypted = false; // 是否为加密配置
        private DiscoveryOrigin? _discoveryOrigin;
        private ConfigKindReference _kind = new();
        private HostConfigOrigin _hostOrigin = new();
        private LegacyConfigPreservation _legacyPreservation = new();
        private string _configRevision = Guid.NewGuid().ToString("N");
        private ArtifactTransformPolicySettings? _artifactTransformPolicy;
        private PersistedConsistencyIntent _consistencyIntent;
        private HistoryRepositoryBinding? _historyRepositoryBinding;

        // 核心路径
        public string Id { get => _id; set => SetProperty(ref _id, value); }
        public string Name { get => _name; set => SetProperty(ref _name, value); }
        public string DestinationPath { get => _destinationPath; set => SetProperty(ref _destinationPath, value); }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public BackupStorageMode StorageMode { get => _storageMode; set => SetProperty(ref _storageMode, value); }
        public string ConfigRevision
        {
            get => _configRevision;
            set => SetProperty(ref _configRevision, string.IsNullOrWhiteSpace(value)
                ? Guid.NewGuid().ToString("N")
                : value.Trim());
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CloudAdoptionPermissionId { get; set; }

        /// <summary>v3 配置身份；显示名称不得作为持久化身份使用。</summary>
        public ConfigKindReference Kind
        {
            get => _kind;
            set => SetProperty(ref _kind, value ?? new ConfigKindReference());
        }

        private IDictionary<string, ProviderStatePayload> _providerStates = new GuardedDictionary<ProviderStatePayload>();
        public IDictionary<string, ProviderStatePayload> ProviderStates { get => _providerStates; set => SetProperty(ref _providerStates, new GuardedDictionary<ProviderStatePayload>(value)); }

        public HostConfigOrigin HostOrigin
        {
            get => _hostOrigin;
            set => SetProperty(ref _hostOrigin, value ?? new HostConfigOrigin());
        }

        public LegacyConfigPreservation LegacyPreservation
        {
            get => _legacyPreservation;
            set => SetProperty(ref _legacyPreservation, value ?? new LegacyConfigPreservation());
        }

        public string RequiredPluginId { get; set; } = string.Empty;

        public ArtifactTransformPolicySettings? ArtifactTransformPolicy
        {
            get => _artifactTransformPolicy;
            set => SetProperty(ref _artifactTransformPolicy, value);
        }

        public PersistedConsistencyIntent ConsistencyIntent
        {
            get => _consistencyIntent;
            set => SetProperty(ref _consistencyIntent, value);
        }

        /// <summary>
        /// 只记录配置已与哪一版 Native History 格式绑定；repository path 由 ConfigId 编码推导，
        /// 不允许把设备路径持久化进配置。
        /// </summary>
        public HistoryRepositoryBinding? HistoryRepositoryBinding
        {
            get => _historyRepositoryBinding;
            set => SetProperty(ref _historyRepositoryBinding, value);
        }

        /// <summary>
        /// 是否为加密配置。加密配置的备份将使用 7-Zip 加密，密码通过 EncryptionService 安全存储。
        /// 密码一旦设置无法更改。
        /// </summary>
        public bool IsEncrypted { get => _isEncrypted; set => SetProperty(ref _isEncrypted, value); }

        public DiscoveryOrigin? DiscoveryOrigin { get => _discoveryOrigin; set => SetProperty(ref _discoveryOrigin, value); }

        // UI 显示用
        public string IconGlyph { get => _iconGlyph; set => SetProperty(ref _iconGlyph, value); }
        [JsonIgnore] // 不需要保存到文件，运行时生成
        public string SummaryText { get => _summaryText; set => SetProperty(ref _summaryText, value); }

        // 源文件夹列表 (替代原有的 RootPath + 扫描逻辑)
        private ObservableCollection<ManagedFolder> _sourceFolders = new GuardedObservableCollection<ManagedFolder>();
        public ObservableCollection<ManagedFolder> SourceFolders { get => _sourceFolders; set => SetProperty(ref _sourceFolders, GuardedObservableCollection<ManagedFolder>.Wrap(value)); }

        // 归档设置
        public ArchiveSettings Archive { get; set; } = new();

        // 自动化与计划 (替代 SpecialConfig 中的 Tasks)
        public AutomationSettings Automation { get; set; } = new();

        // 过滤器 (黑名单/白名单)
        private FilterSettings _Filters = new();
        public FilterSettings Filters { get => _Filters; set => SetProperty(ref _Filters, value); }

        // 备份范围。默认完整范围；插件可以按配置提供“Minecraft 指定区域”等范围策略。
        private BackupScopeSettings _BackupScope = new();
        public BackupScopeSettings BackupScope { get => _BackupScope; set => SetProperty(ref _BackupScope, value); }

        private bool? _minecraftRegionBackupEnabled;
        // A missing value in an older Minecraft project is the migration marker.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? MinecraftRegionBackupEnabled
        {
            get => _minecraftRegionBackupEnabled;
            set => SetProperty(ref _minecraftRegionBackupEnabled, value);
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? MinecraftRegionSelectionResetUtc { get; set; }

        // An empty scope represents an explicit full-scope operation.
        [JsonIgnore]
        internal BackupScopeSettings? OperationBackupScopeOverride { get; set; }

        // 云上传设置（通过外部工具执行）
        public CloudSettings Cloud { get; set; } = new();

    }

    public sealed class HistoryRepositoryBinding
    {
        public int FormatVersion { get; set; }
    }

    /// <summary>
    /// 配置级备份范围设置。
    /// 这里不保存插件全局设置，而是保存“这个配置”选用了哪个插件范围和对应参数。
    /// </summary>
    public class BackupScopeSettings : ObservableObject
    {
        private SpatialScopeSelectionMetadata? _spatialSelection;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SpatialScopeSelectionMetadata? SpatialSelection { get => _spatialSelection; set => SetProperty(ref _spatialSelection, value); }
        private string _ownerId = string.Empty;
        private string _scopeId = string.Empty;
        private IDictionary<string, string> _parameters = new GuardedDictionary<string>();

        public string OwnerId
        {
            get => _ownerId;
            set => SetProperty(ref _ownerId, value?.Trim() ?? string.Empty);
        }

        public string ScopeId
        {
            get => _scopeId;
            set => SetProperty(ref _scopeId, value?.Trim() ?? string.Empty);
        }

        /// <summary>
        /// 插件范围参数。Key 由插件声明，Host 只负责保存和传递。
        /// </summary>
        public IDictionary<string, string> Parameters
        {
            get => _parameters;
            set => SetProperty(ref _parameters, new GuardedDictionary<string>(value));
        }

        [JsonIgnore]
        public bool IsPluginScopeEnabled =>
            !string.IsNullOrWhiteSpace(OwnerId) && !string.IsNullOrWhiteSpace(ScopeId);
    }

    /// <summary>
    /// 被管理的源文件夹
    /// </summary>
    public class ManagedFolder : ObservableObject
    {
        private string _id = Guid.NewGuid().ToString();
        private string _path = "";
        private string _displayName = "";
        private string? _copyFolderName;
        private string _description = "";
        private string? _statusText;
        private string _lastBackupTime;
        private bool _isFavorite;
        private string _coverImagePath = ""; // 对应封面图片路径
        private BackupSourceScope _sourceScope = new();
        private BackupScopeSettings? _backupScopeOverride;
        private BackupScopeSettings? _minecraftRegionSelection;

        public ManagedFolder() : this(I18n.Format("FolderManager_NeverBackedUp"))
        {
        }

        internal ManagedFolder(string lastBackupTime)
        {
            _lastBackupTime = lastBackupTime;
        }

        /// <summary>Null inherits configuration scope; an explicit empty setting disables that plugin scope for this Source.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BackupScopeSettings? BackupScopeOverride
        {
            get => _backupScopeOverride;
            set => SetProperty(ref _backupScopeOverride, value);
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BackupScopeSettings? MinecraftRegionSelection
        {
            get => _minecraftRegionSelection;
            set => SetProperty(ref _minecraftRegionSelection, value);
        }

        // 核心路径
        public string Id
        {
            get => _id;
            set => SetProperty(ref _id, value ?? string.Empty);
        }

        public string Path
        {
            get => _path;
            set
            {
                var safeValue = value ?? string.Empty;
                if (SetProperty(ref _path, safeValue))
                {
                    DiscoveredCoverImagePath = null;
                    OnPropertyChanged(nameof(DefaultCoverImagePath));
                }
                if (string.IsNullOrEmpty(_displayName)) DisplayName = System.IO.Path.GetFileName(safeValue);
            }
        }

        public string DisplayName { get => _displayName; set => SetProperty(ref _displayName, value ?? string.Empty); }

        // 副本槽位在创建时固定，来源显示名或物理路径变更不应搬动已有副本。
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CopyFolderName { get => _copyFolderName; set => SetProperty(ref _copyFolderName, value); }

        public string Description { get => _description; set => SetProperty(ref _description, value ?? string.Empty); }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool HasInitializedDescription { get; set; }

        private string? _discoveredCoverImagePath;

        [JsonIgnore]
        public string? DiscoveredCoverImagePath
        {
            get => _discoveredCoverImagePath;
            set => SetProperty(ref _discoveredCoverImagePath, value);
        }

        public bool IsFavorite { get => _isFavorite; set => SetProperty(ref _isFavorite, value); }

        public string LastBackupTime
        {
            get => _lastBackupTime;
            set
            {
                if (SetProperty(ref _lastBackupTime, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(LastBackupTimeDisplay));
                    OnPropertyChanged(nameof(BackupStatusText));
                }
            }
        }

        [JsonIgnore]
        public string LastBackupTimeDisplay =>
            UserDisplayFormatter.PersistedLocalDateTime(LastBackupTime, "yyyy/MM/dd HH:mm");

        private SourceBackupReceipt? _lastResult;
        [JsonIgnore] internal SourceBackupReceipt? LastResult
        {
            get => _lastResult;
            set
            {
                if (!SetProperty(ref _lastResult, value)) return;
                OnPropertyChanged(nameof(BackupStatusText));
                OnPropertyChanged(nameof(BackupStatusSemantic));
                OnPropertyChanged(nameof(SourceMissing));
            }
        }
        [JsonIgnore] public bool SourceMissing => LastResult is { Outcome: "Missing" } receipt
            && (receipt.SourcePath is null || string.Equals(receipt.SourcePath, Path, StringComparison.OrdinalIgnoreCase));
        [JsonIgnore] public string BackupStatusText => string.IsNullOrWhiteSpace(_statusText)
            ? UserDisplayFormatter.SourceBackupSummary(LastResult?.Outcome, LastResult?.Finished, LastBackupTime, I18n.GetString)
            : _statusText;

        [JsonIgnore] public SemanticStatus BackupStatusSemantic => string.IsNullOrWhiteSpace(_statusText)
            ? LastResult?.Outcome switch
            {
                "Failed" or "Missing" => SemanticStatus.Error,
                "Warning" => SemanticStatus.Warning,
                _ => SemanticStatus.Neutral
            }
            : ExecutionStatus;

        private SemanticStatus _executionStatus = SemanticStatus.Neutral;
        [JsonIgnore] public SemanticStatus ExecutionStatus
        {
            get => _executionStatus;
            set { if (SetProperty(ref _executionStatus, value)) OnPropertyChanged(nameof(BackupStatusSemantic)); }
        }

        [JsonIgnore]
        public string StatusText
        {
            get => _statusText ?? I18n.Format("FolderManager_Status");
            set
            {
                if (!SetProperty(ref _statusText, value ?? string.Empty)) return;
                OnPropertyChanged(nameof(BackupStatusText));
                OnPropertyChanged(nameof(BackupStatusSemantic));
            }
        }

        [JsonIgnore]
        public string? DefaultCoverImagePath => System.IO.Path.IsPathFullyQualified(Path) ? System.IO.Path.Combine(Path, "icon.png") : null;

        public string CoverImagePath { get => _coverImagePath; set => SetProperty(ref _coverImagePath, value ?? string.Empty); }

        /// <summary>
        /// 该来源允许进入备份的最大文件集合。配置过滤器和插件范围只能继续缩小它。
        /// </summary>
        public BackupSourceScope SourceScope
        {
            get => _sourceScope;
            set => SetProperty(ref _sourceScope, value ?? new BackupSourceScope());
        }

        private IDictionary<string, ProviderStatePayload> _providerStates = new GuardedDictionary<ProviderStatePayload>();
        public IDictionary<string, ProviderStatePayload> ProviderStates { get => _providerStates; set => SetProperty(ref _providerStates, new GuardedDictionary<ProviderStatePayload>(value)); }
    }

    public enum BackupDeleteMode
    {
        RecordOnly = 0,
        LocalArchiveOnly = 1,
        LocalArchiveAndRecord = 2
    }

}
