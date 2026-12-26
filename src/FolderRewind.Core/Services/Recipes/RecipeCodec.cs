using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FolderRewind.Services;

namespace FolderRewind.Recipes;

[JsonSerializable(typeof(RecipePackage))]
[JsonSerializable(typeof(DiscoveryDefinition))]
[JsonSerializable(typeof(RecipePolicy))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(RecipeState))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = true)]
internal partial class RecipeJson : JsonSerializerContext;

public static partial class RecipeCodec
{
    public const string Format = "FolderRewind.Recipe/1";
    public const int MaxBytes = 2 * 1024 * 1024;
    public const string Extension = ".frrecipe.json";

    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static RecipePackage Read(byte[] bytes)
    {
        Check(bytes.Length is > 0 and <= MaxBytes, "size");
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 24 });
            Check(doc.RootElement.ValueKind == JsonValueKind.Object, "format");
            Check(!doc.RootElement.TryGetProperty("Magic", out _), "Magic (V1/V2)");
            CheckStructure(doc.RootElement);
            var package = doc.RootElement.Deserialize(RecipeJson.Default.RecipePackage)!;
            Validate(package);
            return package;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(error.Path ?? "JSON", error);
        }
    }

    private static void CheckStructure(JsonElement node)
    {
        Check(node.ValueKind != JsonValueKind.Null, "null");
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var field in node.EnumerateObject()) CheckStructure(field.Value);
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray()) CheckStructure(item);
    }

    public static byte[] Write(RecipePackage package)
    {
        Validate(package);
        // Dependency order has no meaning. Keep output, group and rule order intact.
        if (package.Definitions.Count > 1)
            package = package with { Definitions = package.Definitions.OrderBy(d => d.Id, StringComparer.Ordinal).ToList() };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(package, RecipeJson.Default.RecipePackage);
        Check(bytes.Length <= MaxBytes, "size");
        return bytes;
    }

    public static RecipePackage DefinitionPackage(DiscoveryDefinition definition) =>
        new() { Format = Format, Definitions = [definition] };

    public static string DefinitionDigest(DiscoveryDefinition definition) =>
        Digest(Write(DefinitionPackage(definition)));

    public static void Validate(RecipePackage package)
    {
        Check(package.Format == Format, "format");
        var definitions = new Dictionary<string, DiscoveryDefinition>(StringComparer.Ordinal);
        Check(package.Definitions.Count <= 64, "definitions");
        foreach (var definition in package.Definitions)
        {
            Header(definition.Id, definition.Version, definition.Name);
            Check(definitions.TryAdd(definition.Id, definition), "definition.id");
            Check(definition.Rules.Count is > 0 and <= 128, "rules");
            foreach (var rule in definition.Rules) ValidateRule(rule);
        }
        if (package.Recipe is not { } recipe)
        {
            Check(definitions.Count == 1, "recipe");
            return;
        }
        Header(recipe.Id, recipe.Version, recipe.Name);
        Text(recipe.Author, 160);
        Text(recipe.Description, 4096);
        Text(recipe.Guidance, 4096);
        Check(recipe.RequiredPlugins.Count <= 32 && recipe.RequiredPlugins.All(IsId)
            && recipe.RequiredPlugins.Distinct().Count() == recipe.RequiredPlugins.Count, "requiredPlugins");
        var used = new HashSet<string>();
        Unique(recipe.Outputs.Select(o => o.Id), "outputs");
        foreach (var output in recipe.Outputs)
        {
            Text(output.Name, 160, true);
            Check(IsId(output.OwnerId) && IsId(output.KindId), "kind");
            Check(output.Organization is "instance" or "resource" or "aggregate", "organization");
            Check(output.Storage is "history" or "copy", "storage");
            ValidatePolicy(output.Policy, output.Storage == "copy");
            Unique(output.Groups.Select(g => g.Id), "groups");
            foreach (var group in output.Groups)
            {
                Text(group.Name, 160, true);
                Check(IsId(group.ProviderId), "providerId");
                Check(group.Role.Length == 0 || IsId(group.Role), "role");
                Patterns(group.Include);
                if (group.ProviderId == "recipe")
                {
                    Check(definitions.TryGetValue(group.DefinitionId, out var definition)
                        && definition.Version == group.DefinitionVersion
                        && definition.Rules.Any(r => r.Role == group.Role), "definition");
                    used.Add(group.DefinitionId);
                }
                else
                {
                    Check(group.DefinitionVersion.Length == 0, "definitionVersion");
                    if (group.ProviderId == "manual")
                        Check(group.DefinitionId.Length == 0 && group.Role.Length == 0, "manual");
                    else Text(group.DefinitionId, 256, true);
                }
            }
        }
        Check(used.Count == definitions.Count, "definitions");
    }

    private static void Unique(IEnumerable<string> ids, string label)
    {
        var seen = new HashSet<string>();
        foreach (var id in ids) Check(IsId(id) && seen.Add(id), label + ".id");
        Check(seen.Count is > 0 and <= 64, label);
    }

    private static void Header(string id, string version, string name)
    {
        Check(IsId(id), "id");
        Check(version.Length <= 32 && VersionPattern().IsMatch(version), "version");
        Text(name, 160, true);
    }

    public static void ValidateRule(DiscoveryRule rule)
    {
        Check(IsId(rule.Role), "role");
        Check(rule.Root is "manual" or "documents" or "local" or "roaming" or "low"
            or "savedGames" or "installation" or "process", "root");
        if (rule.Root == "process")
            Check(Leaf(rule.Hint) && rule.Hint.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), "hint");
        else if (rule.Root == "installation") Check(IsId(rule.Hint), "hint");
        else Check(rule.Hint.Length == 0, "hint");
        var parts = rule.Path.Length == 0 ? [] : rule.Path.Split('/');
        Check(parts.Length <= 16 && parts.Count(p => p == "*") <= 4
            && parts.All(p => p == "*" || Leaf(p)), "path");
        Check(rule.Root == "manual" || parts.Any(p => p != "*") || rule.Markers.Count > 0, "path");
        Check(rule.Markers.Count <= 16 && rule.Markers.All(p => Leaf(p, true)), "markers");
        Patterns(rule.Include);
    }

    public static void ValidatePolicy(RecipePolicy policy, bool copy)
    {
        Check(policy.KeepCount is null or >= 0 and <= 100000, "keepCount");
        Check(policy.CompressionLevel is null or >= 0 and <= 9, "compressionLevel");
        Check(policy.IntervalMinutes is null or >= 1 and <= 525600, "intervalMinutes");
        Check(!copy || policy.CompressionLevel == null && policy.KeepCount == null
            && policy.Smart == null && policy.SkipUnchanged == null, "copy");
        Check(!policy.Whitelist || policy.Filters.Count > 0, "whitelist");
        Check(policy.Filters.Count <= 256, "filters");
        foreach (var f in policy.Filters)
        {
            Check(f.Target is "Any" or "File" or "Directory"
                && (f.Semantics == 2 || f.Semantics == 1 && f.Target == "Any"), "target");
            Check(SafePattern(f.Pattern), "filters.pattern");
        }
    }

    private static void Patterns(List<string> patterns)
    {
        Check(patterns.Count <= 256 && patterns.All(SafePattern), "include");
        if (patterns.Count != 0) BackupSourceScopePatternSet.Compile(patterns);
    }

    private static bool SafePattern(string value) => BackupSourceScopePatternSet.IsSafeRelativePattern(value)
        && !value.Contains(':') && !value.Contains('\\') && !value.StartsWith('/')
        && value.Trim() == value && !value.Any(char.IsControl);

    private static bool Leaf(string value, bool glob = false) =>
        value.Length is > 0 and <= 240 && value.Trim() == value && !value.EndsWith('.')
        && value.IndexOfAny(['/', '\\', ':', '"', '|', '<', '>', '{', '}', '%', '$']) < 0
        && !value.Any(char.IsControl) && (glob || value.IndexOfAny(['*', '?']) < 0);

    private static void Text(string value, int max, bool required = false) =>
        Check(value.Length <= max && !value.Contains('\0') && (!required || !string.IsNullOrWhiteSpace(value)), "text");

    public static bool IsId(string id) => IdPattern().IsMatch(id);
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,95}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
    [GeneratedRegex(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    private static void Check(bool condition, string field)
    {
        if (!condition) throw new InvalidDataException(field);
    }
}
