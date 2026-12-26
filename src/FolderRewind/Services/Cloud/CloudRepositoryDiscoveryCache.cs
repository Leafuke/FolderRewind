using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record CloudRepositoryDiscoveryTarget(string Key, string RemoteRoot, string TargetRevision,
    string CredentialRevision, string? ProfileId, string? ProfileRevision)
{
    internal static CloudRepositoryDiscoveryTarget FromConnection(RcloneExecutionContext context,
        string? profileId = null, string? profileRevision = null)
    {
        CloudRemotePath.Split(context.RemoteRoot);
        var revision = RcloneCredentialStore.GetTrustedOriginRevision(context.ConfigPath, context.AllowTokenWriteback, context.SourceBytes)
            ?? context.RevisionEvidence;
        var key = CloudConnectionObservationStore.Key(context.ExecutablePath, context.ConfigPath, context.WorkingDirectory,
            context.RemoteRoot, string.Join('|', context.TargetRevisionEvidence, revision, profileId, profileRevision));
        return new(key, context.RemoteRoot, context.TargetRevisionEvidence, revision, profileId, profileRevision);
    }
}

internal enum CloudDiscoveryFailure
{
    None, ListingIncomplete, RepositoryMissing, InvalidDescriptor, HistoryIncomplete, IncompatibleHistory, IntegrityConflict,
    Authentication, Permission, Offline, Timeout, ConnectionChanged, AccessUnconfirmed
}

internal sealed record DiscoveredCloudRepository(string Folder, HistoryConfigId ConfigId, string? DisplayName, DateTimeOffset? LatestVersionUtc)
{
    internal bool HasValidIdentity => !string.IsNullOrEmpty(ConfigId.Value)
        && Folder == HistoryRepositoryPaths.EncodeConfigPathSegment(ConfigId);
}

internal sealed record CloudDiscoveryCatalog(string TargetKey, DiscoveredCloudRepository[] Repositories,
    DateTimeOffset? LastSucceededAtUtc, CloudDiscoveryFailure Failure, DateTimeOffset? RetryAfterUtc, int ConsecutiveFailures)
{
    internal static CloudDiscoveryCatalog Empty(string key) => new(key, [], null, CloudDiscoveryFailure.None, null, 0);
}

internal sealed record CloudDiscoveryHistoryObservation(DateTimeOffset? LastSucceededAtUtc, CloudDiscoveryFailure Failure)
{
    internal static CloudDiscoveryHistoryObservation Empty { get; } = new(null, CloudDiscoveryFailure.None);
}

internal sealed record CloudRepositoryAnalysis(HistoryRuntime Runtime, SourceVersion[] Versions,
    CloudDiscoveryHistoryObservation Observation, int DownloadedPacks) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Runtime.DisposeAsync();
}

internal sealed class CloudRepositoryDiscoveryCache(string configDirectory, CloudRepositoryDiscoveryTarget target)
{
    internal const int MaxRepositories = 20_000;
    private readonly string _root = Path.Combine(Path.GetFullPath(configDirectory), "local-state", "cloud-discovery-v1");
    internal string Partition => Path.Combine(_root, target.Key);
    private string CatalogPath => Path.Combine(Partition, "catalog.json");

    internal CloudDiscoveryCatalog LoadCatalog()
    {
        Guard(Partition);
        var catalog = Read(CatalogPath, 48 * 1024 * 1024, CloudDiscoveryJsonContext.Default.CloudDiscoveryCatalog);
        return catalog?.TargetKey == target.Key && catalog.Repositories is { Length: <= MaxRepositories }
            && catalog.Repositories.All(r => r is not null && r.HasValidIdentity)
            && catalog.Repositories.Select(r => r.Folder).Distinct(StringComparer.Ordinal).Count() == catalog.Repositories.Length
            ? catalog : CloudDiscoveryCatalog.Empty(target.Key);
    }

    internal Task SaveCatalogAsync(CloudDiscoveryCatalog catalog, CancellationToken token)
        => SaveAsync(CatalogPath, catalog, CloudDiscoveryJsonContext.Default.CloudDiscoveryCatalog, token);

    internal HistoryRepositoryPaths HistoryPaths(HistoryConfigId configId)
    {
        var paths = new HistoryRepositoryPaths(Path.Combine(Partition, HistoryRepositoryPaths.EncodeConfigPathSegment(configId)));
        Guard(paths.RepositoryRoot);
        return paths;
    }

    internal CloudDiscoveryHistoryObservation LoadObservation(HistoryRepositoryPaths paths)
        => Read(ObservationPath(paths), 4096, CloudDiscoveryJsonContext.Default.CloudDiscoveryHistoryObservation)
            ?? CloudDiscoveryHistoryObservation.Empty;

    internal Task SaveObservationAsync(HistoryRepositoryPaths paths, CloudDiscoveryHistoryObservation observation, CancellationToken token)
        => SaveAsync(ObservationPath(paths), observation, CloudDiscoveryJsonContext.Default.CloudDiscoveryHistoryObservation, token);

    private static string ObservationPath(HistoryRepositoryPaths paths) => Path.Combine(paths.LocalStateRoot, "discovery-observation.json");

    private void Guard(string path)
    {
        if (target.Key.Length != 64 || !target.Key.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid discovery target key.");
        RcloneCredentialRefresh.RejectReparsePoints(path, Path.GetFullPath(configDirectory));
    }

    private T? Read<T>(string path, long maxBytes, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> json)
    {
        Guard(path);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return file.Length <= maxBytes ? JsonSerializer.Deserialize(file, json) : default;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException) { return default; }
    }

    private async Task SaveAsync<T>(string path, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> json,
        CancellationToken token)
    {
        using var configLease = DirectoryPathLease.BindExistingAncestor(configDirectory);
        Guard(path);
        EnsurePartition();
        await AtomicFileService.WriteAsync(path, (stream, ct) => JsonSerializer.SerializeAsync(stream, value, json, ct), token)
            .ConfigureAwait(false);
    }

    internal void EnsurePartition()
    {
        Guard(Partition);
        if (!Directory.Exists(_root))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_root)!);
            RcloneExecutionContext.CreatePrivateDirectory(_root);
        }
        if (!Directory.Exists(Partition)) Directory.CreateDirectory(Partition);
    }
}

[JsonSerializable(typeof(CloudDiscoveryCatalog))]
[JsonSerializable(typeof(CloudDiscoveryHistoryObservation))]
internal partial class CloudDiscoveryJsonContext : JsonSerializerContext;
