using FolderRewind.History.Application;
using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class BackupService
{
    /// <summary>One live read owns its input across retries. No reread after releasing coordination.</summary>
    private sealed class CaptureReadScope(PluginV3BackupSourceResolution resolution, SourceId sourceId,
        CancellationTokenSource? coordinatedCancellation) : IAsyncDisposable
    {
        private SourceCaptureInput? _input;
        private CancellationTokenRegistration _domainCancellation;
        private CancellationTokenRegistration _disconnected;
        private bool _sessionClosed;

        internal PluginV3BackupSession Session { get; } = PluginV3BackupSession.Create(resolution);
        internal SourceCaptureInput Input => _input ?? throw new InvalidOperationException("No active capture input.");
        internal WorkspaceSourceDirectory? Directory { get; set; }

        internal async Task AcquireAsync(CancellationToken token, Func<CancellationToken, ValueTask>? revalidateStoppedSource)
        {
            await Session.AcquireConsistencyAsync(token, revalidateStoppedSource).ConfigureAwait(false);
            _domainCancellation = Session.SourceCaptureCancellation.Register(CancelLiveRead);
            if (Session.SourceCaptureCancellation.CanBeCanceled && PluginV3BackupRunOwner.Current is { } owner)
                _disconnected = owner.ChannelInvalidation.Register(CancelLiveRead);
            await Session.PrepareMetadataRequirementsAsync(token).ConfigureAwait(false);
        }

        private void CancelLiveRead()
        {
            if (PluginV3BackupRunOwner.Current?.IsSourceReadCompleted(sourceId.Value) != true)
                coordinatedCancellation?.Cancel();
        }

        internal void StopObserving()
        {
            _disconnected.Dispose();
            _domainCancellation.Dispose();
            _disconnected = _domainCancellation = default;
        }

        internal SourceCaptureInput ReadInput(string sourcePath, SourceCaptureBaseline? baseline, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (PluginV3BackupRunOwner.Current?.IsSourceReadCompleted(sourceId.Value) == true)
                throw new InvalidOperationException("Source read is already complete.");
            ReleaseInput();
            _input = ReadCaptureInput(sourcePath, Session.EffectiveConfig, Session.EffectiveFolder,
                sourceId, Session.EffectiveBoundary, baseline, token);
            _input.MetadataPaths = Session.MetadataPaths;
            return _input;
        }

        internal async ValueTask SealAsync()
        {
            if (PluginV3BackupRunOwner.Current is not { } run || run.IsSourceReadCompleted(sourceId.Value)) return;
            if (Directory is not null && !Directory.Matches(WorkspaceSourceDirectory.TryRead(Directory.LogicalPath)))
                Directory = null;
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await run.ReportSourceReadCompletedAsync(sourceId.Value, release.Token).ConfigureAwait(false);
        }

        internal void ReleaseInput() => Interlocked.Exchange(ref _input, null)?.Dispose();

        public async ValueTask DisposeAsync()
        {
            if (_sessionClosed) return;
            _sessionClosed = true;
            try
            {
                StopObserving();
                ReleaseInput();
            }
            finally { await Session.DisposeAsync().ConfigureAwait(false); }
        }

        internal async Task<SourceCaptureResult> CaptureArchiveAsync(CoreCaptureRun coreRun,
            string sourcePath, string backupSubDir, string? originalSourcePath, string comment, BackupTask task,
            CancellationToken cancellationToken, BackupMode mode, SourceCaptureBaseline? baseline,
            string fullReason = "configured_mode", bool retryAllowed = true)
        {
            var runtimeConfig = Session.EffectiveConfig;
            var runtimeFolder = Session.EffectiveFolder;
            var captureScope = CaptureScopePolicy.Determine(Session.EffectiveBoundary, Session.EffectiveBoundary);
            var useNative = NativeArtifactHostService.IsIncrementalPolicy(runtimeConfig);
            for (var attempt = 0; ; attempt++)
            {
                using var deadline = attempt != 0 || useNative
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, coreRun.Deadline) : null;
                var token = deadline?.Token ?? cancellationToken;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (attempt != 0) ReadInput(sourcePath, baseline, token);
                    return mode == BackupMode.Smart
                        ? await DoSmartBackupAsync(sourceId, captureScope, sourcePath, backupSubDir, baseline, task.FolderName,
                            runtimeConfig, runtimeFolder.SourceScope, comment, task, Input, token, coreRun).ConfigureAwait(false)
                        : await DoFullBackupAsync(sourceId, captureScope, sourcePath, backupSubDir, baseline, task.FolderName,
                            runtimeConfig, runtimeFolder.SourceScope, fullReason, comment, task, originalSourcePath,
                            Input, token, coreRun).ConfigureAwait(false);
                }
                catch (CaptureRejectedException error) when (error.RetryPaths is { } paths && attempt == 0 && retryAllowed
                    && !token.IsCancellationRequested && coreRun.CanRetry)
                {
                    coreRun.MustRecheck.UnionWith(paths);
                    HistoryOperationDiagnostics.Current?.Count("capture-source-retries");
                    Log($"[History] Retrying Source {sourceId} after {error.Code}.", LogLevel.Info);
                }
                catch (CaptureInputException error) when (error.InnerException is CaptureSourceChangedException { Replan: true }
                    && attempt == 0 && retryAllowed && !token.IsCancellationRequested && coreRun.CanRetry)
                {
                    HistoryOperationDiagnostics.Current?.Count("capture-source-retries");
                    Log($"[History] Replanning Source {sourceId} after its input changed.", LogLevel.Info);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && token.IsCancellationRequested)
                {
                    throw new CaptureRejectedException("capture.source_changed", I18n.GetString("OperationDiagnostic_CoordinationWindowExpired"));
                }
            }
        }
    }

    private static async Task<(SourceCaptureBaseline? Baseline, CaptureConcurrencyFence? Fence)> PrepareCaptureBaselineAsync(
        BackupConfig config, BackupConfig runtimeConfig, HistoryRuntime operationRuntime,
        NativeHistoryConfigurationOperationGate.Lease operationLease, SourceId sourceId, bool forceIndependentCapture,
        CancellationToken cancellationToken)
    {
        var useNative = NativeArtifactHostService.IsIncrementalPolicy(runtimeConfig);
        CaptureConcurrencyFence? captureFence = null;
        if (useNative)
        {
            var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config, cancellationToken).ConfigureAwait(false);
            var workspace = (await history.WorkspaceStore.LoadAsync(cancellationToken).ConfigureAwait(false)).Value;
            var baseVersion = workspace?.GetSourceState(sourceId).BaseVersionId;
            var tips = baseVersion is { } id ? await history.Query.GetMaterializationPolicyTipsAsync(id, cancellationToken).ConfigureAwait(false) : [];
            captureFence = new(workspace?.StateRevision ?? -1, baseVersion, tips.Select(t => t.UpdateId).ToImmutableArray());
        }
        var captureBaseline = forceIndependentCapture ? null : await NativeHistoryCoreGateway.LoadCaptureBaselineInsideOperationAsync(
            operationRuntime,
            operationLease,
            sourceId,
            cancellationToken).ConfigureAwait(false);
        if (captureBaseline?.ArtifactRootId is not null && useNative
            && !await NativeArtifactHostService.IsIncrementalBaselineAvailableAsync(
                operationRuntime, runtimeConfig, captureBaseline, cancellationToken).ConfigureAwait(false))
        {
            var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config, cancellationToken).ConfigureAwait(false);
            await history.CaptureBaselines.RemoveAsync(sourceId, captureBaseline.Revision, cancellationToken).ConfigureAwait(false);
            captureBaseline = null;
        }
        if (!forceIndependentCapture && captureBaseline is null && useNative)
            captureBaseline = await NativeArtifactHostService.RebuildIncrementalBaselineAsync(
                operationRuntime, runtimeConfig, sourceId.Value, cancellationToken).ConfigureAwait(false);
        if (!forceIndependentCapture && captureBaseline is null && !useNative)
        {
            var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config, cancellationToken).ConfigureAwait(false);
            var archive = new SevenZipHistoryArchiveBackend(config);
            var engine = new FolderRewind.History.Representation.RepresentationRuntime(
            [new FolderRewind.History.Representation.CoreArchiveRepresentationHandler(archive),
             new FolderRewind.History.Representation.SmartDeltaRepresentationHandler(archive)]);
            captureBaseline = await HistoryCaptureBaselineRepair.RebuildAsync(history, engine, sourceId, cancellationToken).ConfigureAwait(false);
        }
        return (captureBaseline, captureFence);
    }
}
