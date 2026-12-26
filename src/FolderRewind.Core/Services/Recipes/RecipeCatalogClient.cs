using FolderRewind.Services;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace FolderRewind.Recipes;

/// <summary>
/// Only the pinned HTTPS origin supplies the index. Package mirrors can transport objects
/// whose exact bytes were already identified by the index. Browsing never activates rules.
/// </summary>
public sealed class RecipeCatalogClient
{
    private const int IndexLimit = 8 * 1024 * 1024;
    private const int DefinitionLimit = 64 * 1024 * 1024;
    private const string CatalogRoot = "https://raw.githubusercontent.com/Leafuke/folderrewind-official-templates/catalog/v1/";
    private readonly HttpClient _http;
    private readonly string _cacheRoot;
    private readonly Func<string, IEnumerable<string>> _packageSources;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string IndexPath => Path.Combine(_cacheRoot, "index.json");
    private string ActivePath => Path.Combine(_cacheRoot, "active-definitions.json");

    public RecipeCatalogClient(HttpClient http, string cacheRoot,
        Func<string, IEnumerable<string>>? packageSources = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _cacheRoot = Path.GetFullPath(cacheRoot);
        _packageSources = packageSources ?? (url => [url]);
    }

    public async Task<RecipeCatalogSnapshot?> ReadCachedAsync(CancellationToken token = default)
    {
        var cache = await ReadIndexAsync(IndexPath, token).ConfigureAwait(false);
        return cache is null ? null : cache.Catalog with { UsedCache = true };
    }

    public async Task<RecipeCatalogSnapshot> GetAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return (await GetIndexAsync(token).ConfigureAwait(false)).Catalog; }
        finally { _gate.Release(); }
    }

    public async Task<byte[]> DownloadAsync(RecipeCatalogItem item, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Recheck the code so stale UI cannot install a removed or superseded package.
            var selected = (await ReadIndexAsync(IndexPath, token).ConfigureAwait(false))?.Catalog.FindCode(item.ShareCode);
            if (selected is null || selected.Id != item.Id || selected.IsDefinition != item.IsDefinition
                || selected.Version != item.Version || selected.Sha256 != item.Sha256
                || selected.IsRecommended != item.IsRecommended)
                throw new InvalidDataException("The catalog selection is stale.");
            return await GetPackageAsync(selected, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<RecipeCatalogSnapshot> RefreshDefinitionsAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var index = await GetIndexAsync(token).ConfigureAwait(false);
            long total = 0;
            await Parallel.ForEachAsync(index.Catalog.Definitions,
                new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 },
                async (entry, ct) =>
                {
                    var bytes = await GetPackageAsync(entry, ct).ConfigureAwait(false);
                    if (Interlocked.Add(ref total, bytes.Length) > DefinitionLimit)
                        throw new InvalidDataException("Discovery catalog exceeds its size budget.");
                }).ConfigureAwait(false);
            // Leave the previous generation in place until every object passes validation.
            await SaveIndexAsync(ActivePath, index.Cache, token).ConfigureAwait(false);
            return index.Catalog;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<DiscoveryDefinition>> ReadDefinitionsAsync(CancellationToken token = default)
    {
        var active = await ReadIndexAsync(ActivePath, token).ConfigureAwait(false);
        if (active is null) return [];
        var definitions = new List<DiscoveryDefinition>();
        long total = 0;
        foreach (var entry in active.Catalog.Definitions)
        {
            var bytes = await ReadFileAsync(CacheFile(entry), RecipeCodec.MaxBytes, token).ConfigureAwait(false);
            total += bytes.Length;
            if (total > DefinitionLimit) throw new InvalidDataException("Discovery catalog exceeds its size budget.");
            definitions.Add(entry.CheckPackage(bytes).Definitions.Single());
        }
        return definitions;
    }

    private sealed record Index(RecipeCatalogSnapshot Catalog, RecipeCatalogCache Cache);

    private async Task<Index> GetIndexAsync(CancellationToken token)
    {
        var previous = await ReadIndexAsync(IndexPath, token).ConfigureAwait(false);
        try
        {
            var response = await RequestAsync(new Uri(CatalogRoot + "index.json"), IndexLimit, previous?.Cache.ETag, token)
                .ConfigureAwait(false);
            if (response is null)
                return previous ?? throw new InvalidDataException("Missing catalog for 304 response.");
            var catalog = RecipeCatalogSnapshot.Read(response.Bytes);
            await SaveIndexAsync(IndexPath, response, token).ConfigureAwait(false);
            return new(catalog, response);
        }
        catch (Exception e) when (previous is not null && Recoverable(e))
        {
            token.ThrowIfCancellationRequested();
            return new(previous.Catalog with { UsedCache = true }, previous.Cache);
        }
    }

    private static async Task<Index?> ReadIndexAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var bytes = await ReadFileAsync(path, 2 * IndexLimit, token).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize(bytes, RecipeCatalogJson.Default.RecipeCatalogCache);
            if (envelope is null || envelope.Bytes.Length > IndexLimit || RecipeCodec.Digest(envelope.Bytes) != envelope.Sha256)
                return null;
            return new(RecipeCatalogSnapshot.Read(envelope.Bytes), envelope);
        }
        catch (Exception e) when (Recoverable(e))
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static Task SaveIndexAsync(string path, RecipeCatalogCache cache, CancellationToken token) =>
        AtomicFileService.WriteAsync(path, (stream, ct) =>
            JsonSerializer.SerializeAsync(stream, cache, RecipeCatalogJson.Default.RecipeCatalogCache, ct), token);

    private string CacheFile(RecipeCatalogItem entry) => Path.Combine(_cacheRoot, "objects", entry.Sha256 + ".frrecipe.json");

    private async Task<byte[]> GetPackageAsync(RecipeCatalogItem entry, CancellationToken token)
    {
        var path = CacheFile(entry);
        try
        {
            var bytes = await ReadFileAsync(path, RecipeCodec.MaxBytes, token).ConfigureAwait(false);
            entry.CheckPackage(bytes);
            return bytes;
        }
        catch (Exception e) when (Recoverable(e))
        {
            token.ThrowIfCancellationRequested();
        }
        Exception? last = null;
        foreach (var source in _packageSources(CatalogRoot + entry.Path).Distinct(StringComparer.Ordinal))
        {
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || !string.IsNullOrEmpty(uri.UserInfo)) continue;
            try
            {
                var response = await RequestAsync(uri, RecipeCodec.MaxBytes, null, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Unexpected 304 response for recipe package.");
                entry.CheckPackage(response.Bytes);
                await AtomicFileService.WriteAsync(path, (stream, ct) =>
                    stream.WriteAsync(response.Bytes.AsMemory(), ct).AsTask(), token).ConfigureAwait(false);
                return response.Bytes;
            }
            catch (Exception e) when (Recoverable(e))
            {
                token.ThrowIfCancellationRequested();
                last = e;
            }
        }
        throw last ?? new InvalidDataException("Missing HTTPS source for recipe package.");
    }

    private async Task<RecipeCatalogCache?> RequestAsync(Uri uri, int limit, string? etag, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (EntityTagHeaderValue.TryParse(etag, out var tag)) request.Headers.IfNoneMatch.Add(tag);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } final && final != uri)
                throw new InvalidDataException("Unexpected catalog redirect.");
            if (response.StatusCode == HttpStatusCode.NotModified && tag is not null) return null;
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit)
                throw new InvalidDataException("Invalid catalog response.");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, limit, timeout.Token).ConfigureAwait(false);
            return new(RecipeCodec.Digest(bytes), response.Headers.ETag?.ToString(), bytes);
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Recipe catalog request timed out.", e);
        }
    }

    private static async Task<byte[]> ReadFileAsync(string path, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > limit) throw new InvalidDataException("Catalog cache exceeds its size budget.");
        return await ReadBoundedAsync(stream, limit, token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var block = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(block, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > limit) throw new InvalidDataException("Catalog response exceeds its size budget.");
            buffer.Write(block, 0, count);
        }
        token.ThrowIfCancellationRequested();
        return buffer.ToArray();
    }

    private static bool Recoverable(Exception e) => e is IOException or InvalidDataException or HttpRequestException
        or TimeoutException or UnauthorizedAccessException or JsonException;
}
