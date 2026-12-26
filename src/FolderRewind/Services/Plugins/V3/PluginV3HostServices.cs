using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.Models;
using FolderRewind.History.Application;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Services.Plugins.V3;

internal sealed class PluginV3HostServices : IPluginHostServices
{
    public PluginV3HostServices(PluginId pluginId, string dataRoot, string temporaryRoot)
    {
        Configs = new ConfigQuery();
        Backups = new BackupRequests();
        Restores = new RestoreRequests();
        History = new HistoryQuery();
        Notifications = new NotificationsService();
        KnotLink = new KnotLinkServiceAdapter();
        DataStore = new FileDataStore(Path.Combine(dataRoot, pluginId.Value));
        TemporaryStorage = new TemporaryStorageService(Path.Combine(temporaryRoot, pluginId.Value));
        Logger = new LoggerService(pluginId);
    }

    public IReadOnlyConfigQueryService Configs { get; }
    public IBackupRequestService Backups { get; }
    public IRestoreRequestService Restores { get; }
    public IHistoryQueryService History { get; }
    public IPluginNotificationService Notifications { get; }
    public IKnotLinkHostService KnotLink { get; }
    public IPluginDataStore DataStore { get; }
    public IPluginTemporaryStorage TemporaryStorage { get; }
    public IPluginLogger Logger { get; }

    private sealed class ConfigQuery : IReadOnlyConfigQueryService
    {
        public ValueTask<ConfigSnapshot?> FindAsync(string configId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var config = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value =>
                string.Equals(value.Id, configId, StringComparison.OrdinalIgnoreCase));
            return ValueTask.FromResult(config is null ? null : PluginV3ModelMapper.ToSnapshot(config));
        }

        public ValueTask<IReadOnlyList<ConfigSnapshot>> QueryAsync(
            ConfigKindRef? kind,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = ConfigService.CurrentConfig.BackupConfigs
                .Where(value => !kind.HasValue || PluginV3ModelMapper.ToKind(value) == kind.Value)
                .Select(PluginV3ModelMapper.ToSnapshot)
                .ToArray();
            return ValueTask.FromResult<IReadOnlyList<ConfigSnapshot>>(values);
        }
    }

    // The manifest gate supplies the original services. Only this invocation gets the hotkey backup adapter.
    internal sealed class HotkeyBackupInvocation : IPluginHostServices, IDisposable
    {
        private readonly IPluginHostServices _services;
        private readonly CancellationTokenSource _lifetime;

        private HotkeyBackupInvocation(PluginInvocationContext context)
        {
            _services = context.HostServices;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.OperationCancellation, context.PluginLifetime);
            Backups = new BackupRequests(_lifetime.Token);
            Context = context with { HostServices = this };
        }

        internal static HotkeyBackupInvocation? TryCreate(PluginInvocationContext context)
            => context.HostServices.Backups is BackupRequests ? new(context) : null;

        internal PluginInvocationContext Context { get; }
        public IReadOnlyConfigQueryService Configs => _services.Configs;
        public IBackupRequestService Backups { get; }
        public IRestoreRequestService Restores => _services.Restores;
        public IHistoryQueryService History => _services.History;
        public IPluginNotificationService Notifications => _services.Notifications;
        public IKnotLinkHostService KnotLink => _services.KnotLink;
        public IPluginDataStore DataStore => _services.DataStore;
        public IPluginTemporaryStorage TemporaryStorage => _services.TemporaryStorage;
        public IPluginLogger Logger => _services.Logger;

        public void Dispose()
        {
            try { _lifetime.Cancel(); }
            finally { _lifetime.Dispose(); }
        }
    }

    private sealed class BackupRequests(CancellationToken? hotkeyLifetime = null) : IBackupRequestService
    {
        public ValueTask<OperationOutcome> RequestAsync(
            string configId,
            Guid? folderId,
            CancellationToken cancellationToken)
            => RequestAsync(configId, folderId, BackupRequestOptions.Default, cancellationToken);

        public async ValueTask<OperationOutcome> RequestAsync(
            string configId,
            Guid? folderId,
            BackupRequestOptions options,
            CancellationToken cancellationToken)
        {
            if (NativeHostMutationContext.IsNestedMutationBlocked)
                return OperationOutcome.Blocked;
            if (hotkeyLifetime is { IsCancellationRequested: true })
                return OperationOutcome.Canceled;
            ArgumentNullException.ThrowIfNull(options);
            var config = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value =>
                string.Equals(value.Id, configId, StringComparison.OrdinalIgnoreCase));
            if (config is null) return MissingTarget();
            var folders = folderId.HasValue
                ? config.SourceFolders.Where(folder => Guid.TryParse(folder.Id, out var id) && id == folderId.Value).ToArray()
                : config.SourceFolders.ToArray();
            if (folders.Length == 0) return MissingTarget();

            using var lifetime = hotkeyLifetime is { } hotkey
                ? CancellationTokenSource.CreateLinkedTokenSource(hotkey, cancellationToken)
                : null;
            if (lifetime?.IsCancellationRequested == true) return OperationOutcome.Canceled;
            var invocation = lifetime is not null ? BackupInvocationOptions.ForPluginHotkey() : BackupInvocationOptions.ForInternal();
            var result = await BackupService.BackupConfigurationForPluginAsync(
                config,
                folders,
                invocation.WithComment(options.Comment),
                lifetime?.Token ?? cancellationToken).ConfigureAwait(false);
            return result.Outcome;
        }

        private OperationOutcome MissingTarget()
        {
            if (hotkeyLifetime is not null)
                LogService.LogWarning("event=minecraft.hotkey; stage=target_selection; reason=target_not_found; outcome=Blocked",
                    nameof(PluginV3HostServices));
            return OperationOutcome.Blocked;
        }
    }

    private sealed class RestoreRequests : IRestoreRequestService
    {
        public ValueTask<OperationOutcome> RequestQuickAsync(string configId, Guid folderId, CancellationToken token)
            => RequestQuickAsync(configId, folderId, new RestoreRequestOptions(), token);

        public ValueTask<OperationOutcome> RequestAsync(string configId, Guid folderId, string versionId, CancellationToken token)
            => RequestAsync(configId, folderId, versionId, new RestoreRequestOptions(), token);

        public async ValueTask<OperationOutcome> RequestQuickAsync(
            string configId,
            Guid folderId,
            RestoreRequestOptions options,
            CancellationToken cancellationToken)
        {
            if (NativeHostMutationContext.IsNestedMutationBlocked)
                return OperationOutcome.Blocked;
            var config = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value =>
                string.Equals(value.Id, configId, StringComparison.OrdinalIgnoreCase));
            var folder = config?.SourceFolders.FirstOrDefault(value =>
                Guid.TryParse(value.Id, out var id) && id == folderId);
            if (config is null || folder is null) return OperationOutcome.Blocked;
            var result = await NativeHistoryApplicationService.QuickRestoreAsync(
                config,
                folder,
                cancellationToken, options).ConfigureAwait(false);
            return HistoryRestoreOutcomePolicy.ForRequest(result);
        }

        public async ValueTask<OperationOutcome> RequestAsync(
            string configId,
            Guid folderId,
            string versionId,
            RestoreRequestOptions options,
            CancellationToken cancellationToken)
        {
            if (NativeHostMutationContext.IsNestedMutationBlocked)
                return OperationOutcome.Blocked;
            cancellationToken.ThrowIfCancellationRequested();
            var config = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value =>
                string.Equals(value.Id, configId, StringComparison.OrdinalIgnoreCase));
            var folder = config?.SourceFolders.FirstOrDefault(value =>
                Guid.TryParse(value.Id, out var id) && id == folderId);
            if (config is null || folder is null) return OperationOutcome.Blocked;
            FolderRewind.History.Domain.VersionId parsed;
            try { parsed = FolderRewind.History.Domain.VersionId.Parse(versionId); }
            catch (FormatException) { return OperationOutcome.Blocked; }
            var result = await NativeHistoryApplicationService.RestoreVersionAsync(
                config,
                folder,
                parsed,
                options.Mode == "overwrite" ? BackupService.RestoreMode.Overwrite : BackupService.RestoreMode.Clean,
                cancellationToken, options).ConfigureAwait(false);
            return HistoryRestoreOutcomePolicy.ForRequest(result);
        }
    }

    private sealed class HistoryQuery : IHistoryQueryService
    {
        public async ValueTask<IReadOnlyList<HistoryVersionSnapshot>> QueryAsync(
            string configId,
            Guid? folderId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(configId, cancellationToken).ConfigureAwait(false);
            var versions = await runtime.Query.GetAllVersionsAsync(cancellationToken).ConfigureAwait(false);
            var sourceId = folderId is { } id && id != Guid.Empty
                ? new FolderRewind.History.Domain.SourceId(id)
                : (FolderRewind.History.Domain.SourceId?)null;
            var presentation = await new HistoryPresentationQueryService(runtime)
                .QueryAsync(sourceId, cancellationToken: cancellationToken).ConfigureAwait(false);
            var versionsById = versions.ToDictionary(value => value.VersionId);
            var values = presentation.Timeline
                .Select(value => new HistoryVersionSnapshot(
                    value.VersionId.ToString(),
                    value.SourceId.Value,
                    versionsById.GetValueOrDefault(value.VersionId)?.SourceDescriptorSnapshot.PathHint ?? string.Empty,
                    value.FileName ?? string.Empty,
                    value.CreatedAtUtc,
                    OperationOutcome.Success))
                .ToArray();
            return values;
        }
    }

    private sealed class NotificationsService : IPluginNotificationService
    {
        public ValueTask ShowAsync(
            string title,
            string message,
            DiagnosticSeverity severity,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = string.IsNullOrWhiteSpace(title) ? message : $"{title}: {message}";
            if (severity == DiagnosticSeverity.Error) NotificationService.ShowError(text);
            else if (severity == DiagnosticSeverity.Warning) NotificationService.ShowWarning(text);
            else NotificationService.ShowInfo(text);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class KnotLinkServiceAdapter : IKnotLinkHostService
    {
        public bool IsAvailable => Services.KnotLinkService.IsSenderRunning && !FolderRewind.Services.KnotLink.KnotLinkCoordinationChannel.Gate.NeedsReset;

        public async ValueTask SendAsync(
            string eventName,
            IReadOnlyDictionary<string, string> arguments,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NativeHistoryRestoreOrchestrator.IsCheckingMutationSafety)
                throw new InvalidOperationException("Read-only mutation safety validation cannot send KnotLink requests.");
            if (eventName is "pre_hot_restore" || eventName == "handshake" && arguments.GetValueOrDefault("action") == "restore")
                await FolderRewind.Services.KnotLink.KnotLinkCoordinationChannel.AdmitInteractionAsync(cancellationToken).ConfigureAwait(false);
            var sent = await Services.KnotLinkService.TryBroadcastEventAsync(
                context: null,
                eventName,
                arguments.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal), cancellationToken);
            if (!sent) throw new InvalidOperationException("KnotLink did not accept the plugin event.");
        }
    }

    private sealed class FileDataStore : IPluginDataStore
    {
        private readonly string _root;
        public FileDataStore(string root) => _root = Path.GetFullPath(root);

        public ValueTask<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken)
            => ValueTask.FromResult<Stream>(new FileStream(
                Resolve(relativePath), FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true));

        public ValueTask<Stream> OpenWriteAsync(string relativePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Resolve(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return ValueTask.FromResult<Stream>(new FileStream(
                path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true));
        }

        private string Resolve(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
                throw new InvalidDataException("Plugin data paths must be non-empty and relative.");
            var path = Path.GetFullPath(Path.Combine(_root, relativePath));
            var prefix = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Plugin data path escapes its owner directory.");
            return path;
        }
    }

    private sealed class TemporaryStorageService : IPluginTemporaryStorage
    {
        // One ownership handle per plugin/root for the Host process. A new process reclaims abandoned owners.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,
            Lazy<Task<Plugin.Runtime.Artifacts.OwnedPluginTemporaryStorage>>> Owners = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _root;
        public TemporaryStorageService(string root)
        {
            _root = Plugin.Runtime.Artifacts.OwnedPluginTemporaryStorage.ForLogicalRoot(root);
            _ = Owner().Value; // Startup recovery runs off the UI thread before the next snapshot request.
        }
        private Lazy<Task<Plugin.Runtime.Artifacts.OwnedPluginTemporaryStorage>> Owner()
        {
            var owner = Owners.GetOrAdd(_root, path => new(() => Task.Run(() =>
                Plugin.Runtime.Artifacts.OwnedPluginTemporaryStorage.CreateAsync(path))));
            _ = owner.Value.ContinueWith(failed =>
            {
                _ = failed.Exception;
                Owners.TryRemove(new KeyValuePair<string, Lazy<Task<Plugin.Runtime.Artifacts.OwnedPluginTemporaryStorage>>>(_root, owner));
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return owner;
        }
        public async ValueTask<string> CreateDirectoryAsync(CancellationToken cancellationToken)
        {
            var owner = await Owner().Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await owner.CreateDirectoryAsync(cancellationToken).ConfigureAwait(false);
        }
        public async ValueTask<IDisposable> ReserveAsync(string directory, long bytes, CancellationToken cancellationToken)
        {
            var owner = await Owner().Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await owner.ReserveAsync(directory, bytes, cancellationToken).ConfigureAwait(false);
        }

    }

    private sealed class LoggerService(PluginId pluginId) : IPluginLogger
    {
        public void Log(DiagnosticSeverity severity, string message, Exception? exception = null)
        {
            using var diagnostic = NotificationOperationScope.EnterChild(c => c with { PluginId = pluginId.Value });
            LogService.Log(
                DiagnosticPrivacy.Text(message),
                severity == DiagnosticSeverity.Error
                    ? LogLevel.Error
                    : severity == DiagnosticSeverity.Warning ? LogLevel.Warning : LogLevel.Info, "Plugin:" + pluginId.Value, exception);
        }
    }
}

internal sealed class PluginV3ActivationStore(bool isStartup = false) : IPluginActivationStore
{
    public ValueTask CommitAsync(PluginActivationCommit commit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = ConfigService.CurrentConfig.GlobalSettings.Plugins;
        var hadPreviousSettings = settings.TypedSettings.TryGetValue(commit.PluginId.Value, out var previousSettings);
        // Only restart replay may reuse the configuration loaded from disk. Explicit saves
        // and retries must still observe the real writer's success or failure.
        if (isStartup && !ConfigService.IsRecoveryMode && commit.IsUnchanged(previousSettings))
            return ValueTask.CompletedTask;
        var stateRollbacks = new List<StateRollback>();
        try
        {
            settings.TypedSettings[commit.PluginId.Value] = commit.Settings.Values
                .ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal);
            foreach (var patch in commit.ProviderStatePatches)
            {
                var config = ConfigService.CurrentConfig.BackupConfigs.Single(value =>
                    string.Equals(value.Id, patch.Location.ConfigId, StringComparison.OrdinalIgnoreCase));
                var container = patch.Location.FolderId.HasValue
                    ? config.SourceFolders.Single(folder =>
                        Guid.TryParse(folder.Id, out var id) && id == patch.Location.FolderId.Value).ProviderStates
                    : config.ProviderStates;
                var hadPreviousState = container.TryGetValue(patch.StateOwnerId.Value, out var previousState);
                stateRollbacks.Add(new StateRollback(
                    config,
                    container,
                    patch.StateOwnerId.Value,
                    hadPreviousState,
                    previousState,
                    config.ConfigRevision));
                container[patch.StateOwnerId.Value] = new ProviderStatePayload
                {
                    SchemaVersion = patch.SchemaVersion,
                    Data = patch.Data.Clone()
                };
                config.ConfigRevision = Guid.NewGuid().ToString("N");
            }

            var save = ConfigService.SaveWithResult();
            if (!save.Success)
                throw new IOException(save.ErrorMessage ?? "Plugin activation state could not be saved.");
            return ValueTask.CompletedTask;
        }
        catch
        {
            // 激活事务失败时恢复内存镜像，确保旧 session 与旧持久化状态仍然一致。
            if (hadPreviousSettings && previousSettings is not null)
                settings.TypedSettings[commit.PluginId.Value] = previousSettings;
            else
                settings.TypedSettings.Remove(commit.PluginId.Value);
            foreach (var rollback in stateRollbacks.AsEnumerable().Reverse())
            {
                if (rollback.HadPreviousState && rollback.PreviousState is not null)
                    rollback.Container[rollback.StateOwnerId] = rollback.PreviousState;
                else
                    rollback.Container.Remove(rollback.StateOwnerId);
                rollback.Config.ConfigRevision = rollback.ConfigRevision;
            }
            throw;
        }
    }

    private sealed record StateRollback(
        BackupConfig Config,
        IDictionary<string, ProviderStatePayload> Container,
        string StateOwnerId,
        bool HadPreviousState,
        ProviderStatePayload? PreviousState,
        string ConfigRevision);
}
