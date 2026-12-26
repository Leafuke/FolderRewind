using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.Operations;

namespace FolderRewind.Services.Plugins.V3;

/// <summary>
/// 负责单个备份源的捕获会话生命周期：一致性租约（Consistency Lease）获取、
/// Host 读取视图上的版本元数据捕获及会话完成清理。
/// 消费已经冻结的 <see cref="PluginV3BackupSourceResolution"/>，不再重复解析策略或有效边界。
/// </summary>
internal sealed class PluginV3BackupSession : IAsyncDisposable
{
    private readonly PluginV3CaptureLeaseOwner _captureLeaseOwner = new();
    private readonly PluginV3BackupSourceResolution _resolution;
    private readonly List<PluginDiagnostic> _diagnostics;
    private PluginOperationLease? _artifactOperation;
    private IConsistencyLease? _runSourceLease;
    private IReadOnlyList<string> _metadataPaths = [];
    internal PluginOperationLease? ArtifactOperation => _artifactOperation;

    public PluginV3BackupSession(PluginV3BackupSourceResolution resolution)
    {
        _resolution = resolution ?? throw new ArgumentNullException(nameof(resolution));
        _diagnostics = resolution.Diagnostics.ToList();
    }

    public PluginV3BackupSourceResolution SourceResolution => _resolution;
    public BackupConfig EffectiveConfig => _resolution.EffectiveConfig;
    public ManagedFolder EffectiveFolder => _resolution.EffectiveFolder;
    public OperationResolution Resolution => _resolution.Resolution;
    public EffectiveSourceBoundarySnapshot EffectiveBoundary => _resolution.EffectiveBoundary;
    public IReadOnlyList<PluginDiagnostic> Diagnostics => _diagnostics;
    public bool IsBlocked => _resolution.IsBlocked;
    public string SourcePath => _runSourceLease?.SourcePath ?? _captureLeaseOwner.SourcePath ?? EffectiveFolder.Path;
    internal CancellationToken SourceCaptureCancellation => _runSourceLease?.CaptureCancellation ?? CancellationToken.None;
    internal CancellationToken LiveReadDeadline => _runSourceLease?.LiveReadDeadline ?? CancellationToken.None;
    internal bool IsManagedJavaSource => _resolution.ConfigSnapshot?.Kind is { } kind
        && kind.OwnerId.Value == PluginV3OfflineUpgradeService.MineRewindId && kind.KindId == "minecraft-saves";
    public IReadOnlyList<string> MetadataPaths => _metadataPaths;

    internal async ValueTask<IReadOnlyList<CapturedFileFinding>?> ValidateCapturedSourceAsync(
        IReadOnlyList<string> risks, ICapturedSourceView view, CancellationToken token)
    {
        if (_resolution.PluginId is null || _resolution.ConfigSnapshot is null || _resolution.FolderSnapshot is null)
            return null;
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IBackupConsistencyCapability>(
            _resolution.PluginId.Value, c => c.Kind == _resolution.ConfigSnapshot.Kind && c is ICapturedSourceValidator, token);
        if (lease?.Capability is not ICapturedSourceValidator validator) return null;
        using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
        return await validator.ValidateCapturedSourceAsync(new(_resolution.ConfigSnapshot, _resolution.FolderSnapshot, risks, view),
            lease.Context).ConfigureAwait(false);
    }

    public async ValueTask PrepareMetadataRequirementsAsync(CancellationToken token)
    {
        _metadataPaths = [];
        if (_resolution.PluginId is null || _resolution.ConfigSnapshot is null || _resolution.FolderSnapshot is null) return;
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IVersionMetadataProviderCapability>(
            _resolution.PluginId.Value, c => c.Kind == _resolution.ConfigSnapshot.Kind, token);
        if (lease is null) return;
        try
        {
            using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
            var paths = await lease.Capability.GetRequiredSourcePathsAsync(_resolution.ConfigSnapshot, _resolution.FolderSnapshot, lease.Context);
            if (paths.Count > 64) throw new InvalidDataException("Metadata input request exceeds its quota.");
            _metadataPaths = paths.Select(ArtifactPathRules.NormalizeRelativePath).Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        { _diagnostics.Add(new("plugin.version_metadata_capture_failed", DiagnosticSeverity.Warning, "VersionMetadata",
            _resolution.PluginId.Value.Value, new Dictionary<string, string> { ["message"] = ex.Message })); }
    }

    public static async ValueTask<PluginV3BackupSession> PrepareAsync(
        BackupConfig originalConfig,
        ManagedFolder originalFolder,
        CancellationToken cancellationToken = default)
    {
        var resolution = await PluginV3BackupSourceResolver.ResolveAsync(
            originalConfig,
            originalFolder,
            cancellationToken).ConfigureAwait(false);
        return new PluginV3BackupSession(resolution);
    }

    public static PluginV3BackupSession Create(PluginV3BackupSourceResolution resolution)
        => new(resolution);

    public async ValueTask AcquireConsistencyAsync(CancellationToken cancellationToken = default,
        Func<CancellationToken, ValueTask>? revalidateStoppedSource = null)
    {
        if (revalidateStoppedSource is not null)
            await revalidateStoppedSource(cancellationToken).ConfigureAwait(false);
        if (_resolution.PluginId is null || _resolution.ConfigSnapshot is null || _resolution.FolderSnapshot is null) return;
        if (NativeHistoryArtifactTransformPolicy.IsExperimentalEnabled(EffectiveConfig.ArtifactTransformPolicy))
            _artifactOperation = PluginV3RuntimeService.Runtime.TryAcquireOperation(new(EffectiveConfig.ArtifactTransformPolicy!.Transformer.PluginId), cancellationToken)
                ?? throw new InvalidOperationException("Native operation session unavailable.");
        if (revalidateStoppedSource is not null) return;
        if (NativeRestoreSafetyCaptureContext.Current is { } restoreCapture)
        {
#if MINECRAFT_COORDINATION_UI_ACCEPTANCE
            Development.NativeArtifactAcceptance.Observe("restore-safety-source-read");
#endif
            await restoreCapture.ValidateAsync(cancellationToken, EffectiveConfig.Id, _resolution.FolderSnapshot.FolderId).ConfigureAwait(false);
            return;
        }
        if (PluginV3BackupRunOwner.Current is { } run && run.ConfigId == EffectiveConfig.Id)
        {
            _runSourceLease = await run.AcquireAsync(_resolution, cancellationToken).ConfigureAwait(false);
            _diagnostics.AddRange(_runSourceLease.Diagnostics);
            return;
        }
        await _captureLeaseOwner.AcquireAsync(
            PluginV3RuntimeService.Runtime,
            _resolution.PluginId.Value,
            _resolution.ConfigSnapshot,
            _resolution.FolderSnapshot,
            _resolution.Intent,
            _diagnostics,
            cancellationToken,
            EffectiveConfig.ArtifactTransformPolicy?.Transformer.PluginId == _resolution.PluginId.Value.Value ? _artifactOperation : null).ConfigureAwait(false);
    }

    public async ValueTask<PluginV3VersionMetadataCaptureResult> CaptureVersionMetadataAsync(
        CancellationToken cancellationToken = default, string? stagedSourcePath = null,
        IVersionMetadataSourceView? sourceView = null)
    {
        if (_resolution.PluginId is null || _resolution.ConfigSnapshot is null || _resolution.FolderSnapshot is null)
            return PluginV3VersionMetadataCaptureResult.Empty;
        var operation = EffectiveConfig.ArtifactTransformPolicy?.Transformer.PluginId == _resolution.PluginId.Value.Value ? _artifactOperation : null;
        using var lease = operation is null ? PluginV3RuntimeService.Runtime.TryAcquire<IVersionMetadataProviderCapability>(
            _resolution.PluginId.Value, capability => capability.Kind == _resolution.ConfigSnapshot.Kind, cancellationToken) : null;
        var capability = operation?.Find<IVersionMetadataProviderCapability>(c => c.Kind == _resolution.ConfigSnapshot.Kind) ?? lease?.Capability;
        var context = operation?.Context ?? lease?.Context;
        if (capability is null || context is null) return PluginV3VersionMetadataCaptureResult.Empty;
        var stableSourcePath = stagedSourcePath;
        if (stableSourcePath is null && sourceView is null)
        {
            // A successful ordinary source lease intentionally has no stable metadata view.
            // Metadata is optional; consistency diagnostics already describe any degraded world capture.
            if (_captureLeaseOwner.SourcePath is not null) return PluginV3VersionMetadataCaptureResult.Empty;
            var diagnostic = new PluginDiagnostic(
                "plugin.version_metadata_stable_view_unavailable",
                DiagnosticSeverity.Warning,
                "VersionMetadata",
                _resolution.PluginId.Value.Value,
                new Dictionary<string, string>());
            _diagnostics.Add(diagnostic);
            return new PluginV3VersionMetadataCaptureResult([], [ToHistoryDiagnostic(diagnostic)]);
        }

        try
        {
            using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
            var result = await capability.CaptureAsync(
                new VersionMetadataCaptureRequest(
                    _resolution.ConfigSnapshot,
                    _resolution.FolderSnapshot,
                    sourceView ?? new StableCaptureSourceView(stableSourcePath!)),
                context).ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(result);
            ArgumentNullException.ThrowIfNull(result.Snapshots);
            ArgumentNullException.ThrowIfNull(result.Diagnostics);
            if (result.Snapshots.Count > 8)
                throw new InvalidDataException("Version metadata provider exceeded the snapshot count quota.");

            var candidates = new List<VersionMetadataCandidate>();
            var identities = new Dictionary<(string SchemaId, int SchemaVersion), byte[]>();
            foreach (var snapshot in result.Snapshots)
            {
                ArgumentNullException.ThrowIfNull(snapshot);
                // 先用领域构造器验证 identity/payload quota，避免坏 metadata 延迟到权威提交时才阻断备份。
                var validated = VersionMetadataSnapshot.Create(
                    VersionId.New(),
                    _resolution.PluginId.Value.Value,
                    snapshot.SchemaId,
                    snapshot.SchemaVersion,
                    snapshot.Payload,
                    DateTimeOffset.UnixEpoch);
                var canonicalPayload = HistoryPackCodec.Canonicalize(snapshot.Payload);
                var key = (validated.SchemaId, validated.SchemaVersion);
                if (identities.TryGetValue(key, out var existing))
                {
                    if (!existing.AsSpan().SequenceEqual(canonicalPayload))
                        throw new InvalidDataException("Version metadata provider returned conflicting semantic identities.");
                    continue;
                }
                identities.Add(key, canonicalPayload);
                candidates.Add(new VersionMetadataCandidate(
                    _resolution.PluginId.Value.Value,
                    validated.SchemaId,
                    validated.SchemaVersion,
                    snapshot.Payload));
            }

            var normalizedDiagnostics = result.Diagnostics
                .Select(item => item with { Severity = DiagnosticSeverity.Warning })
                .ToArray();
            var diagnostics = normalizedDiagnostics.Select(ToHistoryDiagnostic).ToArray();
            _diagnostics.AddRange(normalizedDiagnostics);
            return new PluginV3VersionMetadataCaptureResult(candidates, diagnostics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var pluginDiagnostic = new PluginDiagnostic(
                "plugin.version_metadata_capture_failed",
                DiagnosticSeverity.Warning,
                "VersionMetadata",
                _resolution.PluginId.Value.Value,
                new Dictionary<string, string> { ["message"] = ex.Message });
            _diagnostics.Add(pluginDiagnostic);
            return new PluginV3VersionMetadataCaptureResult(
                [],
                [ToHistoryDiagnostic(pluginDiagnostic)]);
        }
    }

    public async ValueTask CompleteCaptureAsync()
    {
        try
        {
            var runLease = Interlocked.Exchange(ref _runSourceLease, null);
            if (runLease is not null) await runLease.DisposeAsync().ConfigureAwait(false);
            await _captureLeaseOwner.CompleteAsync().ConfigureAwait(false);
        }
        finally { System.Threading.Interlocked.Exchange(ref _artifactOperation, null)?.Dispose(); }
    }

    public async ValueTask DisposeAsync() => await CompleteCaptureAsync().ConfigureAwait(false);

    private static HistoryDiagnostic ToHistoryDiagnostic(PluginDiagnostic diagnostic)
        => new(
            diagnostic.Code,
            HistoryDiagnosticSeverity.Warning,
            diagnostic.Arguments.GetValueOrDefault("message") ?? diagnostic.Code);

    private sealed class StableCaptureSourceView : IVersionMetadataSourceView
    {
        private static readonly ArtifactContentHandle Content = new("capture-source");
        private readonly HostArtifactReadService _read;

        public StableCaptureSourceView(string stableSourcePath)
            => _read = new HostArtifactReadService(
                new Dictionary<ArtifactContentHandle, string> { [Content] = stableSourcePath });

        public ValueTask<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken)
            => _read.OpenReadAsync(Content, relativePath, cancellationToken);
    }
}

internal sealed record PluginV3VersionMetadataCaptureResult(
    IReadOnlyList<VersionMetadataCandidate> Candidates,
    IReadOnlyList<HistoryDiagnostic> Diagnostics)
{
    public static PluginV3VersionMetadataCaptureResult Empty { get; } = new([], []);
}
