using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.Configuration;
using Microsoft.UI.Windowing;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics;

namespace FolderRewind.Services
{
    /// <summary>
    /// 应用配置（config.json）的加载、规范化、原子持久化与恢复模式管理。
    /// 恢复模式（Recovery Center）下所有写操作被拒绝，直至用户处理完损坏的配置文件。
    /// </summary>
    public static partial class ConfigService
    {
        #region 常量与状态

        private const string ConfigFileName = "config.json";
        private const double DefaultStartupWidth = 1300d;
        private const double DefaultStartupHeight = 900d;
        private const double StartupWorkAreaRatio = 0.9d;
        // 配置目录统一交给 GetWritableAppDataDir 决策，避免在不同发布形态下写到无权限位置。
        private static string ConfigPath => Path.Combine(AppRuntimeInfo.WritableAppDataBaseDirectory, "FolderRewind", ConfigFileName);

        private static bool _initialized;
        private static readonly ConfigWriteCoordinator ConfigWriter = new(WriteSnapshotAsync, PublishSaved);
        private static readonly ConfigSnapshotCoordinator<AppConfig> SnapshotRequests = new(
            UiDispatcherService.Post, CaptureDetachedSnapshot,
            (snapshot, publish) => ConfigWriter.EnqueueAsync(() => SerializeConfig(snapshot), publish));

        public static event Action? Saved;

        private static AppConfig _currentConfig = new();
        public static AppConfig CurrentConfig
        {
            get => _currentConfig;
            private set { lock (ConfigMutationProtection.Sync) { ConfigMutationProtection.RequireWritable(_currentConfig); _currentConfig = value; } }
        }

        public static bool IsRecoveryMode { get; private set; }

        public static ConfigRecoveryDiagnostic? RecoveryDiagnostic { get; private set; }

        public static string ConfigFilePath => ConfigPath;

        public static string ConfigDirectory => Path.GetDirectoryName(ConfigPath)!;

        internal static string CredentialsDirectory => Path.Combine(ConfigDirectory, "credentials");
        internal static string RcloneConnectionsDirectory => Path.Combine(CredentialsDirectory, "rclone");
        internal static string RcloneTasksDirectory => Path.Combine(CredentialsDirectory, "rclone-tasks");

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        #endregion

        #region 路径与默认值

        public static string GetRecommendedDefaultBackupRootPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FolderRewind-Backup");
        }

        public static string GetRecommendedDefaultCloudRemoteBasePath()
        {
            var configured = CurrentConfig.GlobalSettings.DefaultCloudRemoteBasePath.Trim();
            return string.IsNullOrWhiteSpace(configured)
                ? "remote:FolderRewind"
                : configured;
        }

        public static string BuildDefaultDestinationPath(string? configName)
        {
            var safeName = MakeSafeFolderName(configName);
            var root = string.IsNullOrWhiteSpace(CurrentConfig.GlobalSettings.DefaultBackupRootPath)
                ? GetRecommendedDefaultBackupRootPath()
                : CurrentConfig.GlobalSettings.DefaultBackupRootPath;
            return Path.Combine(root, safeName);
        }

        #endregion

        #region 初始化与规范化

        /// <summary>
        /// 初始化配置服务，加载或创建默认配置
        /// </summary>
        private static ConfigImportTransactionStore ImportStore => new(ConfigPath);
        public static ConfigImportResult PendingImport => ImportStore.Result;

        public static void Initialize()
        {
            if (_initialized) return;
            var activating = false;
            try
            {
                activating = ImportStore.BeginActivation(ValidateMigrationActivationPayload);
                InitializeCore(deferMachineBindings: activating);
                if (activating)
                {
                    if (IsRecoveryMode) throw new InvalidDataException("Imported configuration entered recovery mode.");
                    ImportStore.CommitActivation();
                }
            }
            catch (Exception error)
            {
                try
                {
                    if (activating) ImportStore.Rollback(error.Message);
                    else if (ImportStore.Result.Status == ConfigImportStatus.Activating) throw;
                    _initialized = false;
                    InitializeCore();
                }
                catch (Exception recoveryError)
                {
                    EnterRecoveryMode(new ConfigRecoveryDiagnostic("config_import_recovery_failed",
                        recoveryError.Message, ConfigPath, null));
                }
                LogService.LogError("Configuration import activation failed.", nameof(ConfigService), error);
            }
            if (activating && _initialized && !IsRecoveryMode && ImportStore.Result.Status == ConfigImportStatus.Applied)
            {
                try { RegisterRcloneCredentialMigrations(); }
                catch (Exception error) { LogService.LogError("Imported cloud credentials require setup.", nameof(ConfigService), error); }
            }
            if (_initialized && !IsRecoveryMode)
                foreach (var adopted in CurrentConfig.BackupConfigs.Where(config => config.CloudAdoptionPermissionId is not null))
                    try { CloudAdoptionService.ReconcileActive(adopted); }
                    catch (Exception error) { LogService.LogError("Cloud adoption needs local recovery.", nameof(ConfigService), error); }
        }

        private static void InitializeCore(bool deferMachineBindings = false)
        {
            if (_initialized) return;

            IsRecoveryMode = false;
            RecoveryDiagnostic = null;
            bool createdDefault = false;
            var preparation = CreateMigrationService().Prepare(ConfigPath);
            AppConfig config;
            if (preparation.Status == ConfigFilePreparationStatus.RecoveryRequired)
            {
                EnterRecoveryMode(preparation.Diagnostic);
                return;
            }

            if (preparation.Status == ConfigFilePreparationStatus.Missing)
            {
                createdDefault = true;
                config = CreateDefaultConfig();
            }
            else
            {
                try
                {
                    config = DeserializeConfig(preparation.Utf8Json!);
                }
                catch (Exception ex)
                {
                    EnterRecoveryMode(new ConfigRecoveryDiagnostic(
                        "config_host_deserialization_failed",
                        ex.Message,
                        ConfigPath,
                        preparation.RecoveryCopyPath));
                    return;
                }
            }

            // A previous version could have staged a portable snapshot before this upgrade.
            if (deferMachineBindings)
            {
                config.GlobalSettings.SponsorEntitlementCached = false;
                config.GlobalSettings.SponsorEntitlementLastVerifiedUtc = default;
            }
            var originalLanguage = config.GlobalSettings.Language;
            NormalizeConfig(config);
            PrepareCurrentSchemaPersistence(config);
            var languageNormalized = !string.Equals(
                originalLanguage,
                config.GlobalSettings.Language,
                StringComparison.Ordinal);

            var regionsMigrated = ConfigPersistencePolicy.ResetLegacyMinecraftRegions(config, DateTimeOffset.UtcNow);
            if (regionsMigrated)
            {
                var saveResult = ConfigWriter.EnqueueAsync(() => SerializeConfig(config), publishSavedEvent: false)
                    .GetAwaiter().GetResult();
                if (!saveResult.Success)
                {
                    EnterRecoveryMode(new ConfigRecoveryDiagnostic("config_minecraft_region_migration_failed",
                        saveResult.ErrorMessage, ConfigPath, preparation.RecoveryCopyPath));
                    return;
                }
            }

            CurrentConfig = config;
            ApplyLogSettings(config.GlobalSettings);
            _initialized = true;

            if (!deferMachineBindings) RegisterRcloneCredentialMigrations();

            if (!regionsMigrated && (createdDefault || languageNormalized))
            {
                var saveResult = SaveWithResult(publishSavedEvent: false);
                if (!saveResult.Success)
                {
                    LogService.LogWarning(
                        $"[Config] Failed to persist normalized startup configuration: {saveResult.ErrorMessage}",
                        "ConfigService");
                }
                else if (languageNormalized)
                {
                    LogService.LogInfo(
                        $"[Config] Language setting normalized to '{config.GlobalSettings.Language}'.",
                        "ConfigService");
                }
            }
        }

        private static ConfigFileMigrationService CreateMigrationService()
            => new(payloadValidator: ValidateHostPayload);

        private static string? ValidateHostPayload(byte[] utf8Json)
        {
            try
            {
                var config = DeserializeConfig(utf8Json);
                NormalizeConfig(config);
                PrepareCurrentSchemaPersistence(config);
                return null;
            }
            catch (Exception ex)
            {
                return $"Host configuration model rejected the document: {ex.Message}";
            }
        }

        private static AppConfig DeserializeConfig(byte[] utf8Json)
        {
            var config = JsonSerializer.Deserialize(utf8Json, AppJsonContext.Default.AppConfig)
                ?? throw new InvalidDataException("The configuration deserialized to null.");
            if (config.SchemaVersion != ConfigSchema.CurrentVersion)
            {
                throw new InvalidDataException(
                    $"Expected configuration schema {ConfigSchema.CurrentVersion}, got {config.SchemaVersion}.");
            }

            return config;
        }

        /// <summary>
        /// 进入恢复模式：丢弃问题配置改用空默认值，记录诊断信息供恢复中心展示；
        /// 恢复模式下配置写入被禁用，避免覆盖可能尚可抢救的文件。
        /// </summary>
        private static void EnterRecoveryMode(ConfigRecoveryDiagnostic? diagnostic)
        {
            CurrentConfig = new AppConfig();
            ApplyLogSettings(CurrentConfig.GlobalSettings);
            RecoveryDiagnostic = diagnostic ?? new ConfigRecoveryDiagnostic(
                "config_recovery_required",
                "The configuration could not be loaded safely.",
                ConfigPath);
            IsRecoveryMode = true;
            _initialized = true;
            LogService.LogError(
                $"[Config] Recovery Center required: {RecoveryDiagnostic.Code}: {RecoveryDiagnostic.Message}",
                "ConfigService");
        }

        private static AppConfig CreateDefaultConfig()
        {
            var config = new AppConfig();
            var settings = config.GlobalSettings;
            settings.SevenZipPath = "7za.exe";
            settings.DefaultBackupRootPath = GetRecommendedDefaultBackupRootPath();
            settings.DefaultCloudRemoteBasePath = "remote:FolderRewind";

            try
            {
                var (startupWidth, startupHeight) = GetRecommendedStartupWindowSize();
                settings.StartupWidth = startupWidth;
                settings.StartupHeight = startupHeight;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Default config initialization fallback: {ex.Message}");
                LogService.Log($"Default config initialization fallback: {ex.Message}");
            }

            // Fresh installations begin with the scene chooser; do not create an empty sample project.
            // Existing projects, including older empty samples, are kept by normal loading/migration.
            return config;
        }

        private static System.Collections.ObjectModel.ObservableCollection<string> NormalizeStrings(
            System.Collections.ObjectModel.ObservableCollection<string>? values, bool paths)
            => ConfigPersistencePolicy.NormalizeStrings(values, paths);

        internal static void NormalizeSourceScopeForPersistence(BackupSourceScope scope)
            => ConfigPersistencePolicy.NormalizeSourceScopeForPersistence(scope);

        /// <summary>
        /// 配置规范化：补全全局设置默认值、各备份配置的自动化/源范围/发现来源基线/
        /// 云同步设置，以及备份预设的 ID 与规则字段。仅修补字段，不改用户已有取值。
        /// </summary>
        private static void NormalizeConfig(AppConfig config)
        {
            NormalizeGlobalSettings(config.GlobalSettings);
            string defaultRemoteBasePath = config.GlobalSettings.DefaultCloudRemoteBasePath;

            foreach (var backupConfig in config.BackupConfigs)
            {
                if (backupConfig == null) continue;

                backupConfig.Automation.Normalize(backupConfig.SourceFolders);
                foreach (var folder in backupConfig.SourceFolders.Where(folder => folder != null))
                {
                    folder.SourceScope ??= new BackupSourceScope();
                    NormalizeSourceScopeForPersistence(folder.SourceScope);
                }
                if (backupConfig.DiscoveryOrigin != null)
                {
                    backupConfig.DiscoveryOrigin.Identity ??= new DiscoverySetIdentity();
                    backupConfig.DiscoveryOrigin.Identity.ProviderId = backupConfig.DiscoveryOrigin.Identity.ProviderId?.Trim() ?? string.Empty;
                    backupConfig.DiscoveryOrigin.Identity.DefinitionId = backupConfig.DiscoveryOrigin.Identity.DefinitionId?.Trim() ?? string.Empty;
                    backupConfig.DiscoveryOrigin.Identity.SetId = backupConfig.DiscoveryOrigin.Identity.SetId?.Trim() ?? string.Empty;
                    var externalIds = backupConfig.DiscoveryOrigin.Identity.ExternalIds;
                    if (externalIds is null || !Equals(externalIds.Comparer, StringComparer.OrdinalIgnoreCase))
                        backupConfig.DiscoveryOrigin.Identity.ExternalIds = new Dictionary<string, string>(externalIds ?? [], StringComparer.OrdinalIgnoreCase);
                    backupConfig.DiscoveryOrigin.ReviewedBaseline ??= new ReviewedDiscoveryBaseline();
                    foreach (var source in backupConfig.DiscoveryOrigin.ReviewedBaseline.Sources)
                    {
                        source.NormalizedRootPath = source.NormalizedRootPath?.Trim() ?? string.Empty;
                        source.IncludePatterns = NormalizeStrings(source.IncludePatterns, paths: true);
                        source.ResourceIds = NormalizeStrings(source.ResourceIds, paths: false);
                    }
                }
                NormalizeBackupScope(backupConfig.BackupScope);
                NormalizeCloudSettings(backupConfig.Cloud, defaultRemoteBasePath);
            }

            foreach (var template in config.BackupPresets)
            {
                if (template == null) continue;

                if (string.IsNullOrWhiteSpace(template.Id))
                    template.Id = Guid.NewGuid().ToString("N");
                if (string.IsNullOrWhiteSpace(template.ShareId))
                    template.ShareId = Guid.NewGuid().ToString("N");

                template.ShareCode = template.ShareCode.Trim().ToUpperInvariant();
                template.GameName = template.GameName.Trim();
                template.Automation.Normalize();
                NormalizeBackupScope(template.BackupScope);
                NormalizeCloudSettings(template.Cloud, defaultRemoteBasePath);
                template.NormalizeDiscoverySources();

                foreach (var rule in template.PathRules)
                {
                    if (rule != null && string.IsNullOrWhiteSpace(rule.Id))
                        rule.Id = Guid.NewGuid().ToString("N");
                }
            }
            CloudConnectionCatalog.MigrateLegacy(config);
        }

        /// <summary>
        /// 为按当前 Schema 持久化做准备：盖版本戳、清理已迁移到强类型字段的旧
        /// SchemaExtensions 键、给缺失 ConfigKind 的配置/预设补核心默认 Kind、
        /// 重新生成重复或非法的文件夹 ID、补配置修订号与提供者状态字典。
        /// </summary>
        private static void PrepareCurrentSchemaPersistence(AppConfig config, bool repairSourceIdentities = true)
        {
            // Loading/import may migrate old identities. Ordinary saves must never rename a Source.
            ConfigPersistencePolicy.PrepareSourceIdentities(config, repairSourceIdentities);
            config.SchemaVersion = ConfigSchema.CurrentVersion;
            config.SchemaExtensions ??= new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            RemoveLegacyExtensions(config.GlobalSettings, "FontFamily", "GitHubOAuthClientId", "HasShownFirstLaunchGuide");

            var pluginSettings = config.GlobalSettings.Plugins;
            RemoveLegacyExtensions(pluginSettings, "Enabled", "PluginEnabled", "PluginSettings", "StoreRepo");

            foreach (var backupConfig in config.BackupConfigs.Where(static item => item != null))
            {
                RemoveLegacyExtensions(backupConfig, "ConfigType", "ExtendedProperties");
                RemoveLegacyExtensions(backupConfig.Cloud, "SyncHistoryAfterUpload");
                if (string.IsNullOrWhiteSpace(backupConfig.Kind.OwnerId)
                    || string.IsNullOrWhiteSpace(backupConfig.Kind.KindId))
                {
                    backupConfig.Kind = new ConfigKindReference
                    {
                        OwnerId = ConfigSchema.CoreOwnerId,
                        KindId = ConfigSchema.CoreDefaultKindId
                    };
                }

                backupConfig.ProviderStates ??= new Dictionary<string, ProviderStatePayload>(StringComparer.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(backupConfig.ConfigRevision))
                {
                    backupConfig.ConfigRevision = Guid.NewGuid().ToString("N");
                }
                if (!repairSourceIdentities && MinecraftRegionBackupPolicy.AppliesTo(backupConfig))
                    backupConfig.MinecraftRegionBackupEnabled ??= false;
                if (backupConfig.ArtifactTransformPolicy is not null)
                {
                    backupConfig.ArtifactTransformPolicy.Transformer ??= new ArtifactTransformerReference();
                    var parameters = backupConfig.ArtifactTransformPolicy.Parameters;
                    if (parameters is null || !Equals(parameters.Comparer, StringComparer.Ordinal))
                        backupConfig.ArtifactTransformPolicy.Parameters = new Dictionary<string, JsonElement>(parameters ?? [], StringComparer.Ordinal);
                }
                RemoveLegacyExtensions(backupConfig.BackupScope, "PluginScopeId");

                foreach (var folder in backupConfig.SourceFolders.Where(static item => item != null))
                {
                    folder.ProviderStates ??= new Dictionary<string, ProviderStatePayload>(StringComparer.OrdinalIgnoreCase);
                }
            }

            foreach (var preset in config.BackupPresets.Where(static item => item != null))
            {
                preset.SchemaVersion = ConfigSchema.CurrentVersion;
                RemoveLegacyExtensions(preset, "BaseConfigType");
                RemoveLegacyExtensions(preset.Cloud, "SyncHistoryAfterUpload");
                if (string.IsNullOrWhiteSpace(preset.Kind.OwnerId)
                    || string.IsNullOrWhiteSpace(preset.Kind.KindId))
                {
                    preset.Kind = new ConfigKindReference
                    {
                        OwnerId = ConfigSchema.CoreOwnerId,
                        KindId = ConfigSchema.CoreDefaultKindId
                    };
                }

                preset.ProviderDefaults ??= new Dictionary<string, PresetProviderDefaults>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static void RemoveLegacyExtensions(ObservableObject value, params string[] names)
        {
            if (value.SchemaExtensions.Count == 0) return;
            foreach (var key in value.SchemaExtensions.Keys.Where(key =>
                         names.Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray())
            {
                value.SchemaExtensions.Remove(key);
            }
        }

        private static (double Width, double Height) GetRecommendedStartupWindowSize()
        {
            var scale = GetSystemDpiScale();
            var width = DefaultStartupWidth * scale;
            var height = DefaultStartupHeight * scale;

            try
            {
                var workArea = DisplayArea.Primary.WorkArea;
                if (workArea.Width > 0)
                {
                    width = Math.Min(width, workArea.Width * StartupWorkAreaRatio);
                }

                if (workArea.Height > 0)
                {
                    height = Math.Min(height, workArea.Height * StartupWorkAreaRatio);
                }
            }
            catch
            {
            }

            return (
                Math.Clamp(width, 640, 3840),
                Math.Clamp(height, 480, 2160));
        }

        private static double GetSystemDpiScale()
        {
            try
            {
                var dpi = GetDpiForSystem();
                return dpi > 0 ? Math.Max(1d, dpi / 96d) : 1d;
            }
            catch
            {
                return 1d;
            }
        }

        private static void NormalizeCloudSettings(CloudSettings cloud, string defaultRemoteBasePath)
        {
            cloud.RcloneConfigPath = cloud.RcloneConfigPath?.Trim() ?? string.Empty;
            cloud.LocalOpenListServiceUri = cloud.LocalOpenListServiceUri?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(cloud.ExecutablePath))
                cloud.ExecutablePath = "rclone.exe";

            if (string.IsNullOrWhiteSpace(cloud.RemoteBasePath))
                cloud.RemoteBasePath = defaultRemoteBasePath;

            if (cloud.TimeoutSeconds <= 0)
                cloud.TimeoutSeconds = 600;

            if (cloud.RetryCount < 0)
                cloud.RetryCount = 0;

            if (string.IsNullOrWhiteSpace(cloud.ArgumentsTemplate) && cloud.CommandMode == CloudCommandMode.Rclone)
            {
                cloud.ArgumentsTemplate = cloud.TemplateKind == CloudTemplateKind.UploadBackupDirectory
                    ? "copy \"{BackupSubDir}\" \"{RemoteBasePath}/{ConfigName}/{FolderName}\""
                    : "copyto \"{ArchiveFilePath}\" \"{RemoteBasePath}/{ConfigName}/{FolderName}/{ArchiveFileName}\"";
            }
        }

        private static void NormalizeBackupScope(BackupScopeSettings scope)
        {
            scope.OwnerId = scope.OwnerId?.Trim() ?? string.Empty;
            scope.ScopeId = scope.ScopeId?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(scope.OwnerId) || string.IsNullOrWhiteSpace(scope.ScopeId))
            {
                scope.OwnerId = string.Empty;
                scope.ScopeId = string.Empty;
            }
            scope.Parameters ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        #endregion

        #region 持久化与重载

        /// <summary>
        /// 同步兼容入口，仅供启动及尚未迁移的插件事务使用；交互调用应使用 SaveAsync。
        /// </summary>
        public static ConfigSaveResult SaveWithResult(bool publishSavedEvent = true)
        {
            if (IsRecoveryMode)
            {
                return new ConfigSaveResult
                {
                    Success = false,
                    ErrorMessage = "Configuration writes are disabled while Recovery Center is active."
                };
            }

            try
            {
                var result = UiDispatcherService.RunOnUiAsync(() =>
                {
                    SnapshotRequests.Drain();
                    var snapshot = CaptureDetachedSnapshot();
                    return ConfigWriter.EnqueueAsync(() => SerializeConfig(snapshot), publishSavedEvent);
                }).ConfigureAwait(false).GetAwaiter().GetResult();
                return ReportSaveResult(result);
            }
            catch (Exception ex)
            {
                return ReportSaveResult(SaveFailure(ex));
            }
        }

        public static async Task<ConfigSaveResult> SaveAsync(
            bool publishSavedEvent = true,
            CancellationToken cancellationToken = default)
        {
            if (IsRecoveryMode)
            {
                return RecoveryModeSaveFailure();
            }

            try
            {
                return ReportSaveResult(await SnapshotRequests.EnqueueAsync(null, publishSavedEvent, cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ReportSaveResult(SaveFailure(ex));
            }
        }

        public static async Task<ConfigSaveResult> UpdateAndSaveAsync(
            Action<AppConfig> mutation,
            bool publishSavedEvent = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(mutation);
            if (IsRecoveryMode)
            {
                return RecoveryModeSaveFailure();
            }

            try
            {
                var result = await UiDispatcherService.RunOnUiAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    mutation(CurrentConfig);
                    return SnapshotRequests.EnqueueAsync(null, publishSavedEvent, cancellationToken);
                }).ConfigureAwait(false);
                return ReportSaveResult(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ReportSaveResult(SaveFailure(ex));
            }
        }

        public static async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            await UiDispatcherService.RunOnUiAsync(SnapshotRequests.Drain).ConfigureAwait(false);
            await ConfigWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        internal static async Task SealForExitAsync()
        {
            if (!IsRecoveryMode)
            {
                var saved = await SaveAsync(publishSavedEvent: false);
                if (!saved.Success) throw new IOException(saved.ErrorMessage, saved.Exception);
            }
            // Completing the channel drains accepted snapshots and rejects late
            // background requests before the process releases its instance lock.
            await UiDispatcherService.RunOnUiAsync(SnapshotRequests.Seal).ConfigureAwait(false);
            await ConfigWriter.DisposeAsync();
        }

        private static AppConfig CaptureDetachedSnapshot()
        {
#if PERFORMANCE_UI_PROFILING
            using var captureProfile = Development.PerformanceUiProfiling.Measure("Config.Capture.Total");
#endif
            if (IsRecoveryMode) throw new InvalidOperationException("Configuration writes are disabled during recovery.");
            // Validate on the UI owner before normalization can mutate any live fields.
            ConfigPersistencePolicy.PrepareSourceIdentities(CurrentConfig, repair: false);
#if PERFORMANCE_UI_PROFILING
            using (Development.PerformanceUiProfiling.Measure("Config.Normalize"))
#endif
            NormalizeConfig(CurrentConfig);
#if PERFORMANCE_UI_PROFILING
            using (Development.PerformanceUiProfiling.Measure("Config.PrepareSchemaOne"))
#endif
            PrepareCurrentSchemaPersistence(CurrentConfig, repairSourceIdentities: false);
#if PERFORMANCE_UI_PROFILING
            using (Development.PerformanceUiProfiling.Measure("Config.Copy"))
#endif
            return ConfigSnapshotMapper.Copy(CurrentConfig);
        }

        private static Task WriteSnapshotAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
        {
#if CONFIGURATION_REPAIR_ACCEPTANCE
            return Development.ConfigurationRepairAcceptance.WriteSnapshotAsync(payload, cancellationToken,
                () => WriteSnapshotCoreAsync(payload, cancellationToken));
#else
            return WriteSnapshotCoreAsync(payload, cancellationToken);
#endif
        }

        private static Task WriteSnapshotCoreAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            => AtomicFileService.WriteAsync(
                ConfigPath,
                (stream, token) => stream.WriteAsync(payload, token).AsTask(),
                cancellationToken);

        private static ConfigSaveResult RecoveryModeSaveFailure()
            => new()
            {
                Success = false,
                ErrorMessage = "Configuration writes are disabled while Recovery Center is active."
            };

        private static ConfigSaveResult SaveFailure(Exception exception)
            => new()
            {
                Success = false,
                ErrorMessage = exception is ConfigSourceIdentityException identity
                    ? I18n.GetString(identity.Duplicate ? "Config_SourceIdDuplicate" : "Config_SourceIdInvalid")
                    : exception.Message,
                Exception = exception
            };

        internal static void PublishSaved()
            => UiDispatcherService.Enqueue(() => Saved?.Invoke());

        public static bool Reload()
        {
            _initialized = false;
            Initialize();
            return _initialized && !IsRecoveryMode;
        }

        #endregion

        #region 配置文件访问

        public static void OpenConfigFolder()
        {
            try
            {
                if (!Directory.Exists(ConfigDirectory))
                {
                    if (IsRecoveryMode) return;
                    Directory.CreateDirectory(ConfigDirectory);
                }
                if (!ShellPathService.TryOpenPath(ConfigDirectory, out var openError))
                {
                    LogService.Log(I18n.Format("Config_OpenConfigDirFailed", openError ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                LogService.Log(I18n.Format("Config_OpenConfigDirFailed", ex.Message));
            }
        }

        public static async Task OpenConfigFileAsync()
        {
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    if (IsRecoveryMode) return;
                    var saved = await SaveAsync();
                    if (!saved.Success)
                    {
                        LogService.Log(I18n.Format("Config_SaveFailed", saved.ErrorMessage));
                        return;
                    }
                }
                if (!ShellPathService.TryOpenPath(ConfigPath, out var openError))
                {
                    LogService.Log(I18n.Format("Config_OpenConfigFileFailed", openError ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                LogService.Log(I18n.Format("Config_OpenConfigFileFailed", ex.Message));
            }
        }

        #endregion

        #region 导入导出

        /// <summary>
        /// 导出当前配置到指定路径
        /// </summary>
        public static bool ExportConfig(string destPath)
        {
            if (IsRecoveryMode)
            {
                return ExportRecoverySource(destPath);
            }

            try
            {
                var portable = JsonCloneService.Clone(CurrentConfig, AppJsonContext.Default.AppConfig, I18n.GetString("Common_Failed"));
                RemoveOnboardingMachineBindings(portable);
                NormalizeConfig(portable);
                PrepareCurrentSchemaPersistence(portable);
                AtomicFileService.Write(
                    destPath,
                    stream => JsonSerializer.Serialize(
                        stream,
                        portable,
                        AppJsonContext.Default.AppConfig));
                LogService.Log(I18n.Format("Config_ExportSuccess", destPath));
                return true;
            }
            catch (Exception ex)
            {
                LogService.Log(I18n.Format("Config_ExportFailed", ex.Message));
                return false;
            }
        }

        /// <summary>
        /// 准备配置候选文件，重启后在服务初始化前切换
        /// </summary>
        /// <remarks>
        /// 双重校验：导入文档先过文档门（迁移/校验），规范化后再序列化并重新过门。
        /// 准备阶段不修改活动配置；启动切换使用安全副本、回读验证和统一回滚。
        /// </remarks>
        public static async Task<ConfigImportResult> StageConfigImportAsync(string sourcePath,
            CancellationToken cancellationToken = default, string? expectedSourceSha256 = null,
            ConfigImportMode mode = ConfigImportMode.CrossDevice)
        {
            if (IsRecoveryMode) return new(ConfigImportStatus.Failed, "Configuration recovery must be completed first.");
            try
            {
                var sourceBytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken).ConfigureAwait(false);
                if (expectedSourceSha256 is not null && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sourceBytes)) != expectedSourceSha256)
                    throw new InvalidDataException("Configuration changed after preview. Select the file again.");
                var target = mode == ConfigImportMode.LocalRestore
                    ? await UiDispatcherService.RunOnUiAsync(() => Task.FromResult(ConfigSnapshotMapper.Copy(CurrentConfig))).ConfigureAwait(false) : null;
                var imported = PrepareImportedConfig(sourceBytes, mode, target);
                cancellationToken.ThrowIfCancellationRequested();
                return ImportStore.Stage(SerializeConfig(imported), ValidateHostPayload, imported.BackupConfigs.Select(p => p.Id).ToArray(), mode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                LogService.LogError("Configuration import preparation failed.", nameof(ConfigService), error);
                return new(ConfigImportStatus.Failed, error.Message);
            }
        }

        internal static async Task<(AppConfig Config, string Sha256)> PreviewConfigImportAsync(string path, ConfigImportMode mode = ConfigImportMode.CrossDevice)
        {
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var target = mode == ConfigImportMode.LocalRestore
                ? await UiDispatcherService.RunOnUiAsync(() => Task.FromResult(ConfigSnapshotMapper.Copy(CurrentConfig))).ConfigureAwait(false) : null;
            return (PrepareImportedConfig(bytes, mode, target), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
        }

        internal static AppConfig PrepareImportedConfig(byte[] sourceBytes, ConfigImportMode mode = ConfigImportMode.CrossDevice,
            AppConfig? targetSnapshot = null, IReadOnlySet<History.Domain.HistoryConfigId>? migrationProjects = null)
        {
            var gate = new ConfigDocumentGate().Prepare(sourceBytes);
            if (!gate.IsReady || gate.Utf8Json is null)
                throw new InvalidDataException($"{gate.DiagnosticCode}: {gate.DiagnosticMessage}");
            var imported = DeserializeConfig(gate.Utf8Json);
            if (migrationProjects is not null)
            {
                var chosen = imported.BackupConfigs.Where(c => migrationProjects.Contains(new(c.Id))).ToArray();
                if (chosen.Length != migrationProjects.Count)
                    throw new InvalidDataException("Migration configuration does not contain the selected identities.");
                imported.BackupConfigs.Clear();
                foreach (var project in chosen) imported.BackupConfigs.Add(project);
                FilterMigrationCloudConnections(imported);
            }
            RemoveOnboardingMachineBindings(imported);
            NormalizeConfig(imported);
            PrepareCurrentSchemaPersistence(imported);
            ConfigPersistencePolicy.ResetLegacyMinecraftRegions(imported, DateTimeOffset.UtcNow);
            if (mode == ConfigImportMode.LocalRestore)
            {
                var target = targetSnapshot ?? throw new InvalidOperationException("Local restore requires a detached target configuration snapshot.");
                imported.GlobalSettings.OpenListRuntime = target.GlobalSettings.OpenListRuntime;
                imported.GlobalSettings.RcloneExecutablePath = target.GlobalSettings.RcloneExecutablePath;
                foreach (var project in imported.BackupConfigs)
                {
                    // A cleared invalid migration binding must not be resurrected from local defaults.
                    if (migrationProjects is not null && string.IsNullOrWhiteSpace(project.Cloud.ConnectionProfileId)) continue;
                    var importedRemoteRoot = CloudConnectionCatalog.RemoteRoot(imported, project);
                    if (project.Cloud.CommandMode == CloudCommandMode.Rclone && string.IsNullOrWhiteSpace(project.Cloud.ConnectionProfileId))
                    {
                        // Scrubbing machine credentials leaves old inline imports without a profile.
                        // Interpret only their remote identity here; credentials must come from the target.
                        try
                        {
                            var (remote, suffix) = CloudRemotePath.Split(project.Cloud.RemoteBasePath);
                            importedRemoteRoot = remote + ":" + suffix;
                        }
                        catch (InvalidDataException) { continue; }
                    }
                    var existing = target.BackupConfigs.FirstOrDefault(c => new History.Domain.HistoryConfigId(c.Id).Matches(project.Id));
                    if (string.IsNullOrEmpty(importedRemoteRoot) || existing is null || existing.Cloud.CommandMode != project.Cloud.CommandMode
                        || CloudConnectionCatalog.RemoteRoot(target, existing) != importedRemoteRoot) continue;
                    if (migrationProjects is not null)
                    {
                        var importedProfile = imported.CloudConnections.SingleOrDefault(p => p.Id == project.Cloud.ConnectionProfileId);
                        var targetProfile = target.CloudConnections.SingleOrDefault(p => p.Id == existing.Cloud.ConnectionProfileId);
                        if (importedProfile is null || targetProfile is null) continue;
                        var portableImported = ConfigSnapshotMapper.Copy(importedProfile);
                        var portableTarget = ConfigSnapshotMapper.Copy(targetProfile);
                        RemoveOnboardingMachineBindings(portableImported);
                        RemoveOnboardingMachineBindings(portableTarget);
                        if (!SameMigrationCloudProfile(portableImported, portableTarget)) continue;
                    }
                    // Machine bindings come exclusively from the target installation.
                    if (target.CloudConnections.SingleOrDefault(p => p.Id == existing.Cloud.ConnectionProfileId) is { } localProfile
                        && localProfile.RemoteName + ":" + existing.Cloud.RemotePathSuffix == importedRemoteRoot)
                    {
                        var placeholder = imported.CloudConnections.SingleOrDefault(p => p.Id == localProfile.Id);
                        if (placeholder is not null) imported.CloudConnections.Remove(placeholder);
                        imported.CloudConnections.Add(ConfigSnapshotMapper.Copy(localProfile));
                        project.Cloud.ConnectionProfileId = localProfile.Id;
                        project.Cloud.RemotePathSuffix = existing.Cloud.RemotePathSuffix;
                        project.Cloud.BindingRevision = existing.Cloud.BindingRevision;
                        CloudConnectionCatalog.ClearInlineConnection(project.Cloud);
                    }
                }
            }
            if (migrationProjects is not null) FilterMigrationCloudConnections(imported);
            return imported;
        }

        public static IReadOnlyList<string> GetRecoveryCopies()
        {
            try
            {
                return ConfigFileMigrationService.ListRecoveryCopies(ConfigPath).Concat(ImportStore.SafetyCopies).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[Config] Failed to enumerate recovery copies: {ex.Message}", "ConfigService");
                return Array.Empty<string>();
            }
        }

        public static bool ExportRecoverySource(string destinationPath)
        {
            if (!IsRecoveryMode || !File.Exists(ConfigPath) || string.IsNullOrWhiteSpace(destinationPath))
            {
                return false;
            }

            try
            {
                var original = File.ReadAllBytes(ConfigPath);
                WriteBytesAtomically(destinationPath, original);
                return true;
            }
            catch (Exception ex)
            {
                LogService.LogError($"[Config] Recovery export failed: {ex.Message}", "ConfigService", ex);
                return false;
            }
        }

        public static bool RetryRecovery()
        {
            if (!IsRecoveryMode) return true;
            _initialized = false;
            Initialize();
            return !IsRecoveryMode;
        }

        public static bool RestoreRecoveryCopy(string recoveryCopyPath)
        {
            if (!IsRecoveryMode || string.IsNullOrWhiteSpace(recoveryCopyPath)) return false;
            var requested = Path.GetFullPath(recoveryCopyPath);
            if (!GetRecoveryCopies().Any(path => string.Equals(
                    Path.GetFullPath(path),
                    requested,
                    StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            try
            {
                var prepared = new ConfigDocumentGate().Prepare(File.ReadAllBytes(requested));
                if (!prepared.IsReady || prepared.Utf8Json is null) return false;
                var restored = DeserializeConfig(prepared.Utf8Json);
                // 恢复应用配置也不能恢复另一台机器的程序执行资格或凭据路径。
                RemoveOnboardingMachineBindings(restored);
                NormalizeConfig(restored);
                PrepareCurrentSchemaPersistence(restored);
                ConfigPersistencePolicy.ResetLegacyMinecraftRegions(restored, DateTimeOffset.UtcNow);
                return ReplaceFromRecoveryAction(SerializeConfig(restored), "before-restore-copy");
            }
            catch (Exception ex)
            {
                LogService.LogError($"[Config] Recovery-copy restore failed: {ex.Message}", "ConfigService", ex);
                return false;
            }
        }

        public static bool ResetFromRecovery()
        {
            if (!IsRecoveryMode) return false;
            try
            {
                var replacement = CreateDefaultConfig();
                NormalizeConfig(replacement);
                PrepareCurrentSchemaPersistence(replacement);
                return ReplaceFromRecoveryAction(SerializeConfig(replacement), "before-reset");
            }
            catch (Exception ex)
            {
                LogService.LogError($"[Config] Recovery reset failed: {ex.Message}", "ConfigService", ex);
                return false;
            }
        }

        private static bool ReplaceFromRecoveryAction(byte[] replacement, string safetyReason)
        {
            var validation = new ConfigDocumentGate().Prepare(replacement);
            if (validation.Status != ConfigDocumentGateStatus.Current)
            {
                return false;
            }

            var safetyCopy = CreateSafetyCopy(safetyReason);
            try
            {
                WriteBytesAtomically(ConfigPath, replacement);
                var readBackError = ValidateHostPayload(File.ReadAllBytes(ConfigPath));
                if (!string.IsNullOrWhiteSpace(readBackError))
                {
                    throw new InvalidDataException(readBackError);
                }

                _initialized = false;
                Initialize();
                if (IsRecoveryMode)
                {
                    throw new InvalidDataException("The replacement could not be activated safely.");
                }

                return true;
            }
            catch
            {
                RestoreSafetyCopy(safetyCopy);
                _initialized = false;
                Initialize();
                return false;
            }
        }

        private static byte[] SerializeConfig(AppConfig config)
        {
            using var stream = new MemoryStream();
            JsonSerializer.Serialize(stream, config, AppJsonContext.Default.AppConfig);
            return stream.ToArray();
        }

        private static void WriteBytesAtomically(string destinationPath, byte[] bytes)
            => AtomicFileService.Write(destinationPath, stream => stream.Write(bytes));

        private static string? CreateSafetyCopy(string reason)
        {
            if (!File.Exists(ConfigPath)) return null;
            Directory.CreateDirectory(ConfigDirectory);
            var timestamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
            for (var sequence = 0; sequence < 10_000; sequence++)
            {
                var suffix = sequence == 0 ? string.Empty : $".{sequence:D4}";
                var candidate = Path.Combine(
                    ConfigDirectory,
                    $"{Path.GetFileName(ConfigPath)}.recovery.{timestamp}.{reason}{suffix}.json");
                try
                {
                    using var source = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var destination = new FileStream(
                        candidate,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        64 * 1024,
                        FileOptions.WriteThrough);
                    source.CopyTo(destination);
                    destination.Flush(flushToDisk: true);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                }
            }

            throw new IOException("Unable to create a unique configuration safety copy.");
        }

        private static void RestoreSafetyCopy(string? safetyCopy)
        {
            if (string.IsNullOrWhiteSpace(safetyCopy) || !File.Exists(safetyCopy)) return;
            WriteBytesAtomically(ConfigPath, File.ReadAllBytes(safetyCopy));
        }

        #endregion

        #region 规范化与内部工具

        private static void RemoveOnboardingMachineBindings(AppConfig config)
        {
            // Entitlements belong to this installation, including when an older config is imported.
            config.GlobalSettings.SponsorEntitlementCached = false;
            config.GlobalSettings.SponsorEntitlementLastVerifiedUtc = DateTime.MinValue;
            config.GlobalSettings.OpenListRuntime = new();
            config.GlobalSettings.RcloneExecutablePath = "";
            foreach (var preset in config.BackupPresets)
                preset.Cloud = new() { RemoteBasePath = preset.Cloud.RemoteBasePath, TimeoutSeconds = preset.Cloud.TimeoutSeconds, RetryCount = preset.Cloud.RetryCount };
            foreach (var profile in config.CloudConnections) RemoveOnboardingMachineBindings(profile);
            foreach (var project in config.BackupConfigs)
            {
                project.CloudAdoptionPermissionId = null;
                if (project.Cloud is not { } cloud) continue;
                if (!string.IsNullOrWhiteSpace(cloud.RcloneConfigPath) || !string.IsNullOrWhiteSpace(cloud.LocalOpenListServiceUri))
                {
                    cloud.ExecutablePath = "rclone.exe";
                    cloud.WorkingDirectory = string.Empty;
                }
                cloud.RcloneConfigPath = string.Empty;
                cloud.ReadableEvidence = ""; cloud.WritableEvidence = "";
                cloud.ArgumentsTemplate = ""; // 旧任意命令可能含认证参数；便携配置不能携带它们。
                cloud.LocalOpenListServiceUri = string.Empty;
            }
        }

        private static void RemoveOnboardingMachineBindings(CloudConnectionProfile profile)
        {
            profile.CredentialReference = ""; profile.ImportedFromReference = ""; profile.ExecutablePath = ""; profile.WorkingDirectory = "";
            profile.Access = CloudConnectionAccess.NeedsAuthentication; profile.VerificationEvidence = "";
            profile.DependsOnLocalOpenList = false;
        }

        private static void NormalizeGlobalSettings(GlobalSettings settings)
        {
            settings.Language = LanguageSettingPolicy.Normalize(settings.Language);

            settings.ThemeIndex = ThemeSettingPolicy.Normalize(settings.ThemeIndex);

            if (!settings.RunOnStartup)
            {
                settings.SilentStartup = false;
            }


            if (string.IsNullOrWhiteSpace(settings.SevenZipPath))
            {
                settings.SevenZipPath = "7za.exe";
            }

            settings.RcloneExecutablePath = settings.RcloneExecutablePath?.Trim() ?? string.Empty;
            settings.OpenListRuntime ??= new();
            if (!OpenListRuntimeService.HasMachineAuthorization(settings.OpenListRuntime)) settings.OpenListRuntime.AllowStartOnDemand = false;
            settings.DefaultCloudRemoteBasePath = string.IsNullOrWhiteSpace(settings.DefaultCloudRemoteBasePath)
                ? "remote:FolderRewind"
                : settings.DefaultCloudRemoteBasePath.Trim();
            if (string.IsNullOrWhiteSpace(settings.DefaultBackupRootPath))
            {
                settings.DefaultBackupRootPath = GetRecommendedDefaultBackupRootPath();
            }

            if (double.IsNaN(settings.BaseFontSize) || settings.BaseFontSize <= 0)
            {
                settings.BaseFontSize = 14;
            }
            else
            {
                settings.BaseFontSize = Math.Clamp(settings.BaseFontSize, 12, 20);
            }

            if (string.IsNullOrWhiteSpace(settings.HomeSortMode))
            {
                settings.HomeSortMode = "NameAsc";
            }

            // Toast 等级约束在有效区间（0-3）。
            settings.ToastNotificationLevel = Math.Clamp(settings.ToastNotificationLevel, 0, 3);

            settings.AppUpdatePreferredSource = Math.Clamp(settings.AppUpdatePreferredSource, 0, 3);
            settings.AppUpdateCustomMirrorUrl = settings.AppUpdateCustomMirrorUrl?.Trim() ?? string.Empty;

            settings.GameDiscovery ??= new GameDiscoverySettings();
            settings.GameDiscovery.SecondaryManifestPath = settings.GameDiscovery.SecondaryManifestPath?.Trim() ?? string.Empty;
            settings.GameDiscovery.OverridePath = settings.GameDiscovery.OverridePath?.Trim() ?? string.Empty;
            var roots = settings.GameDiscovery.LibraryRoots
                    .Where(root => root != null && !string.IsNullOrWhiteSpace(root.Path))
                    .Select(root =>
                    {
                        root.Path = root.Path.Trim();
                        return root;
                    })
                    .GroupBy(root => $"{root.Store}|{root.Path}", StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First()).ToArray();
            if (!settings.GameDiscovery.LibraryRoots.SequenceEqual(roots))
                settings.GameDiscovery.LibraryRoots = new System.Collections.ObjectModel.ObservableCollection<GameLibraryRootSetting>(roots);

            settings.SponsorAccentColorIndex = Math.Clamp(settings.SponsorAccentColorIndex, 0, ThemeService.SponsorAccentPresetCount - 1);
            settings.SponsorBackdropIndex = Math.Clamp(settings.SponsorBackdropIndex, 0, 1);
            settings.SponsorTitleText = settings.SponsorTitleText?.Trim() ?? string.Empty;
            settings.SponsorTitleIconGlyph = string.IsNullOrWhiteSpace(settings.SponsorTitleIconGlyph)
                ? IconCatalog.DefaultConfigIconGlyph
                : settings.SponsorTitleIconGlyph;
            settings.SponsorBackgroundImagePath = settings.SponsorBackgroundImagePath?.Trim() ?? string.Empty;
            settings.SponsorBackgroundStretchIndex = Math.Clamp(settings.SponsorBackgroundStretchIndex, 0, 2);
            settings.SponsorBackgroundImageOpacity = ClampUnit(settings.SponsorBackgroundImageOpacity, 0.28);
            settings.SponsorBackgroundOverlayOpacity = ClampUnit(settings.SponsorBackgroundOverlayOpacity, 0.62);
            SponsorAppearanceService.Normalize(settings);
            settings.CompletionSoundIndex = Math.Clamp(settings.CompletionSoundIndex, 0, CompletionSoundService.PresetCount - 1);
            settings.CompletionSoundCustomPath = settings.CompletionSoundCustomPath?.Trim() ?? string.Empty;
            if (!settings.SponsorEntitlementCached)
            {
                settings.SponsorEntitlementLastVerifiedUtc = DateTime.MinValue;
            }
        }

        private static double ClampUnit(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return fallback;
            }

            return Math.Clamp(value, 0, 1);
        }

        private static string MakeSafeFolderName(string? name)
        {
            var fallback = "Backup";
            var raw = string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
            foreach (var c in Path.GetInvalidFileNameChars())
            {
                raw = raw.Replace(c, '_');
            }

            return string.IsNullOrWhiteSpace(raw) ? fallback : raw;
        }

        private static void ApplyLogSettings(GlobalSettings settings)
        {
            var options = new LogOptions
            {
                EnableFileLogging = settings.EnableFileLogging,
                MaxEntries = 4000,
                MaxFileSizeKb = Math.Max(512, settings.MaxLogFileSizeMb * 1024),
                RetentionDays = Math.Max(1, settings.LogRetentionDays)
            };

            LogService.ApplyOptions(options);
        }

        #endregion
    }
}
