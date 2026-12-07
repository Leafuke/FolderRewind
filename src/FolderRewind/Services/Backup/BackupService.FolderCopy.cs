using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Interop;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class BackupService
{
    public static async Task<BackupOperationResult> RestoreFolderCopyFileAsync(BackupConfig config, ManagedFolder source,
        FolderCopyConflict conflict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        if (config.StorageMode != BackupStorageMode.FolderCopy || conflict.ConfigId != config.Id || conflict.FolderId != source.Id)
            return new(OperationOutcome.Blocked, false);
        var result = await ExecuteBackupTransactionAsync(config, [source],
            new() { Source = BackupInvocationSource.Manual, ResolveFolderCopyConflict = conflict },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ToOperationResult();
    }

    public static async Task<BackupOperationResult> VerifyFolderCopyAsync(BackupConfig config, ManagedFolder? source = null,
        CancellationToken cancellationToken = default)
    {
        if (config.StorageMode != BackupStorageMode.FolderCopy) return new(OperationOutcome.Blocked, false);
        var result = await ExecuteBackupTransactionAsync(config, source is null ? config.SourceFolders : [source],
            new() { Source = BackupInvocationSource.Manual, VerifyFolderCopy = true }, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ToOperationResult();
    }

    private static async Task<BackupTransactionExecutionResult> ExecuteFolderCopyAsync(BackupConfig config,
        IReadOnlyList<ManagedFolder> requested, BackupInvocationOptions options, UserBackupRun? userRun, CancellationToken token)
    {
        var runId = Guid.Parse(NotificationOperationScope.Current!.OperationId);
        var outcomes = new List<BackupSourceExecutionOutcome>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, userRun?.Cancellation.Token ?? default);
        if (userRun is not null)
        {
            userRun.Cancellation.BeginCapture();
            await userRun.UpdateStageAsync().ConfigureAwait(false);
        }
        try
        {
            await using var gate = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, lifetime.Token).ConfigureAwait(false);
            BackupConfig snapshot = null!;
            BackupConfig[] projects = [];
            await RunOnUIAsync(() =>
            {
                snapshot = ConfigSnapshotMapper.Copy(config);
                projects = ConfigService.CurrentConfig.BackupConfigs.Select(ConfigSnapshotMapper.Copy).ToArray();
            }).ConfigureAwait(false);
            var registered = projects.SingleOrDefault(p => p.Id == snapshot.Id);
            if (registered?.StorageMode != BackupStorageMode.FolderCopy || registered.ConfigRevision != snapshot.ConfigRevision)
                return Finish(OperationOutcome.Blocked, I18n.GetString("FolderCopy_UnsupportedOperation"));
            var problem = await Task.Run(() => FolderCopyProjectLayout.Validate(snapshot, projects), lifetime.Token).ConfigureAwait(false);
            if (problem.Length != 0) return Finish(OperationOutcome.Blocked, problem);
            var protectedRoots = projects.Where(p => p.StorageMode == BackupStorageMode.VersionHistory && Path.IsPathFullyQualified(p.DestinationPath))
                .Select(p => p.DestinationPath).Append(ConfigService.ConfigDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var folder in requested)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var frozen = snapshot.SourceFolders.Single(f => f.Id == folder.Id);
                var outcome = await ExecuteFolderCopySourceAsync(snapshot, frozen, folder, runId, protectedRoots,
                    options, lifetime.Token).ConfigureAwait(false);
                outcomes.Add(outcome);
                if (outcome.OperationOutcome == OperationOutcome.Canceled) break;
            }
            return Finish(PluginBackupRequestResult.Aggregate(outcomes.Select(s => s.ToPluginResult())),
                outcomes.FirstOrDefault(s => s.ErrorMessage.Length > 0)?.ErrorSummary);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return Finish(OperationOutcome.Canceled); }
        catch (Exception error) { return Finish(OperationOutcome.Failed, error.Message); }

        BackupTransactionExecutionResult Finish(OperationOutcome outcome, string? message = null) => new()
        {
            CopyRunId = runId.ToString("D"), CopyVerification = options.VerifyFolderCopy,
            SourceOutcomes = outcomes, Outcome = outcome, Diagnostic = message
        };
    }

    internal static bool CanReadUncoordinatedFolderCopy(BackupConfig config, BackupInvocationOptions options) =>
        config.StorageMode == BackupStorageMode.FolderCopy && config.ConsistencyIntent == PersistedConsistencyIntent.Prefer
        && (options.Source is BackupInvocationSource.Manual or BackupInvocationSource.Automatic or BackupInvocationSource.PluginHotkey)
        && !options.VerifyFolderCopy && options.ResolveFolderCopyConflict is null && !options.Protect && !options.RequestSemanticCheckpoint;

    private static async Task<BackupSourceExecutionOutcome> ExecuteFolderCopySourceAsync(BackupConfig config, ManagedFolder folder,
        ManagedFolder displayedFolder, Guid runId, string[] protectedRoots, BackupInvocationOptions options, CancellationToken token)
    {
        var verify = options.VerifyFolderCopy;
        var conflict = options.ResolveFolderCopyConflict;
        var sourceId = Guid.Parse(folder.Id);
        var task = new BackupTask
        {
            OperationId = runId.ToString("D"), ConfigId = config.Id, FolderId = folder.Id, FolderName = folder.DisplayName,
            IsSourceBackup = true, CopySourceRoot = folder.Path, IsFolderCopyVerification = verify,
            Status = I18n.GetString("FolderCopy_Preparing")
        };
        await RunOnUIAsync(() => ActiveTasks.Insert(0, task)).ConfigureAwait(false);
        FolderCopySession? session = null;
        FolderCopyResult? result = null;
        var outcome = OperationOutcome.Failed;
        var message = string.Empty;
        string? code = null, destination = null;
        var issues = new List<FolderCopyIssue>();
        PluginDiagnostic? diskOnlyWarning = null;
        IReadOnlyList<PluginDiagnostic> warnings = [];
        var work = MinecraftInteropService.Active.Value;
        var owner = PluginV3BackupRunOwner.Current;
        try
        {
            if (!BackupSetupCoordinator.TryGetCopySlot(folder, out var slot)) throw new InvalidDataException(I18n.GetString("FolderCopy_InvalidSlot"));
            destination = Path.Combine(config.DestinationPath, slot);
            if (conflict is not null && (conflict.ConfigId != config.Id || conflict.FolderId != folder.Id
                || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(folder.Path), conflict.SourceRoot)
                || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(destination), conflict.DestinationPath)))
                throw new InvalidOperationException(I18n.GetString("FolderCopy_ConflictChanged"));
            var resolution = await PluginV3BackupSourceResolver.ResolveAsync(config, folder, token).ConfigureAwait(false);
            var kind = resolution.ConfigSnapshot!.Kind;
            var managedJava = kind.OwnerId.Value == PluginV3OfflineUpgradeService.MineRewindId && kind.KindId == "minecraft-saves";
            if (resolution.IsBlocked || managedJava && owner?.Session is not IAsyncSourceReadCompletion)
                throw new InvalidOperationException(resolution.Diagnostics.Count == 0
                    ? I18n.GetString("FolderCopy_CoordinationUnavailable") : OperationDiagnosticFormatter.Summary(resolution.Diagnostics));

            var binding = new HistoryRestoreSourceBinding(new(sourceId), folder.Path, resolution.EffectiveBoundary);
            var scope = new HistoryRestoreTreeScope(binding);
            var required = resolution.CopyExclusions is { } exclusions
                ? new HistoryRestoreTreeScope(new(new(sourceId), folder.Path, exclusions)) : null;
            string? sharedPrefix = null;
            var mustRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var request = new FolderCopyRequest(config.Id, folder.Id, folder.Path, config.DestinationPath, slot,
                Path.Combine(ConfigService.ConfigDirectory, "folder-copies"),
                resolution.EffectiveBoundary.Fingerprint + "|" + resolution.CopyExclusions?.Fingerprint)
            {
                RunId = runId, ProtectedRoots = protectedRoots, VerifyOnly = verify, StrictSeal = managedJava,
                ResolveConflictPath = conflict?.RelativePath, ExpectedTargetDigest = conflict?.ObservedTargetDigest,
                ForceRead = mustRead.Contains,
                CanReadSharedSourceFile = path => sharedPrefix is not null && path.StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase),
                IncludeFile = path => scope.Includes(path) && (required?.Includes(path) ?? true),
                IncludeDirectory = path => scope.Includes(path, true) && (required?.Includes(path, true) ?? true),
                MayDescend = path => scope.MayDescend(path) && (required?.MayDescend(path) ?? true)
            };
            session = await Task.Run(() => FolderCopySession.Open(request, token), token).ConfigureAwait(false);
            var guard = NativeHistoryApplicationService.AcquireInteropGuard(config, runId, [folder.Path], readOnly: true);
            var protectedRead = false;
            try
            {
                var status = managedJava ? MinecraftInteropService.GetFolderCopyBindingStatusKey(config.Id, folder.Id) : null;
                if (status is "FolderCopy_PeerUpgrade" or "FolderCopy_AmbiguousBinding")
                {
                    var reason = status == "FolderCopy_PeerUpgrade" ? "unsupported_option" : "target_ambiguous";
                    MinecraftInteropService.LogBackupStepRejected(runId, sourceId, "saveAndFreeze", reason);
                    throw new InvalidOperationException(I18n.GetString(status));
                }
                if (status == "FolderCopy_BindingReady") await Stage("FolderCopy_RequestSave");
                await using var lease = owner is null ? null : await owner.AcquireAsync(resolution, token).ConfigureAwait(false);
                try
                {
                    protectedRead = work?.CopyFrozen(sourceId) == true;
                    if (protectedRead && work?.CopyWorld(sourceId) is { } frozenWorld)
                    {
                        var relative = Path.GetRelativePath(MinecraftTargetGuard.Canonical(folder.Path),
                            MinecraftTargetGuard.Canonical(frozenWorld)).Replace('\\', '/');
                        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                            throw new IOException(I18n.GetString("FolderCopy_CoordinationUnavailable"));
                        sharedPrefix = relative == "." ? "" : relative + "/";
                    }
                    if (lease?.LiveReadDeadline.CanBeCanceled == true && !protectedRead)
                        throw new InvalidOperationException(I18n.GetString("FolderCopy_CoordinationUnavailable"));
                    if (lease?.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) == true)
                        throw new IOException(OperationDiagnosticFormatter.Summary(lease.Diagnostics));
                    diskOnlyWarning = lease?.Diagnostics.FirstOrDefault(d => d.Code == "minerewind.consistency_raw_source");
                    string? uncoordinatedWorld = null;
                    if (diskOnlyWarning is not null)
                    {
                        if (!managedJava || guard is null || protectedRead || !CanReadUncoordinatedFolderCopy(config, options)
                            || !diskOnlyWarning.Arguments.TryGetValue("relativeWorldPath", out uncoordinatedWorld))
                            throw new IOException(I18n.GetString("FolderCopy_CoordinationUnavailable"));
                    }
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(token, lease?.LiveReadDeadline ?? default,
                        lease?.CaptureCancellation ?? default, owner?.CaptureCancellation ?? default, owner?.ChannelInvalidation ?? default);
                    await Stage("FolderCopy_Reading");
                    try
                    {
                        if (managedJava)
                        {
                            var live = await PluginV3BackupSourceResolver.ResolveAsync(config, folder, read.Token).ConfigureAwait(false);
                            if (live.IsBlocked || live.EffectiveBoundary.Fingerprint != resolution.EffectiveBoundary.Fingerprint
                                || live.CopyExclusions?.Fingerprint != resolution.CopyExclusions?.Fingerprint)
                                throw new IOException(I18n.GetString("FolderCopy_CoordinationUnavailable"));
                            await using var provider = PluginV3BackupSession.Create(live);
                            await provider.PrepareMetadataRequirementsAsync(read.Token).ConfigureAwait(false);
                            mustRead.UnionWith(provider.MetadataPaths);
                        }
                        await session.SealAsync(read.Token, coordinatedLiveRead: protectedRead, uncoordinatedWorld: uncoordinatedWorld).ConfigureAwait(false);
                        if (managedJava && session.RiskPaths.Count != 0)
                        {
                            await using var validator = PluginV3BackupSession.Create(resolution);
                            using var captured = session.OpenRiskView(64, 128L * 1024 * 1024);
                            var findings = await validator.ValidateCapturedSourceAsync(session.RiskPaths, captured, read.Token).ConfigureAwait(false);
                            if (findings is null || session.RiskPaths.Any(path => !findings.Any(f => f.RelativePath == path
                                && f.Status == CapturedFileStatus.NoKnownDefect)))
                                throw new IOException(I18n.GetString("FolderCopy_UnverifiedSource"));
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && read.IsCancellationRequested)
                    { throw new IOException(I18n.GetString("FolderCopy_LiveReadExpired")); }
                }
                finally
                {
                    // 即使封存失败或用户取消，也用独立的有界令牌释放原冻结步骤。
                    if (lease is not null && owner is not null)
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                        await owner.ReportSourceReadCompletedAsync(sourceId, cleanup.Token).ConfigureAwait(false);
                    }
                }
                if (work?.CopyReleaseUnknown(sourceId) == true || protectedRead && work?.CopyThawed(sourceId) != true)
                    throw new IOException(I18n.GetString("FolderCopy_ReleaseUnconfirmed"));
            }
            finally { guard?.Release(); }
            token.ThrowIfCancellationRequested();
            await Stage(verify ? "FolderCopy_Verifying" : protectedRead ? "FolderCopy_ReleasedInstalling" : "FolderCopy_Installing");
            result = await session.InstallAsync(token).ConfigureAwait(false);
            issues.AddRange(result.Issues);
            if (result.Complete)
            {
                warnings = OperationDiagnosticFormatter.Snapshot((owner?.DiagnosticsForSource(sourceId) ?? [])
                    .Concat(diskOnlyWarning is null ? [] : [diskOnlyWarning]).Where(d => d.Severity == DiagnosticSeverity.Warning));
                outcome = warnings.Count != 0 ? OperationOutcome.SuccessWithWarnings
                    : result.Changed ? OperationOutcome.Success : OperationOutcome.NoChanges;
            }
            else code = "copy_incomplete";
        }
        catch (FolderCopyException error) { issues.Add(error.Issue); code = "copy_incomplete"; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { outcome = OperationOutcome.Canceled; }
        catch (Exception error)
        {
            var diagnostics = owner?.DiagnosticsForSource(sourceId).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray() ?? [];
            message = diagnostics.Length == 0 ? error.Message : OperationDiagnosticFormatter.Summary(diagnostics);
            code = diagnostics.FirstOrDefault()?.Code ?? "copy_incomplete";
        }
        finally
        {
            result ??= session?.Result;
            session?.Dispose();
        }
        if (work?.CopyReleaseUnknown(sourceId) == true)
        {
            // An acknowledgement from another session can never resolve the original game's release.
            message = I18n.GetString("FolderCopy_ReleaseUnconfirmed");
            code = "game_release_unconfirmed";
            outcome = OperationOutcome.Failed;
            warnings = [];
        }
        var locked = issues.FirstOrDefault(i => i.Side == "source" && i.Phase == "read" && i.NativeErrorCode is 32 or 33
            && !string.IsNullOrEmpty(i.RelativePath));
        if (issues.Count != 0)
        {
            var diagnostics = issues.Take(20).Select(i => I18n.Format("FolderCopy_Issue", i.Side, i.Phase, i.RelativePath,
                i.NativeErrorCode?.ToString() ?? "-", i.Message));
            message = string.Join(Environment.NewLine, new[] { message, locked is null ? "" : I18n.Format("FolderCopy_SourceLocked", locked.RelativePath) }
                .Where(line => line.Length > 0).Concat(diagnostics));
        }
        bool success = outcome is OperationOutcome.Success or OperationOutcome.NoChanges or OperationOutcome.SuccessWithWarnings;
        string summary = verify && success ? I18n.GetString("FolderCopy_Verified")
            : I18n.Format("FolderCopy_ResultSummary", (result?.Added ?? 0) + (result?.Updated ?? 0),
                result?.Unchanged ?? 0, result?.Retained ?? 0, issues.Count == 0 && outcome == OperationOutcome.Failed ? 1 : issues.Count);
        await RunOnUIAsync(() =>
        {
            task.IsSuccess = success;
            task.IsCanceled = outcome == OperationOutcome.Canceled;
            task.Status = task.IsCanceled ? I18n.GetString("NotificationCenter_Result_Canceled") : summary;
            task.ErrorMessage = message;
            task.WarningDiagnostics = warnings;
            task.CopyLockedSourcePath = locked?.RelativePath;
            task.CopyConflicts = destination is null ? [] : issues.Where(i => i.ObservedTargetDigest is not null)
                .Select(i => new FolderCopyConflict(i.RelativePath, i.ObservedTargetDigest!, Path.GetFullPath(destination))
                { ConfigId = config.Id, FolderId = folder.Id, SourceRoot = Path.GetFullPath(folder.Path) }).ToArray();
            task.FolderCopyCanRetry = !success && (issues.Count == 0 || issues.Any(i => i.Retryable));
            task.IsIndeterminate = false;
            task.IsCompleted = true;
            displayedFolder.ExecutionStatus = task.StatusSemantic;
            displayedFolder.StatusText = task.Status;
        }).ConfigureAwait(false);
        await SourceBackupReceipt.RecordAsync(config.Id, displayedFolder, task,
            success ? warnings.Count != 0 ? "Warning" : verify ? "Verified" : result?.Changed == true ? "Copied" : "NoChange"
                : outcome == OperationOutcome.Canceled ? "Canceled" : "Failed",
            destination, result?.LastCompleteUtc, warnings.Count == 0 ? summary
                : summary + Environment.NewLine + OperationDiagnosticFormatter.Summary(warnings)).ConfigureAwait(false);
        return new()
        {
            FolderId = sourceId, FolderName = folder.DisplayName, FolderPath = folder.Path, Task = task, CopyResult = result,
            OperationOutcome = outcome, CopyFailureCode = code, ErrorMessage = message, ErrorSummary = message,
            WarningDiagnostics = warnings,
            Status = !success ? BackupSourceExecutionStatus.Failed : result?.Changed == true ? BackupSourceExecutionStatus.Copied : BackupSourceExecutionStatus.Reused
        };

        Task Stage(string key) => RunOnUIAsync(() => task.Status = I18n.GetString(key));
    }
}
