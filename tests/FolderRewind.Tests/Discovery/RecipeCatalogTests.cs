using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FolderRewind.Recipes;

namespace FolderRewind.Tests;

[TestClass]
public sealed class RecipeCatalogTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FolderRewindTests", Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [TestMethod]
    public async Task BrowseReadsNonEmptyArraysWithoutActivatingOrFetchingDefinitions()
    {
        var recipe = Manual();
        var definition = Definition();
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/index.json")
            ? Response(Index(recipe, definition)) : Response(recipe)));
        var client = new RecipeCatalogClient(http, _root);
        var catalog = await client.GetAsync();
        Assert.HasCount(1, catalog.Recipes);
        Assert.HasCount(1, catalog.Definitions);
        Assert.IsTrue(catalog.FindCode(" def23 ")!.IsDefinition);
        Assert.IsEmpty(await client.ReadDefinitionsAsync());
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "objects")));
        CollectionAssert.AreEqual(recipe, await client.DownloadAsync(catalog.FindCode("abc23")!));
    }

    [TestMethod]
    public async Task FailedDefinitionGenerationPreservesActivatedSetAndSeparatesSupersededSelections()
    {
        var package = Definition();
        var index = Index(definition: package);
        using var http = new HttpClient(new Handler(r =>
            Response(r.RequestUri!.AbsolutePath.EndsWith("/index.json") ? index : package)));
        var client = new RecipeCatalogClient(http, _root);
        var initial = await client.RefreshDefinitionsAsync();
        var latest = Definition("1.1.0");
        index = Index(definition: latest);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.RefreshDefinitionsAsync());
        Assert.AreEqual("1.0.0", (await client.ReadDefinitionsAsync()).Single().Version);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(initial.Definitions.Single()));
        package = latest;
        await client.RefreshDefinitionsAsync();
        Assert.AreEqual("1.1.0", (await client.ReadDefinitionsAsync()).Single().Version);
        index = Index();
        await client.RefreshDefinitionsAsync();
        Assert.IsEmpty(await client.ReadDefinitionsAsync());
    }

    [TestMethod]
    public async Task EtagIsReusedAndAnInvalidResponseCannotOverwriteACheckedCache()
    {
        var count = 0;
        using var http = new HttpClient(new Handler(r =>
        {
            if (++count == 1)
            {
                var response = Response(Index(Manual()));
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return response;
            }
            Assert.AreEqual("\"v1\"", r.Headers.IfNoneMatch.Single().Tag);
            return count == 2 ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : Response("""{"format":"FolderRewind.Catalog/1","Recipes":[],"definitions":[]}"""u8.ToArray());
        }));
        var client = new RecipeCatalogClient(http, _root);
        Assert.IsFalse((await client.GetAsync()).UsedCache);
        Assert.IsFalse((await client.GetAsync()).UsedCache);
        Assert.IsTrue((await client.GetAsync()).UsedCache);
        Assert.HasCount(1, (await client.ReadCachedAsync())!.Recipes);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.GetAsync(canceled.Token));
    }

    [TestMethod]
    public async Task MetadataDriftIsRejectedEvenWhenPackageDigestMatches()
    {
        var bytes = Manual();
        var index = Index(bytes, name: "Different");
        using var http = new HttpClient(new Handler(r => Response(
            r.RequestUri!.AbsolutePath.EndsWith("/index.json") ? index : bytes)));
        var client = new RecipeCatalogClient(http, _root);
        var item = (await client.GetAsync()).Recipes.Single();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(item));
        Assert.IsFalse(File.Exists(Path.Combine(_root, item.Path)));
    }

    [TestMethod]
    public async Task OnlyHashCheckedObjectsUseMirrorsAndTimeoutCanFallBack()
    {
        var bytes = Manual();
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(r =>
        {
            var uri = r.RequestUri!;
            requests.Add(uri.Host);
            return uri.Host switch
            {
                "broken.test" => Response([0]),
                "slow.test" => throw new TaskCanceledException(),
                _ => Response(uri.AbsolutePath.EndsWith("/index.json") ? Index(bytes) : bytes)
            };
        }));
        var client = new RecipeCatalogClient(http, _root, url => ["https://broken.test", "https://slow.test", url]);
        var item = (await client.GetAsync()).Recipes.Single();
        CollectionAssert.AreEqual(bytes, await client.DownloadAsync(item));
        CollectionAssert.AreEqual(new[] { "raw.githubusercontent.com", "broken.test", "slow.test", "raw.githubusercontent.com" }, requests);
        CollectionAssert.AreEqual(bytes, await client.DownloadAsync(item));
        Assert.HasCount(4, requests);
    }

    [TestMethod]
    public void CatalogRejectsUnexpectedPathsEmptyDigestsAndDuplicateShortCodes()
    {
        string json = System.Text.Encoding.UTF8.GetString(Index(Manual(), Definition()));
        foreach (string bad in new[]
        {
            json.Replace("objects/", "https://other.test/"),
            json.Replace(RecipeCodec.Digest(Manual()), ""),
            json.Replace("DEF23", "ABC23"),
            json.Replace("\"recipes\":", "\"recipes\":[],\"recipes\":"),
            json.Replace("\"recipes\":", "\"Recipes\":"),
            json.Replace("\"definitions\":[{", "\"definitions\":[null,{")
        })
            Assert.Throws<InvalidDataException>(() => RecipeCatalogSnapshot.Read(System.Text.Encoding.UTF8.GetBytes(bad)));
    }

    private static byte[] Manual() =>
        """{"format":"FolderRewind.Recipe/1","recipe":{"id":"manual","name":"Example","version":"1.0.0","outputs":[{"id":"files","name":"Files","groups":[{"id":"source","name":"Source"}]}]}}"""u8.ToArray();

    private static byte[] Definition(string version = "1.0.0") =>
        RecipeCodec.Write(RecipeCodec.DefinitionPackage(new DiscoveryDefinition
        {
            Id = "game", Name = "Game", Version = version, Rules = [new() { Role = "save", Root = "manual" }]
        }));

    private static byte[] Index(byte[]? recipe = null, byte[]? definition = null, string name = "Example")
    {
        static object Entry(byte[] data, string code, string name)
        {
            var package = RecipeCodec.Read(data);
            var sha256 = RecipeCodec.Digest(data);
            return new
            {
                id = package.Recipe?.Id ?? package.Definitions.Single().Id,
                version = package.Recipe?.Version ?? package.Definitions.Single().Version,
                name, description = "", author = "", requiredPlugins = Array.Empty<string>(),
                targets = Array.Empty<object>(), isRecommended = false, shareCode = code, sha256,
                path = $"objects/{sha256}.frrecipe.json"
            };
        }
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "FolderRewind.Catalog/1",
            recipes = recipe is null ? Array.Empty<object>() : [Entry(recipe, "ABC23", name)],
            definitions = definition is null ? Array.Empty<object>() : [Entry(definition, "DEF23", "Game")]
        });
    }

    private static HttpResponseMessage Response(byte[] content) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
