using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FolderRewind.Recipes;

public sealed record RecipeCatalogTarget(string ProviderId, string DefinitionId);

public sealed record RecipeCatalogItem
{
    public required string Id { get; init; }
    public required string Version { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Author { get; init; }
    public required string ShareCode { get; init; }
    public required bool IsRecommended { get; init; }
    public required string Sha256 { get; init; }
    public required string Path { get; init; }
    public required IReadOnlyList<string> RequiredPlugins { get; init; }
    public required IReadOnlyList<RecipeCatalogTarget> Targets { get; init; }
    [JsonIgnore] public bool IsDefinition { get; internal init; }

    public bool Matches(string providerId, string definitionId) => Targets.Any(target =>
        StringComparer.OrdinalIgnoreCase.Equals(target.ProviderId, providerId)
        && StringComparer.Ordinal.Equals(target.DefinitionId, definitionId));

    internal RecipePackage CheckPackage(byte[] bytes)
    {
        if (!StringComparer.Ordinal.Equals(RecipeCodec.Digest(bytes), Sha256))
            throw new InvalidDataException("Catalog object digest mismatch.");
        var package = RecipeCodec.Read(bytes);
        if (IsDefinition)
        {
            if (package.Recipe is not null || package.Definitions.Count != 1
                || package.Definitions[0].Id != Id || package.Definitions[0].Version != Version
                || package.Definitions[0].Name != Name)
                throw new InvalidDataException("Wrong discovery definition for catalog entry.");
        }
        else if (package.Recipe is not { } recipe || recipe.Id != Id || recipe.Version != Version
                 || recipe.Name != Name || recipe.Description != Description || recipe.Author != Author
                 || !recipe.RequiredPlugins.ToHashSet(StringComparer.Ordinal).SetEquals(RequiredPlugins)
                 || !recipe.Outputs.SelectMany(output => output.Groups)
                     .Where(group => group.ProviderId != "manual")
                     .Select(group => new RecipeCatalogTarget(group.ProviderId, group.DefinitionId))
                     .ToHashSet().SetEquals(Targets))
        {
            throw new InvalidDataException("Recipe metadata does not match the catalog.");
        }

        return package;
    }
}

public sealed partial record RecipeCatalogSnapshot
{
    public required string Format { get; init; }
    public required IReadOnlyList<RecipeCatalogItem> Recipes { get; init; }
    public required IReadOnlyList<RecipeCatalogItem> Definitions { get; init; }
    [JsonIgnore] public bool UsedCache { get; internal init; }

    public RecipeCatalogItem? FindCode(string? code) =>
        Recipes.Concat(Definitions).FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.ShareCode, code?.Trim()));

    [GeneratedRegex(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[A-HJ-NP-Z2-9]{5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    internal static bool ValidDigest(string value) => value is { Length: 64 }
        && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    internal static RecipeCatalogSnapshot Read(byte[] json)
    {
        RecipeCatalogSnapshot result;
        try
        {
            result = JsonSerializer.Deserialize(json, RecipeCatalogJson.Default.RecipeCatalogSnapshot)
                ?? throw new InvalidDataException("Missing catalog.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Malformed catalog.", error);
        }
        if (result.Format != "FolderRewind.Catalog/1" || result.Recipes.Count + result.Definitions.Count > 10000)
            throw new InvalidDataException("Unsupported catalog format or size.");

        var codes = new HashSet<string>(StringComparer.Ordinal);
        var recommendations = new HashSet<RecipeCatalogTarget>();
        void Check(IEnumerable<RecipeCatalogItem> items, bool definitions)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in items)
            {
                if (entry is null || !RecipeCodec.IsId(entry.Id) || !ids.Add(entry.Id)
                    || entry.Version.Length > 32 || !VersionPattern().IsMatch(entry.Version)
                    || !CodePattern().IsMatch(entry.ShareCode) || !codes.Add(entry.ShareCode)
                    || string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 160
                    || entry.Description.Length > 4096 || entry.Author.Length > 160
                    || !ValidDigest(entry.Sha256) || entry.Path != $"objects/{entry.Sha256}.frrecipe.json"
                    || entry.RequiredPlugins.Count > 32
                    || entry.RequiredPlugins.Any(id => id is null || !RecipeCodec.IsId(id))
                    || entry.RequiredPlugins.Distinct(StringComparer.Ordinal).Count() != entry.RequiredPlugins.Count
                    || entry.Targets.Count > 4096
                    || entry.Targets.Any(target => target is null || !RecipeCodec.IsId(target.ProviderId)
                        || target.ProviderId == "manual" || string.IsNullOrWhiteSpace(target.DefinitionId)
                        || target.DefinitionId.Length > 256)
                    || entry.Targets.Distinct().Count() != entry.Targets.Count
                    || definitions && (entry.Targets.Count != 0 || entry.RequiredPlugins.Count != 0
                        || entry.IsRecommended || entry.Author.Length != 0 || entry.Description.Length != 0)
                    || entry.IsRecommended && entry.Targets.Any(target => !recommendations.Add(target)))
                    throw new InvalidDataException("Invalid or duplicate catalog entry.");
            }
        }
        Check(result.Recipes, false);
        Check(result.Definitions, true);
        return result with
        {
            Definitions = result.Definitions.Select(item => item with { IsDefinition = true }).ToArray()
        };
    }
}

internal sealed record RecipeCatalogCache(string Sha256, string? ETag, byte[] Bytes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 24)]
[JsonSerializable(typeof(RecipeCatalogSnapshot))]
[JsonSerializable(typeof(RecipeCatalogCache))]
internal sealed partial class RecipeCatalogJson : JsonSerializerContext;
