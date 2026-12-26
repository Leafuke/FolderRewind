using FolderRewind.Recipes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class OfficialRecipeCatalog
{
    public const string ContributionUrl =
        "https://github.com/Leafuke/folderrewind-official-templates/issues/new?template=contribution.yml";

    // Only a verified object may be fetched through a configured mirror.
    private static readonly RecipeCatalogClient Client = new(
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestHeaders = { { "User-Agent", "FolderRewind/1.0" } } },
        Path.Combine(ConfigService.ConfigDirectory, "cache", "recipes-v1"),
        uri => DownloadSourceService.BuildCandidates(uri).Select(candidate => candidate.Url));

    public static Task<RecipeCatalogSnapshot> GetAsync(CancellationToken token = default) =>
        Client.GetAsync(token);

    public static Task<RecipeCatalogSnapshot?> ReadCachedAsync(CancellationToken token = default) =>
        Client.ReadCachedAsync(token);

    public static Task<byte[]> DownloadAsync(RecipeCatalogItem item, CancellationToken token = default) =>
        Client.DownloadAsync(item, token);

    public static Task<RecipeCatalogSnapshot> RefreshDefinitionsAsync(CancellationToken token = default) =>
        Client.RefreshDefinitionsAsync(token);

    public static Task<IReadOnlyList<DiscoveryDefinition>> ReadDefinitionsAsync(CancellationToken token = default) =>
        Client.ReadDefinitionsAsync(token);
}
