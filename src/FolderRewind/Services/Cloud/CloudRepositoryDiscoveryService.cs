using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed class CloudDiscoveryIndexException(string path, Exception inner) : IOException(path, inner);

internal sealed class CloudRepositoryDiscoveryService(string configDirectory, TimeProvider? clock = null, string? shortIndexDirectory = null)
{
    private const int ScanBatchSize = 24;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly ConcurrentDictionary<string, RefreshState> RefreshStates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> HistoryGates = new(StringComparer.OrdinalIgnoreCase);

    internal Task<CloudDiscoveryCatalog> LoadAsync(CloudRepositoryDiscoveryTarget target, CancellationToken token)
        => Task.Run(new CloudRepositoryDiscoveryCache(configDirectory, target).LoadCatalog, token);

    internal async Task<CloudDiscoveryCatalog> RefreshAsync(CloudRepositoryDiscoveryTarget target,
        ICloudRepositoryDiscoveryReader reader, IProgress<CloudDiscoveryCatalog>? progress, CancellationToken token)
    {
        var cache = new CloudRepositoryDiscoveryCache(configDirectory, target);
        var state = RefreshStates.GetOrAdd(cache.Partition, static _ => new());
        var generation = Interlocked.Read(ref state.Completed);
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var prior = cache.LoadCatalog();
            if (state.Completed != generation || prior.RetryAfterUtc > _clock.GetUtcNow()) return prior;
            var next = await ScanAsync(prior, reader, progress, token).ConfigureAwait(false);
            await cache.SaveCatalogAsync(next, token).ConfigureAwait(false);
            Interlocked.Increment(ref state.Completed);
            return next;
        }
        finally { state.Gate.Release(); }
    }

    private async Task<CloudDiscoveryCatalog> ScanAsync(CloudDiscoveryCatalog prior,
        ICloudRepositoryDiscoveryReader reader, IProgress<CloudDiscoveryCatalog>? progress, CancellationToken token)
    {
        var observed = new HashSet<string>(StringComparer.Ordinal);
        var visible = prior.Repositories.ToDictionary(r => r.Folder, StringComparer.Ordinal);
        var failure = CloudDiscoveryFailure.None;
        IDisposable? access = null;
        try
        {
            try
            {
                access = await reader.AcquireAsync(token).ConfigureAwait(false);
                await reader.ListFoldersAsync(folder =>
                {
                    if (IsRepositoryFolder(folder) && observed.Add(folder) && observed.Count > CloudRepositoryDiscoveryCache.MaxRepositories)
                    {
                        observed.Remove(folder);
                        throw new IOException("The discovery listing exceeded its repository limit.");
                    }
                }, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                failure = error is RcloneProcessException { ExitCode: 3 or 4 } && observed.Count == 0
                    ? CloudDiscoveryFailure.RepositoryMissing : Classify(error, CloudDiscoveryFailure.ListingIncomplete);
            }

            foreach (var batch in observed.Order(StringComparer.Ordinal).Chunk(ScanBatchSize))
            {
                var results = new RepositoryCheck[batch.Length];
                await Parallel.ForEachAsync(Enumerable.Range(0, batch.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                    async (index, ct) =>
                    {
                        var folder = batch[index];
                        results[index] = await ReadRepositoryAsync(reader, folder, visible.GetValueOrDefault(folder), ct).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                foreach (var check in results)
                {
                    if (check.Repository is { } repository) visible[repository.Folder] = repository;
                    if (failure == CloudDiscoveryFailure.None) failure = check.Failure;
                }
                progress?.Report(prior with { Repositories = Ordered(visible.Values), Failure = failure });
            }
        }
        finally { access?.Dispose(); }
        token.ThrowIfCancellationRequested();

        var now = _clock.GetUtcNow();
        if (failure == CloudDiscoveryFailure.None)
            return new(prior.TargetKey, Ordered(visible.Values.Where(r => observed.Contains(r.Folder))), now, failure, null, 0);
        var failures = Math.Clamp(prior.ConsecutiveFailures, 0, 6) + 1;
        var knownFolders = prior.Repositories.Select(repository => repository.Folder).ToHashSet(StringComparer.Ordinal);
        var retained = prior.Repositories.Select(repository => visible[repository.Folder]).Concat(visible.Values
            .Where(repository => !knownFolders.Contains(repository.Folder)))
            .Take(CloudRepositoryDiscoveryCache.MaxRepositories);
        return new(prior.TargetKey, Ordered(retained), prior.LastSucceededAtUtc, failure,
            now.AddSeconds(Math.Min(900, 15 * (1 << (failures - 1)))), failures);
    }

    private static DiscoveredCloudRepository[] Ordered(IEnumerable<DiscoveredCloudRepository> entries)
        => entries.OrderBy(r => r.Folder, StringComparer.Ordinal).ToArray();

    private static bool IsRepositoryFolder(string folder)
        => (folder.Length == 32 && folder.All(Uri.IsHexDigit))
            || (folder.Length == 66 && folder.StartsWith("c-", StringComparison.Ordinal) && folder.AsSpan(2).IndexOfAnyExcept(
                "0123456789abcdef") == -1);

    private static async Task<RepositoryCheck> ReadRepositoryAsync(ICloudRepositoryDiscoveryReader reader, string folder,
        DiscoveredCloudRepository? prior, CancellationToken token)
    {
        try
        {
            if (await reader.ReadDescriptorAsync(folder, token).ConfigureAwait(false) is not { } bytes)
                return new(null, CloudDiscoveryFailure.RepositoryMissing);
            var descriptor = HistoryRepositoryDescriptor.Parse(bytes);
            if (HistoryRepositoryPaths.EncodeConfigPathSegment(descriptor.ConfigId) != folder
                || !bytes.AsSpan().SequenceEqual(descriptor.ToCanonicalBytes()))
                return new(null, CloudDiscoveryFailure.InvalidDescriptor);
            var display = await reader.ReadDisplayAsync(descriptor.ConfigId, token).ConfigureAwait(false);
            return new(new(folder, descriptor.ConfigId, display?.ProjectName ?? prior?.DisplayName,
                display?.LatestVersionUtc ?? prior?.LatestVersionUtc), CloudDiscoveryFailure.None);
        }
        catch (HistoryPackCompatibilityException) { return new(null, CloudDiscoveryFailure.IncompatibleHistory); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or ArgumentException)
        { return new(null, CloudDiscoveryFailure.InvalidDescriptor); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        { return new(null, Classify(ex, CloudDiscoveryFailure.AccessUnconfirmed)); }
    }

    internal async Task<CloudRepositoryAnalysis> OpenAsync(CloudRepositoryDiscoveryTarget target, DiscoveredCloudRepository repository,
        ICloudRepositoryDiscoveryReader reader, CancellationToken token, Action? rebuildingIndex = null)
    {
        if (!repository.HasValidIdentity) throw new InvalidDataException("Invalid discovery repository identity.");
        var cache = new CloudRepositoryDiscoveryCache(configDirectory, target);
        var paths = cache.HistoryPaths(repository.ConfigId);
        var gate = HistoryGates.GetOrAdd(paths.RepositoryRoot, static _ => new(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var configLease = DirectoryPathLease.BindExistingAncestor(configDirectory);
            try { cache.EnsurePartition(); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            { throw new CloudDiscoveryIndexException(cache.Partition, error); }
            var runtime = await OpenDiscoveryIndexAsync(repository.ConfigId, paths, rebuildingIndex, token).ConfigureAwait(false);
            try
            {
                var prior = cache.LoadObservation(paths);
                var (downloaded, failure) = await PullAsync(runtime, reader, token).ConfigureAwait(false);
                var observation = new CloudDiscoveryHistoryObservation(
                    failure == CloudDiscoveryFailure.None ? _clock.GetUtcNow() : prior.LastSucceededAtUtc, failure);
                var versions = (await runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false))
                    .OrderByDescending(v => v.CreatedAtUtc).ThenBy(v => v.VersionId.Value).ToArray();
                await cache.SaveObservationAsync(paths, observation, token).ConfigureAwait(false);
                return new(runtime, versions, observation, downloaded);
            }
            catch { await runtime.DisposeAsync().ConfigureAwait(false); throw; }
        }
        finally { gate.Release(); }
    }

    private async Task<HistoryRuntime> OpenDiscoveryIndexAsync(HistoryConfigId id, HistoryRepositoryPaths paths, Action? rebuildingIndex, CancellationToken token)
    {
        static async Task<HistoryRuntime> OpenAsync(HistoryConfigId id, HistoryRepositoryPaths paths, CancellationToken token)
        {
            var runtime = new HistoryRuntime(new FileHistoryRepository(id, paths));
            try { await runtime.InitializeReadableAsync(token).ConfigureAwait(false); return runtime; }
            catch { await runtime.DisposeAsync().ConfigureAwait(false); throw; }
        }

        try { return await OpenAsync(id, paths, token).ConfigureAwait(false); }
        catch (Exception error) when (error is SqliteException { SqliteErrorCode: 14 or 8 } or PathTooLongException or UnauthorizedAccessException
            || error is IOException && (Directory.Exists(Path.Combine(paths.IndexRoot, "history-index.db")) || File.Exists(paths.IndexRoot)))
        {
            token.ThrowIfCancellationRequested();
            rebuildingIndex?.Invoke();
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.RepositoryRoot)));
            var shortRoot = Path.Combine(shortIndexDirectory ?? Path.Combine(Path.GetTempPath(), "FolderRewind-ci"), key);
            try
            {
                RcloneExecutionContext.CreatePrivateDirectory(shortRoot);
                using var lease = DirectoryPathLease.BindExistingAncestor(shortRoot);
                return await OpenAsync(id, new HistoryRepositoryPaths(paths.RepositoryRoot, shortRoot), token).ConfigureAwait(false);
            }
            catch (Exception retry) when (retry is IOException or SqliteException or UnauthorizedAccessException)
            { throw new CloudDiscoveryIndexException(paths.IndexRoot + Environment.NewLine + shortRoot, retry); }
        }
    }

    private static async Task<(int Downloaded, CloudDiscoveryFailure Failure)> PullAsync(HistoryRuntime runtime,
        ICloudRepositoryDiscoveryReader reader, CancellationToken token)
    {
        try
        {
            using var access = await reader.AcquireAsync(token).ConfigureAwait(false);
            var result = await new HistoryMetadataSyncService(runtime, new MetadataPullReader(reader)).PullAsync(token).ConfigureAwait(false);
            return (result.DownloadedPacks, result.Status switch
            {
                HistoryMetadataSyncStatus.Succeeded => CloudDiscoveryFailure.None,
                HistoryMetadataSyncStatus.RemoteRepositoryIncomplete => CloudDiscoveryFailure.HistoryIncomplete,
                HistoryMetadataSyncStatus.IntegrityConflict => CloudDiscoveryFailure.IntegrityConflict,
                HistoryMetadataSyncStatus.CompatibilityBlocked => CloudDiscoveryFailure.IncompatibleHistory,
                _ => FromAccessKind(CloudFailurePresentation.Kind("", result.Diagnostic), CloudDiscoveryFailure.AccessUnconfirmed)
            });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        { return (0, Classify(ex, CloudDiscoveryFailure.AccessUnconfirmed)); }
    }

    private static CloudDiscoveryFailure Classify(Exception error, CloudDiscoveryFailure fallback)
        => RcloneConnectionDiagnostics.Code(error) == "cloud.connection-changed" ? CloudDiscoveryFailure.ConnectionChanged
            : FromAccessKind(CloudFailurePresentation.Kind(error), fallback);

    private static CloudDiscoveryFailure FromAccessKind(string kind, CloudDiscoveryFailure fallback) => kind switch
    {
        "Authentication" => CloudDiscoveryFailure.Authentication,
        "Permission" => CloudDiscoveryFailure.Permission,
        "Offline" => CloudDiscoveryFailure.Offline,
        "Timeout" => CloudDiscoveryFailure.Timeout,
        "Connection" => CloudDiscoveryFailure.ConnectionChanged,
        _ => fallback
    };

    private sealed record RepositoryCheck(DiscoveredCloudRepository? Repository, CloudDiscoveryFailure Failure);

    private sealed class RefreshState
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal long Completed;
    }

    // 发现只向 Pull 提供读取能力，拒绝描述符或 Pack 发布。
    private sealed class MetadataPullReader(ICloudRepositoryDiscoveryReader reader) : IHistoryMetadataTransport
    {
        public Task<byte[]?> ReadDescriptorAsync(HistoryConfigId id, CancellationToken token)
            => reader.ReadDescriptorAsync(HistoryRepositoryPaths.EncodeConfigPathSegment(id), token);
        public Task<IReadOnlyList<PackId>> ListPacksAsync(HistoryConfigId id, CancellationToken token)
            => reader.ListPacksAsync(id, token);
        public Task<byte[]> DownloadPackAsync(HistoryConfigId id, PackId pack, CancellationToken token)
            => reader.DownloadPackAsync(id, pack, token);
        public Task CreateDescriptorOnceAsync(HistoryConfigId id, byte[] bytes, CancellationToken token)
            => throw new NotSupportedException("Discovery cannot create remote repository descriptors.");
        public Task UploadPackOnceAsync(HistoryConfigId id, PackId pack, byte[] bytes, CancellationToken token)
            => throw new NotSupportedException("Discovery cannot upload remote Packs.");
    }
}
