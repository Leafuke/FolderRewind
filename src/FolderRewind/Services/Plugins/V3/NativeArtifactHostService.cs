using System;
using System.IO;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Services.Plugins.V3;

internal static class NativeArtifactHostService
{
    internal static string SourcePathFingerprint(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant())));
    internal static bool IsIncrementalPolicy(BackupConfig config)
        => NativeHistoryArtifactTransformPolicy.IsIncremental(config.ArtifactTransformPolicy);

    // The per-source policy view is not a registered project. Re-entering the gateway with that
    // view would replace the runtime's restore-replay callback with an incomplete source list.
    internal static async Task<SourceCaptureBaseline?> RebuildIncrementalBaselineAsync(
        HistoryRuntime history, BackupConfig config, Guid sourceId, CancellationToken token)
    {
        var workspace = (await history.WorkspaceStore.LoadAsync(token)).Value;
        var state = workspace?.SourceBaselines.SingleOrDefault(s => s.SourceId.Value == sourceId);
        if (state?.Relation != History.LocalState.WorkspaceBaselineRelation.Exact || state.RequiresFullCapture || state.BaseVersionId is not { } version) return null;
        var representations = (await history.Query.GetAllRepresentationsAsync(token)).Where(r => r.VersionId == version
            && r.Kind == RepresentationKind.PluginArtifact && r.RepresentationSpecificMetadata.GetValueOrDefault("incrementalEvidence") == "2")
            .OrderBy(r => r.RepresentationId.ToString(), StringComparer.Ordinal);
        var store = Store(config);
        foreach (var representation in representations)
        {
            try
            {
                var root = new ArtifactId(Guid.Parse(representation.RepresentationSpecificMetadata["artifactRootId"]));
                await using var read = await store.OpenLazyAsync(root, token);
                if (!CanReuseBaseline(config, sourceId, root, read, token)) continue;
                var evidence = await IncrementalCaptureEvidence.ReadAsync(read, root, token);
                if (evidence.SourceId != sourceId || evidence.VersionId != version.ToString()
                    || evidence.RepresentationId != representation.RepresentationId.ToString()
                    || evidence.Fingerprint() != representation.StateFingerprint) throw new InvalidDataException("Capture evidence mismatch.");
                var current = await history.CaptureBaselines.LoadAsync(new(sourceId), token);
                return new(new(sourceId), current?.Revision ?? -1, version, representation.RepresentationId, RepresentationKind.PluginArtifact,
                    store.PayloadPath(read.Nodes.Single(n => n.ArtifactId == root)), evidence.CapturesSinceCheckpoint,
                    evidence.FileStates.ToImmutableSortedDictionary(StringComparer.Ordinal), evidence.BoundaryFingerprint)
                { ArtifactRootId = root.Value, EvidenceIdentity = representation.RepresentationSpecificMetadata["captureEvidenceSha256"],
                    RequiresContentValidation = true, ContentRealizationId = state.ContentRealizationId, Directories = [.. evidence.Directories] };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException) { /* Try another representation of this exact Version only. */ }
        }
        return null;
    }

    internal static async Task<bool> IsIncrementalBaselineAvailableAsync(
        HistoryRuntime history, BackupConfig config, SourceCaptureBaseline baseline, CancellationToken token)
    {
        if (baseline.ArtifactRootId is not { } root) return false;
        try
        {
            var workspace = (await history.WorkspaceStore.LoadAsync(token)).Value;
            var state = workspace?.GetSourceState(baseline.SourceId);
            if (state?.Relation != History.LocalState.WorkspaceBaselineRelation.Exact || state.RequiresFullCapture
                || state.BaseVersionId != baseline.BaseVersionId) return false;
            await using var lease = await Store(config).OpenLazyAsync(new(root), token);
            return CanReuseBaseline(config, baseline.SourceId.Value, new(root), lease, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { return false; }
    }

    private static bool CanReuseBaseline(BackupConfig config, Guid sourceId, ArtifactId root, NativeArtifactReadLease read, CancellationToken token)
    {
        var owner = config.ArtifactTransformPolicy?.Transformer?.PluginId;
        if (string.IsNullOrWhiteSpace(owner)) return false;
        var plugin = new PluginId(owner);
        var runtime = PluginV3RuntimeService.Runtime;
        var manifest = runtime.GetActiveManifest(plugin);
        if (manifest is null || read.Nodes.Any(n => n.ConfigId != config.Id || n.FolderId != sourceId
            || n.Format.OwnerId.Value != owner || !SupportsStoredNode(manifest, n))) return false;
        var rootStrategy = read.Nodes.Single(n => n.ArtifactId == root).RestoreStrategyId;
        using var materializer = runtime.TryAcquire<IRestoreMaterializerCapability>(plugin,
            m => m.RestoreStrategyId == rootStrategy && m is IArtifactFileViewProvider, token);
        return materializer is not null;
    }

    private static bool SupportsStoredNode(PluginManifestContract manifest, ArtifactLedgerEntry node) =>
        manifest.ArtifactFormats.Any(f => f.Format == node.Format && f.MinimumVersion <= node.FormatVersion && f.MaximumVersion >= node.FormatVersion)
        && manifest.RestoreStrategies.Any(s => s.RestoreStrategyId == node.RestoreStrategyId
            && s.SupportedCompleteness.Contains(node.Completeness)
            && s.SupportedFormats.Any(f => f.Format == node.Format && f.MinimumVersion <= node.FormatVersion && f.MaximumVersion >= node.FormatVersion));

    internal static async Task<SourceCaptureBaseline> RevalidateStatisticsAsync(BackupConfig config, SourceCaptureReadLease source,
        SourceCaptureBaseline baseline, System.Collections.Generic.IReadOnlyDictionary<string, SourceCaptureFileState> current, CancellationToken token)
    {
        using var timing = HistoryOperationDiagnostics.Current?.Measure("native-baseline-validation");
        await using var read = await Store(config).OpenLazyAsync(new(baseline.ArtifactRootId!.Value), token);
        var evidence = await IncrementalCaptureEvidence.ReadAsync(read, new(baseline.ArtifactRootId.Value), token);
        var states = baseline.FileStates.ToBuilder();
        foreach (var file in evidence.Files)
        {
            if (!current.TryGetValue(file.RelativePath, out var stat)) continue;
            await using var input = await source.OpenCapturedReadAsync(file.RelativePath, token);
            var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(input, token));
            HistoryOperationDiagnostics.Current?.Count("native-baseline-content-files");
            HistoryOperationDiagnostics.Current?.Count("native-baseline-content-bytes", input.Length);
            states[file.RelativePath] = input.Length == file.Length && StringComparer.OrdinalIgnoreCase.Equals(hash, file.Sha256)
                ? stat : new SourceCaptureFileState(-1, DateTime.MinValue);
        }
        return baseline with { FileStates = states.ToImmutable(), RequiresContentValidation = false };
    }
    internal static async ValueTask<IAsyncDisposable> AcquireCompatibilityGuardAsync(PluginManifestContract manifest, CancellationToken token)
    {
        var gates = new System.Collections.Generic.List<IDisposable>();
        try
        {
            var stores = ConfigService.CurrentConfig.BackupConfigs.Where(c => !string.IsNullOrWhiteSpace(c.DestinationPath))
                .Select(c => (Config: c, Root: NativeArtifactStore.ForConfig(c.DestinationPath, c.Id)))
                .Where(p => Directory.Exists(p.Root)).DistinctBy(p => p.Root, StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Root, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var item in stores)
            {
                var store = Store(item.Config); gates.Add(await store.EnterAsync(token));
                _ = store.Pending(); // fail closed for corrupt intents during update
                foreach (var node in (await store.Ledger.LoadAsync(token)).Artifacts.Where(a => a.Format.OwnerId.Value == manifest.PluginId.Value))
                {
                    if (!SupportsStoredNode(manifest, node))
                        throw new InvalidDataException("Candidate cannot read protected native Artifact format.");
                }
            }
            return new CompatibilityGuard(gates);
        }
        catch { foreach (var gate in gates.AsEnumerable().Reverse()) gate.Dispose(); throw; }
    }
    private sealed class CompatibilityGuard(System.Collections.Generic.List<IDisposable> gates) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { foreach (var gate in gates.AsEnumerable().Reverse()) gate.Dispose(); return ValueTask.CompletedTask; }
    }
    internal static async Task RecoverInsideOperationAsync(BackupConfig config, HistoryRuntime history,
        NativeHistoryConfigurationOperationGate.Lease operation, CancellationToken token)
    {
        operation.Require(history.ConfigId);
        if (string.IsNullOrWhiteSpace(config.DestinationPath)
            || !Directory.Exists(NativeArtifactStore.ForConfig(config.DestinationPath, config.Id))) return;
        var store = Store(config, deferGarbage: true);
        await NativeArtifactHistoryRecovery.RecoverAsync(history, store, token).ConfigureAwait(false);
        await History.Cloud.NativeArtifactReplicaService.CompleteJobsAsync(store,
            history.CloudJobs.Read().Jobs.Where(j => j.Protection != History.Cloud.CloudProtectionDisposition.Held).Select(j => j.JobId), token).ConfigureAwait(false);
    }
    internal static NativeArtifactStore Store(BackupConfig config, IArtifactEnvelopeCodec? codec = null, bool deferGarbage = false)
        => new(HistoryRestoreWorkspacePlanner.ResolvePath(NativeArtifactStore.ForConfig(config.DestinationPath, config.Id)), codec ?? new SevenZipHistoryArchiveBackend(config)
#if NATIVE_ARTIFACT_ACCEPTANCE
            , Development.NativeArtifactAcceptance.Observe
#endif
            ) { DeferGarbageRecovery = deferGarbage,
                ProtectReclamationAsync = (path, token) => ProjectArchiveStorage.Ownership.TryPinCollectionAsync(new(config.Id), path, token),
                MaximumHashBytesPerSecond = History.Retention.HistoryMaintenanceExecution.Current?.HashBytesPerSecond ?? 0,
                MaximumCollectionDeletes = History.Retention.HistoryMaintenanceExecution.Current?.BatchSize ?? int.MaxValue };

    internal static Task<BackupSizeStatistics> ReadBackupSizeAsync(BackupConfig config, SourceVersion version,
        VersionRepresentation representation, IArtifactEnvelopeCodec codec, CancellationToken token)
    {
        // Remote-only metadata must not create an empty local Artifact repository.
        if (string.IsNullOrWhiteSpace(config.DestinationPath)
            || !Directory.Exists(NativeArtifactStore.ForConfig(config.DestinationPath, config.Id)))
            return Task.FromResult(BackupSizeStatistics.Unknown);
        return NativeArtifactBackupSizeReader.ReadAsync(Store(config, codec), version, representation, token);
    }

    internal static Task<HistoryBackupType> ReadBackupTypeAsync(BackupConfig config, SourceVersion version,
        VersionRepresentation representation, IArtifactEnvelopeCodec codec, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(config.DestinationPath)
            || !Directory.Exists(NativeArtifactStore.ForConfig(config.DestinationPath, config.Id)))
            return Task.FromResult(HistoryBackupType.Semantic);
        return NativeArtifactBackupSizeReader.ReadTypeAsync(Store(config, codec), version, representation, token);
    }

    internal static Task<SourceCaptureResult> CaptureDirectAsync(BackupConfig config, PluginV3BackupSourceResolution resolution,
        FileChangeCapturePlan plan, SourceCaptureBaselineCandidate statistics, EffectiveSourceBoundarySnapshot boundary,
        string stableSource, CancellationToken token, PluginOperationLease? operation = null)
    {
        if (NativeHistoryArtifactTransformPolicy.MustBlock(config.ArtifactTransformPolicy))
            throw new InvalidOperationException("Artifact transformation has not been explicitly enabled.");
        var settings = config.ArtifactTransformPolicy ?? throw new InvalidOperationException("Transform policy required.");
        var policy = new ArtifactTransformPolicy(new(new(settings.Transformer.PluginId), settings.Transformer.TransformerId),
            settings.Parameters, (ArtifactTransformFailureBehavior)settings.FailureBehavior);
        return new NativeArtifactIncrementalCaptureService(PluginV3RuntimeService.Runtime, Store(config), config.IsEncrypted)
            .CaptureAsync(plan, resolution.ConfigSnapshot!, resolution.FolderSnapshot!, policy, stableSource, boundary, statistics, token, operation);
    }

    internal static PluginArtifactRepresentationHandler Handler(BackupConfig config, HistoryRuntime history, IArtifactEnvelopeCodec? codec = null)
        => Handler(config, history, () => Store(config, codec));

    internal static PluginArtifactRepresentationHandler Handler(BackupConfig config, HistoryRuntime history,
        Func<NativeArtifactStore> store, Func<VersionRepresentation, CancellationToken, Task<bool>>? isRegistered = null,
        Func<object>? verificationPolicy = null)
        => new(new NativePluginArtifactBackend(PluginV3RuntimeService.Runtime, store, async (root, token) =>
        {
            var representations = await history.Query.GetAllRepresentationsAsync(token);
            var representation = representations.Single(r => r.Kind == RepresentationKind.PluginArtifact
                && r.RepresentationSpecificMetadata.TryGetValue("artifactRootId", out var id) && Guid.TryParse(id, out var parsed) && parsed == root);
            var version = (await history.Query.GetAllVersionsAsync(token)).Single(v => v.VersionId == representation.VersionId);
            var snapshot = PluginV3ModelMapper.ToSnapshot(config);
            if (representation.RepresentationSpecificMetadata.TryGetValue("nativeConfigKindOwnerId", out var owner)
                && representation.RepresentationSpecificMetadata.TryGetValue("nativeConfigKindId", out var kind))
                snapshot = snapshot with { Kind = new(new(owner), kind) };
            // Source may have been detached from current config; historical identity remains usable.
            var folder = snapshot.Folders.SingleOrDefault(f => f.FolderId == version.SourceId.Value)
                ?? new FolderSnapshot(version.SourceId.Value, string.Empty, "Historical source", new System.Collections.Generic.Dictionary<StateOwnerId, ProviderStateSnapshot>());
            if (!snapshot.Folders.Any(f => f.FolderId == folder.FolderId)) snapshot = snapshot with { Folders = snapshot.Folders.Append(folder).ToArray() };
            var catalog = (await history.LocalReplicaCatalogStore.LoadAsync(token)).Value;
            return new NativeArtifactBinding(representation, snapshot, folder)
            { LocalRegistered = isRegistered is null ? catalog?.Entries.Any(e => e.RepresentationId == representation.RepresentationId) == true
                : await isRegistered(representation, token) };
        }, verificationPolicy));
}
