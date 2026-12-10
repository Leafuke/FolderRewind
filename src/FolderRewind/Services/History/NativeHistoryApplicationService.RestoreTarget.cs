using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    internal sealed record PreparedRestoreTarget(SourceVersion Version, string FileName,
        BackupService.RestoreMode RequestedMode, BackupService.RestoreMode EffectiveMode,
        string ConfigSignature, HistoryQuickRestoreResolution? QuickSelection);

    internal sealed class RestorePreflightException(string code, string message) : Exception(message)
    {
        internal string Code { get; } = code;
    }

    internal static bool CanDownloadBeforeRestore(BackupConfig config)
        => ConfigService.CurrentConfig?.GlobalSettings?.AutoDownloadMissingCloudBackupsBeforeRestore == true
            && config.StorageMode == BackupStorageMode.VersionHistory
            && CloudSyncService.CanUseManualCloudActions(config) && !config.Cloud.LegacyConversionRequired
            && config.Cloud.ConnectionProfileId is not null && !CloudAdoptionCloudPermissionService.IsPending(config);

    internal static Task<(PreparedRestoreTarget? Target, string Diagnostic)> PrepareVersionRestoreAsync(
        BackupConfig config, ManagedFolder folder, VersionId? versionId, BackupService.RestoreMode requestedMode,
        CancellationToken token = default, string? expectedConfigSignature = null)
        => PrepareVersionRestoreCoreAsync(config, folder, versionId, requestedMode, token, expectedConfigSignature, null);

    internal static async Task<HistoryRestoreResult> RestoreVersionWithCloudAsync(
        BackupConfig config, ManagedFolder folder, VersionId versionId, BackupService.RestoreMode requestedMode,
        CancellationToken token, string expectedConfigSignature, RestoreRequestOptions? options = null,
        Action<PreparedRestoreTarget>? onPrepared = null)
    {
        using var cloud = new CloudRestorePreparation();
        var preparation = await PrepareVersionRestoreCoreAsync(config, folder, versionId, requestedMode, token,
            expectedConfigSignature, cloud).ConfigureAwait(false);
        if (preparation.Target is not { } target)
            throw new RestorePreflightException("stale_ref", preparation.Diagnostic);
        token.ThrowIfCancellationRequested();
        onPrepared?.Invoke(target);
        return await ExecutePreparedRestoreAsync(config, folder, target, token, options).ConfigureAwait(false);
    }

    private static async Task<(PreparedRestoreTarget? Target, string Diagnostic)> PrepareVersionRestoreCoreAsync(
        BackupConfig config, ManagedFolder folder, VersionId? versionId, BackupService.RestoreMode requestedMode,
        CancellationToken token, string? expectedConfigSignature, CloudRestorePreparation? cloud)
    {
        NativeHostMutationContext.ThrowIfNestedMutation();
        var signature = expectedConfigSignature ?? NativeHistoryConfigLease.Signature(config);
        if (NativeHistoryConfigLease.Signature(config) != signature)
            return (null, I18n.GetString("Restore_ConfigurationChanged"));
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        await runtime.EnsureIndexCurrentAsync(token).ConfigureAwait(false);
        var source = Source(folder);
        var restore = CreateRestoreService(config, runtime, expectedSignature: signature);
        HistoryQuickRestoreResolution? quick = null;
        if (versionId is null)
        {
            quick = await new HistoryQuickRestoreResolver(runtime, restore).ResolveAsync(source, AssessmentDepth.Fast, token)
                .ConfigureAwait(false);
            if (!quick.IsReady || quick.VersionId is null) return (null, quick.Diagnostic);
            versionId = quick.VersionId;
        }
        var version = await runtime.Query.GetVersionAsync(versionId.Value, token).ConfigureAwait(false);
        if (version is null || version.SourceId != source)
            return (null, "Restore Version does not exist or belongs to another Source.");
        var policy = MaterializationPolicyProjection.Project(version.VersionId,
            await runtime.Query.GetMaterializationPolicyTipsAsync(version.VersionId, token).ConfigureAwait(false));
        if (policy.HasExplicitPolicy && policy.EffectiveState == MaterializationPolicyState.Released)
            return (null, "Restore Version's payload has been released.");
        var effectiveMode = LegacyRecoveryPolicy.RequiresOverwrite(version) ? BackupService.RestoreMode.Overwrite : requestedMode;
        var fidelity = effectiveMode == BackupService.RestoreMode.Clean ? MaterializationFidelity.Exact : MaterializationFidelity.Partial;
        // 此入口可能跨用户确认等待，只提供可用性；执行时重新建立受保护的操作上下文。
        var assessment = await restore.AssessVersionAsync(version.VersionId, fidelity, AssessmentDepth.Fast, token).ConfigureAwait(false);
        if (cloud is not null && assessment.Readiness == HistoryReadiness.PreparationRequired && assessment.Selected is { } candidate)
        {
            await cloud.DownloadAsync(config, runtime, version.VersionId, candidate.RepresentationId, fidelity, token)
                .ConfigureAwait(false);
            var registered = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(c => c.Id == config.Id);
            if (registered is null || NativeHistoryConfigLease.Signature(registered) != signature)
                throw new RestorePreflightException("stale_binding", I18n.GetString("Restore_ConfigurationChanged"));
            policy = MaterializationPolicyProjection.Project(version.VersionId,
                await runtime.Query.GetMaterializationPolicyTipsAsync(version.VersionId, token).ConfigureAwait(false));
            if (policy.HasExplicitPolicy && policy.EffectiveState == MaterializationPolicyState.Released)
                throw new RestorePreflightException("restore_verification_failed", I18n.GetString("Restore_NotReady"));
            assessment = await restore.AssessVersionAsync(version.VersionId, fidelity, AssessmentDepth.Deep, token).ConfigureAwait(false);
            if (assessment.Readiness != HistoryReadiness.Ready || assessment.Selected is null)
                throw new RestorePreflightException("restore_verification_failed", I18n.GetString("Restore_NotReady"));
        }
        if (assessment.Readiness != HistoryReadiness.Ready || assessment.Selected is null)
            return (null, HistoryQuickRestoreResolver.AssessmentDiagnostic(assessment,
                $"Restore Version {version.VersionId} is not recoverable with {fidelity} fidelity."));
        var representation = await runtime.Query.GetRepresentationAsync(assessment.Selected.RepresentationId, token).ConfigureAwait(false);
        try { PreflightRestoreLocations(config, [await BindingAsync(config, folder, token).ConfigureAwait(false)]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return (null, ex.Message); }
        var file = representation?.RepresentationSpecificMetadata.GetValueOrDefault("fileName")
            ?? representation?.RepresentationSpecificMetadata.GetValueOrDefault("legacyFileName")
            ?? (assessment.Selected.SelectedLocalPath is { } path ? Path.GetFileName(path) : version.VersionId.ToString());
        return (new(version, file, requestedMode, effectiveMode, signature, quick), string.Empty);
    }

    private sealed class CloudRestorePreparation : IDisposable
    {
        private IDisposable? _hold;

        internal async Task DownloadAsync(BackupConfig config, HistoryRuntime runtime, VersionId versionId,
            RepresentationId representation, MaterializationFidelity fidelity, CancellationToken token)
        {
            if (!CanDownloadBeforeRestore(config))
                throw new RestorePreflightException("cloud_unavailable", I18n.GetString("Restore_CloudDownloadUnavailable"));
            try
            {
                var copy = CloudSyncService.CreateOfflineCopyService(config, runtime);
                var plan = await copy.PreviewAsync(versionId, token, representation, fidelity).ConfigureAwait(false);
                if (plan is null)
                    throw new RestorePreflightException("restore_cloud_download_failed", I18n.GetString("HistoryOffline_Unavailable"));
                _hold = await runtime.Offline.HoldAsync(plan.Selected.RepresentationId, token).ConfigureAwait(false);
                var status = await CloudSyncService.PrepareOfflineVersionAsync(config, runtime, plan, persistPin: null, token)
                    .ConfigureAwait(false);
                if (status != HistoryOfflineStatus.Ready)
                    throw new RestorePreflightException("restore_verification_failed", I18n.GetString(status switch
                    {
                        HistoryOfflineStatus.PasswordRequired => "HistoryOffline_StatusPasswordRequired",
                        HistoryOfflineStatus.PluginRequired => "HistoryOffline_StatusPluginRequired",
                        _ => "Restore_NotReady"
                    }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                LogService.LogWarning($"Restore download failed ({ex.GetType().Name}).", "History");
                throw new RestorePreflightException("restore_cloud_download_failed", I18n.GetString("Restore_CloudDownloadFailed"));
            }
        }

        public void Dispose() => _hold?.Dispose();
    }

    internal static async Task<HistoryRestoreResult> ExecutePreparedRestoreAsync(BackupConfig config, ManagedFolder folder,
        PreparedRestoreTarget target, CancellationToken token = default, RestoreRequestOptions? options = null)
    {
        NativeHostMutationContext.ThrowIfNestedMutation();
        if (Source(folder) != target.Version.SourceId || NativeHistoryConfigLease.Signature(config) != target.ConfigSignature)
            return Blocked(I18n.GetString("Restore_ConfigurationChanged"));
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token).ConfigureAwait(false);
        using var verification = new ArchiveRestoreVerificationContext(config.Archive.RestorePreflightMode);
        using var diagnostics = HistoryOperationDiagnostics.Begin(target.QuickSelection is null ? "ordinary-restore" : "quick-restore");
        var restore = CreateRestoreService(config, runtime, expectedSignature: target.ConfigSignature, verificationContext: verification);
        if (target.QuickSelection is { } quick)
        {
            try { await new HistoryQuickRestoreResolver(runtime, restore).ValidateAsync(Source(folder), quick, token).ConfigureAwait(false); }
            catch (InvalidOperationException ex) { return Blocked(ex.Message); }
        }
        options = (options ?? new RestoreRequestOptions()) with { Mode = target.EffectiveMode.ToString().ToLowerInvariant() };
        LogService.Log($"Restore target '{target.FileName}': requested_mode={target.RequestedMode.ToString().ToLowerInvariant()}; "
            + $"effective_mode={options.Mode}; version={target.Version.VersionId}", source: "History");
        return await new NativeHistoryRestoreOrchestrator().ExecuteAsync(config, [folder], target.Version.VersionId.ToString(),
            async cancellation =>
            {
                try
                {
                    return await RestoreVersionCoreAsync(config, folder, target.Version.VersionId, target.EffectiveMode, cancellation,
                        expectedSignature: target.ConfigSignature,
                        quickSelection: target.QuickSelection, verificationContext: verification).ConfigureAwait(false);
                }
                finally { verification.Dispose(); }
            }, token, options: options).ConfigureAwait(false);
    }
}
