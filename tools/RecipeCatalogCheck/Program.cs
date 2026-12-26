using FolderRewind.Recipes;
using FolderRewind.Services;
using System.Net;
using System.Text.Json.Nodes;

if (args is not [var command, var root] || command is not ("export" or "check"))
    throw new ArgumentException("Use Test-RecipeCatalog.ps1 to run this offline interoperability check.");

var plan = new RecipePackage
{
    Format = RecipeCodec.Format,
    Definitions =
    [
        new()
        {
            Id = "check.save", Version = "1.0.0", Name = "账号 / Profiles",
            Rules = [new() { Root = "manual", Role = "save", Path = "Profiles/*/Saves", Markers = ["*.sav"], Include = ["*.sav"] }]
        },
        // Deliberately reverse the catalog's ID order to detect spurious import conflicts.
        new()
        {
            Id = "check.extras", Version = "1.0.0", Name = "Additional files",
            Rules = [new() { Root = "manual", Role = "extra", Path = "Extras", Markers = ["options.txt"] }]
        }
    ],
    Recipe = new()
    {
        Id = "check.portable", Version = "1.0.0", Name = "离线验证 / Offline test", Guidance = "Line 1\rLine 2\r\nLine 3",
        Outputs =
        [
            new()
            {
                Id = "worlds", Name = "Worlds", Organization = "resource",
                Policy = new() { Smart = true, CompressionLevel = 4, KeepCount = 20, IntervalMinutes = 60 },
                Groups = [new() { Id = "save", Name = "Saves", ProviderId = "recipe", DefinitionId = "check.save", DefinitionVersion = "1.0.0", Role = "save" }]
            },
            new()
            {
                Id = "copy", Name = "Copy", Storage = "copy",
                Groups =
                [
                    new() { Id = "manual", Name = "Folder" },
                    new() { Id = "extras", Name = "Extras", ProviderId = "recipe", DefinitionId = "check.extras", DefinitionVersion = "1.0.0", Role = "extra", Required = false }
                ]
            }
        ]
    }
};
var newer = plan.Definitions.Single(d => d.Id == "check.save") with { Version = "1.1.0", Name = "Profiles v2" };
byte[] exported = RecipeCodec.Write(plan);
var malformed = JsonNode.Parse(exported)!;
malformed["definitions"]![0]!["rules"]![0]!["path"] = "../bad";
var rejected = System.Text.Encoding.UTF8.GetBytes(malformed.ToJsonString());
try
{
    RecipeCodec.Read(rejected);
    throw new InvalidOperationException("Invalid path accepted.");
}
catch (InvalidDataException) { }

if (command == "export")
{
    File.WriteAllBytes(Path.Combine(root, "first.frrecipe.json"), exported);
    File.WriteAllBytes(Path.Combine(root, "update.frrecipe.json"), RecipeCodec.Write(RecipeCodec.DefinitionPackage(newer)));
    File.WriteAllBytes(Path.Combine(root, "invalid.frrecipe.json"), rejected);
    return;
}

var server = new FileServer(Path.Combine(root, "first"));
using var http = new HttpClient(server);
var client = new RecipeCatalogClient(http, Path.Combine(root, "cache"));
foreach (var field in new[] { "version", "name", "path", "id", "requiredPlugins", "targets", "isRecommended" })
{
    foreach (var omit in new[] { false, true })
    {
        var invalid = JsonNode.Parse(File.ReadAllBytes(Path.Combine(server.Root, "index.json")))!;
        var entry = invalid["recipes"]![0]!.AsObject();
        if (omit) entry.Remove(field);
        else entry[field] = null;
        server.InvalidIndex = System.Text.Encoding.UTF8.GetBytes(invalid.ToJsonString());
        try
        {
            await client.GetAsync();
            throw new InvalidOperationException($"Accepted {(omit ? "missing" : "null")} {field}.");
        }
        catch (InvalidDataException) { }
        Check(await client.ReadCachedAsync() is null, "Invalid catalog reached the cache.");
    }
}
server.InvalidIndex = null;
var first = await client.GetAsync();
Check(first.Recipes.Count > 1 && first.Definitions.Count > 0, "Expected a nonempty index and official sources.");
Check((await client.ReadDefinitionsAsync()).Count == 0, "Browsing activated definitions.");
foreach (var item in first.Recipes.Concat(first.Definitions))
{
    Check(first.FindCode(item.ShareCode.ToLowerInvariant()) == item, "Code lookup mismatch.");
    var bytes = await client.DownloadAsync(item);
    var model = RecipeCodec.Read(bytes);
    var roundTrip = RecipeCodec.Read(RecipeCodec.Write(model));
    Check(RecipeCodec.Write(roundTrip).SequenceEqual(RecipeCodec.Write(model)), "Unstable Host serialization.");
    if (item.Id == plan.Recipe.Id)
    {
        Check(exported.SequenceEqual(RecipeCodec.Write(roundTrip)), "Host export changed during reviewer import.");
        CheckSources(roundTrip, Path.Combine(root, "workspace"));
    }
    Console.WriteLine($"{item.ShareCode}  {item.Id} {item.Version}");
}
await client.RefreshDefinitionsAsync();
var pinned = first.Recipes.Single(item => item.Id == "check.portable");
Check((await client.ReadDefinitionsAsync()).Any(d => d.Id == newer.Id && d.Version == "1.0.0"), "Initial activation failed.");
server.Root = Path.Combine(root, "next");
var second = await client.GetAsync();
Check(second.Definitions.Single(item => item.Id == newer.Id).Version == newer.Version, "No new definition.");
Check(second.Recipes.Single(item => item.Id == pinned.Id).Sha256 == pinned.Sha256, "Update replaced a pinned definition.");
server.CorruptPackages = true;
try
{
    await client.RefreshDefinitionsAsync();
    throw new InvalidOperationException("Corrupted download activated.");
}
catch (InvalidDataException) { }
Check((await client.ReadDefinitionsAsync()).Any(d => d.Id == newer.Id && d.Version == "1.0.0"), "Lost old active generation.");
server.CorruptPackages = false;
await client.RefreshDefinitionsAsync();
Check((await client.ReadDefinitionsAsync()).Any(d => d.Id == newer.Id && d.Version == newer.Version), "New definition not activated.");
server.Offline = true;
Check((await client.GetAsync()).UsedCache, "Offline fallback failed.");
Check(RecipeCodec.Read(await client.DownloadAsync(pinned)).Definitions.Single(d => d.Id == newer.Id).Version == "1.0.0", "Offline package changed.");
server.Offline = false;
server.InvalidIndex = """{"format":"FolderRewind.Catalog/1","recipes":[],"definitions":[]}"""u8.ToArray();
var retired = await client.GetAsync();
Check(!retired.UsedCache && retired.FindCode(pinned.ShareCode) is null, "The published withdrawal was ignored.");
try
{
    await client.DownloadAsync(pinned);
    throw new InvalidOperationException("A withdrawn selection was fetched.");
}
catch (InvalidDataException) { }
Check((await client.ReadDefinitionsAsync()).Count > 0, "Browsing rewrote active definitions after withdrawal.");
await client.RefreshDefinitionsAsync();
Check((await client.ReadDefinitionsAsync()).Count == 0, "An empty verified generation could not be activated.");
Console.WriteLine("PASS: production Core, repository, catalog download, definition update, invalid inputs and offline cache.");

static void CheckSources(RecipePackage package, string workspace)
{
    foreach (var profile in new[] { "user1", "user2", "not-a-save" })
    {
        var directory = Directory.CreateDirectory(Path.Combine(workspace, "Profiles", profile, "Saves"));
        File.WriteAllText(Path.Combine(directory.FullName, "cache.txt"), "excluded");
        if (profile != "not-a-save") File.WriteAllText(Path.Combine(directory.FullName, "first.sav"), "sample");
    }
    var scan = DiscoveryRuleEngine.Resolve(package.Definitions, _ => [new(workspace, "profiles")], CancellationToken.None);
    Check(scan.Hits.Count == 2 && scan.Hits.All(hit => hit.RequiresReview), "Unexpected profile matches.");
    var output = package.Recipe!.Outputs.Single(item => item.Id == "worlds");
    var group = output.Groups.Single();
    var selected = scan.Hits.Select(hit =>
    {
        var scope = BackupSourceScopePatternSet.Compile(hit.Rule.Include);
        Check(scope.IsMatch("first.sav") && !scope.IsMatch("cache.txt"), "The include scope changed.");
        return new RecipeMatch(group.Id, hit.Location.InstanceId, hit.Path, hit.Rule.Include);
    }).ToArray();
    var partitions = RecipeComposition.Partition(output, selected);
    Check(partitions.Count == 2 && partitions.All(part => part.Ready), "Expected two independent reviewed projects.");
    var pending = RecipeComposition.Partition(package.Recipe.Outputs.Single(item => item.Id == "copy"), []);
    Check(!pending.Single().Ready, "An unavailable copy project was applied.");
}

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}

sealed class FileServer(string root) : HttpMessageHandler
{
    public string Root { get; set; } = root;
    public byte[]? InvalidIndex { get; set; }
    public bool CorruptPackages { get; set; }
    public bool Offline { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        const string prefix = "https://raw.githubusercontent.com/Leafuke/folderrewind-official-templates/catalog/v1/";
        if (Offline) throw new HttpRequestException("Offline");
        var uri = request.RequestUri!.AbsoluteUri;
        if (!uri.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("Unexpected origin.");
        string path = uri[prefix.Length..];
        if (path != "index.json" && !System.Text.RegularExpressions.Regex.IsMatch(path, @"\Aobjects/[A-F0-9]{64}\.frrecipe\.json\z"))
            throw new InvalidDataException("Unexpected path.");
        byte[] bytes = path == "index.json" && InvalidIndex is not null ? InvalidIndex
            : CorruptPackages && path != "index.json" ? [0] : File.ReadAllBytes(Path.Combine(Root, path));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
