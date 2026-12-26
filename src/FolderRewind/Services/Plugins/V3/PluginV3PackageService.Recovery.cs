using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Packaging;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins.V3;

public static partial class PluginV3PackageService
{
    private static readonly ConcurrentDictionary<PluginId, string> BrokenPackages = new();
    private static readonly ConcurrentDictionary<PluginId, string> ActivationErrors = new();

    private static async ValueTask RestorePendingUpdateAsync(PluginInstallState pending, bool requiresRestart, CancellationToken token)
    {
        // A user-approved upgrade of a locked version was waiting for real activation.
        // If it fails, revalidate the old version before restoring its pointer and lock.
        var restored = await Installer.RollbackAndLockAsync(pending.PluginId, pending.LastTransactionId,
            (manifest, ct) => BuildRollbackFactsAsync(manifest, !requiresRestart, ct), token).ConfigureAwait(false);
        if (requiresRestart) return;
        var transition = await ActivateInstalledWithoutLockAsync(restored, replace: false, CancellationToken.None,
            requireStateMigration: true).ConfigureAwait(false);
        if (!transition.Success)
            LogService.LogError($"Restored plugin '{pending.PluginId}' requires attention.", "PluginV3");
    }

    private static async ValueTask<ParsedPluginPackageManifest> VerifyInstallationAsync(
        PluginInstallState state, CancellationToken token)
    {
        try
        {
            var manifest = await Installer.VerifyInstalledAsync(state, token).ConfigureAwait(false);
            BrokenPackages.TryRemove(state.PluginId, out _);
            return manifest;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            BrokenPackages[state.PluginId] = error.Message;
            throw;
        }
    }

    internal static async Task UnlockVersionAsync(InstalledPluginInfo item, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Installer.UnlockVersionAsync(new PluginId(item.Id), item.InstallTransactionId, token).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    internal static async Task<string> RollbackAsync(InstalledPluginInfo item, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var id = new PluginId(item.Id);
            var prior = await Installer.ReadStateAsync(id, token).ConfigureAwait(false);
            if (prior is null || prior.LastTransactionId != item.InstallTransactionId
                || item.RollbackVersion is null || prior.RollbackCandidate?.Version != item.RollbackVersion)
                return I18n.GetString("PluginRecovery_NoEvidence");
            var snapshot = PluginV3RuntimeService.Runtime.GetSnapshot(id);
            if (snapshot.RequiresRestart) return I18n.GetString("Plugins_RuntimeRequiresRestart");
            var replace = snapshot.State == PluginRuntimeState.Active;
            var activate = !PluginRuntimeModeService.IsSafeMode && (replace || EnabledIntent(id));
            PluginInstallState selected;
            try
            {
                selected = await Installer.RollbackAndLockAsync(id, prior.LastTransactionId,
                    (manifest, ct) => BuildRollbackFactsAsync(manifest, activate, ct), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                LogService.LogWarning($"Plugin rollback blocked for '{id}': {error.Message}", "PluginV3");
                return error is RollbackBlockedException ? error.Message : I18n.GetString("PluginRecovery_Incompatible");
            }

            if (activate)
            {
                // Once the new pointer is durable, finish activation or compensate, even if the page closes.
                var transition = await ActivateInstalledWithoutLockAsync(selected, replace, CancellationToken.None,
                    requireStateMigration: true).ConfigureAwait(false);
                if (!transition.Success)
                {
                    try
                    {
                        await Installer.RollbackToPreviousKnownGoodAsync(id, CancellationToken.None,
                            selected.LastTransactionId, prior).ConfigureAwait(false);
                        if (item.NeedsRepair) BrokenPackages[id] = item.LoadError ?? string.Empty;
                        return FormatRuntimeDiagnostics(transition.Diagnostics);
                    }
                    catch (Exception error)
                    {
                        BrokenPackages[id] = error.Message;
                        LogService.LogError($"Plugin rollback recovery required for '{id}'.", "PluginV3", error);
                        return I18n.GetString("PluginRecovery_Uncertain");
                    }
                }
            }
            BrokenPackages.TryRemove(id, out _);
            ActivationErrors.TryRemove(id, out _);
            return I18n.Format("PluginRecovery_Locked", selected.CurrentVersion);
        }
        finally { Gate.Release(); }
    }

    private sealed class RollbackBlockedException(string key) : Exception(I18n.GetString(key)) { }

    private static async ValueTask<PluginPackageInstallValidationFacts> BuildRollbackFactsAsync(
        ParsedPluginPackageManifest candidate, bool activate, CancellationToken token)
    {
        var contract = candidate.Contract;
        var id = contract.PluginId.Value;
        var facts = await BuildInstallValidationFactsAsync(candidate, token).ConfigureAwait(false);
        var roots = facts.ReachableOwnedArtifacts.Select(a => a.ArtifactId.Value).ToHashSet();
        foreach (var requirement in facts.ReachableOwnedArtifacts)
        {
            var strategy = contract.RestoreStrategies.SingleOrDefault(s => s.RestoreStrategyId == requirement.RestoreStrategyId);
            if (strategy is null || !strategy.SupportedRestoreModes.Contains(RestoreMode.Clean)
                || !strategy.SupportedRestoreModes.Contains(RestoreMode.Overwrite))
                throw new RollbackBlockedException("PluginRecovery_History");
        }

        foreach (var config in ConfigService.CurrentConfig.BackupConfigs)
        {
            token.ThrowIfCancellationRequested();
            var usesKind = config.Kind.OwnerId == id;
            var hasState = config.ProviderStates.ContainsKey(id) || config.SourceFolders.Any(f => f.ProviderStates.ContainsKey(id));
            var transformer = config.ArtifactTransformPolicy?.Transformer;
            if (usesKind && !contract.ConfigKinds.Any(k => k.Kind == PluginV3ModelMapper.ToKind(config))
                || transformer?.PluginId == id && !contract.ArtifactTransformers.Any(t =>
                    t.TransformerId.TransformerId == transformer.TransformerId && t.CompatibleConfigKinds.Contains(PluginV3ModelMapper.ToKind(config)))
                || config.BackupScope.OwnerId == id && !contract.Capabilities.Contains(PluginCapabilityKind.BackupScope))
                throw new RollbackBlockedException("PluginRecovery_Configuration");
            // The manifest cannot prove provider-state schema support. Active rollback must
            // verify the registered migrator before committing. A disabled plugin stays unloaded.
            if (hasState && (!activate || !contract.Capabilities.Contains(PluginCapabilityKind.ProviderStateMigration)))
                throw new RollbackBlockedException("PluginRecovery_State");
            if (config.StorageMode != BackupStorageMode.VersionHistory) continue;
            var depends = usesKind || hasState || transformer?.PluginId == id || config.RequiredPluginId == id;
            if (depends && (!Directory.Exists(config.DestinationPath)
                || config.HistoryRepositoryBinding is null && (config.Cloud.Enabled || config.CloudAdoptionPermissionId is not null)))
                throw new RollbackBlockedException("PluginRecovery_History");
            if (config.HistoryRepositoryBinding is null) continue;
            var history = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
            foreach (var representation in await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false))
            {
                if (representation.Kind != RepresentationKind.PluginArtifact) continue;
                var metadata = representation.RepresentationSpecificMetadata;
                if (metadata.TryGetValue("pluginId", out var owner) && owner != id) continue;
                if (!metadata.TryGetValue("artifactRootId", out var root) || !Guid.TryParse(root, out var rootId)
                    || !roots.Contains(rootId))
                    throw new RollbackBlockedException("PluginRecovery_History");
            }
        }
        return facts;
    }
}
