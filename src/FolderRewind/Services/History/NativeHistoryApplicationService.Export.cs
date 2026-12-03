using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.Models;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    internal sealed record VersionRestorePreview(string ConfigSignature, SourceVersion Version, VersionAssessment Assessment);

    public static async Task<VersionRestorePreview> PreviewVersionRestoreAsync(BackupConfig config, ManagedFolder source,
        VersionId versionId, CancellationToken token = default)
    {
        var signature = NativeHistoryConfigLease.Signature(config);
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        var version = await runtime.Query.GetVersionAsync(versionId, token).ConfigureAwait(false);
        if (version is null || version.SourceId.Value != System.Guid.Parse(source.Id))
            throw new System.InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
        var assessment = await PreviewExportAsync(config, versionId, token).ConfigureAwait(false);
        return new(signature, version, assessment);
    }

    public static async Task<VersionAssessment> PreviewExportAsync(BackupConfig config, VersionId versionId,
        CancellationToken token = default)
    {
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        var version = await runtime.Query.GetVersionAsync(versionId, token).ConfigureAwait(false)
            ?? throw new System.InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
        var engine = CreateExportRuntime(config, runtime);
        return await engine.AssessVersionAsync(versionId,
            await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false),
            await BuildEnvironmentAsync(runtime, token).ConfigureAwait(false), AssessmentDepth.Fast,
            version.CaptureScope == CaptureScope.PartialSource || version.BoundaryConfidence == HistoricalBoundaryConfidence.Unknown
                ? MaterializationFidelity.Partial : MaterializationFidelity.Exact, token).ConfigureAwait(false);
    }

    internal static async Task<SourceVersion[]> GetUploadableVersionsAsync(BackupConfig config, HistoryRuntime runtime, CancellationToken token)
    {
        var engine = CreateExportRuntime(config, runtime);
        var representations = await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var environment = await BuildEnvironmentAsync(runtime, token).ConfigureAwait(false);
        var ready = new System.Collections.Generic.List<SourceVersion>();
        foreach (var version in await runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            var fidelity = version.CaptureScope == CaptureScope.PartialSource || version.BoundaryConfidence == HistoricalBoundaryConfidence.Unknown
                ? MaterializationFidelity.Partial : MaterializationFidelity.Exact;
            var result = await engine.AssessVersionAsync(version.VersionId, representations, environment, AssessmentDepth.Fast, fidelity, token).ConfigureAwait(false);
            if (result.Readiness == HistoryReadiness.Ready && result.Selected is not null) ready.Add(version);
        }
        return ready.ToArray();
    }

    public static async Task ExportVersionAsync(BackupConfig config, ManagedFolder source, VersionId versionId,
        string destination, CancellationToken token = default, RepresentationId? selected = null)
    {
        var signature = NativeHistoryConfigLease.Signature(config);
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(config.Id, token).ConfigureAwait(false);
        await using var guard = await NativeHistoryConfigLease.EnterInsideOperationAsync(config, signature, operation, token).ConfigureAwait(false);
        var version = await runtime.Query.GetVersionAsync(versionId, token).ConfigureAwait(false);
        if (version is null || version.SourceId.Value != System.Guid.Parse(source.Id))
            throw new System.InvalidOperationException(I18n.GetString("Export_IdentityChanged"));
        var roots = ConfigService.CurrentConfig.BackupConfigs.SelectMany(c => c.SourceFolders.Select(s => s.Path).Append(c.DestinationPath))
            .Where(p => !string.IsNullOrWhiteSpace(p)).Append(ConfigService.ConfigDirectory)
            .Append(runtime.Repository.Paths.RepositoryRoot).ToArray();
        var graph = await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        if (selected is { } id)
        {
            var byId = graph.ToDictionary(item => item.RepresentationId);
            graph = HistoryRetentionGraph.DependencyFirst(byId, [id]).Select(dependency => byId[dependency]).ToArray();
        }
        await new HistoryVersionExportService(CreateExportRuntime(config, runtime)).ExportAsync(versionId,
            graph,
            await BuildEnvironmentAsync(runtime, token).ConfigureAwait(false), destination, roots, token,
            version.CaptureScope == CaptureScope.PartialSource || version.BoundaryConfidence == HistoricalBoundaryConfidence.Unknown
                ? MaterializationFidelity.Partial : MaterializationFidelity.Exact).ConfigureAwait(false);
    }

    private static RepresentationRuntime CreateExportRuntime(BackupConfig config, HistoryRuntime runtime)
        => HistoryRepresentationRuntimeFactory.Create(config, runtime);
}
