using System.Text.Json;

namespace FolderRewind.Recipes;

// Device-local catalog pointers. A package never contains these or an application record.
public sealed class RecipeState
{
    public bool OfficialDefinitionsEnabled { get; set; }
    public List<RecipeEntry> Library { get; set; } = [];
    public List<RecipeInstance> Instances { get; set; } = [];

    public RecipeState Copy() => JsonSerializer.Deserialize(
        JsonSerializer.SerializeToUtf8Bytes(this, RecipeJson.Default.RecipeState), RecipeJson.Default.RecipeState)!;
}

public sealed record RecipeEntry(string Id, string Version, string Name, string Digest, bool IsDefinition,
    bool Enabled = false, string Code = "", bool Recommended = false);

public sealed record RecipeInstance
{
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [System.Text.Json.Serialization.JsonRequired] public string Name { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string PackageDigest { get; set; } = null!;
    public List<OutputDefaults> Defaults { get; set; } = [];
    public List<RecipeBinding> Bindings { get; set; } = [];
    public List<string> Exclusions { get; set; } = [];
    public Dictionary<string,string> ManualRoots { get; set; } = [];
}

public sealed record OutputDefaults(string OutputId, string Organization, string Storage, RecipePolicy Policy,
    string DestinationParent = "", bool RequiresPassword = false);

public enum RecipeBindingStatus { Pending, Review, Created, Skipped, Detached }

public sealed record RecipeBinding(string OutputId, string Partition, RecipeBindingStatus Status,
    string ProjectId = "", string Name = "", RecipePolicy? Applied = null)
{
    public string PendingDestination { get; set; } = "";
    public Dictionary<string, string> CopySlots { get; set; } = [];
    public List<BoundResource> Resources { get; set; } = [];
}

public sealed record BoundResource(string GroupId, string InstanceId, string Path, List<string> Include, string SourceId)
{
    public string ProviderId { get; set; } = "";
    public string DefinitionId { get; set; } = "";
    public string SetId { get; set; } = "";
}

public sealed record RecipeMatch(string GroupId, string InstanceId, string Path, IReadOnlyList<string> Include,
    bool Selected = true, bool RequiresReview = false);
public sealed record RecipePartition(string Key, IReadOnlyList<RecipeMatch> Matches, IReadOnlyList<string> Missing,
    bool NeedsReview)
{
    public bool Ready => Matches.Count != 0 && Missing.Count == 0 && !NeedsReview;
}

public static class RecipeComposition
{
    // A group can expose independent subsets of the same root. Record each choice
    // separately, while keeping the project identity stable across definition edits.
    public static string MatchKey(string outputId, RecipeMatch match) =>
        RecipeCodec.Digest(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            ResourceKey(outputId, match),
            string.Join('\0', match.Include.Select(pattern => pattern.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal))
        }, RecipeJson.Default.StringArray));

    private static string ResourceKey(string outputId, RecipeMatch match) =>
        RecipeCodec.Digest(JsonSerializer.SerializeToUtf8Bytes(new[] { outputId, match.GroupId, match.InstanceId,
            Path.TrimEndingDirectorySeparator(match.Path).ToUpperInvariant() }, RecipeJson.Default.StringArray));

    public static IReadOnlyList<RecipePartition> Partition(RecipeOutput output, IEnumerable<RecipeMatch> candidates)
    {
        var groups = output.Groups.ToDictionary(g => g.Id);
        var selected = candidates.Where(m => groups.ContainsKey(m.GroupId) && (m.Selected || m.RequiresReview)).ToList();
        var batches = selected.GroupBy(match => output.Organization switch
        {
            "aggregate" => "*",
            "resource" => ResourceKey(output.Id, match),
            "instance" => match.InstanceId,
            _ => throw new InvalidDataException("organization")
        }).ToArray();
        var result = new List<RecipePartition>();
        foreach (var batch in batches)
        {
            var matches = batch.Where(x => x.Selected).ToList();
            var missing = output.Groups.Where(g => g.Required
                && !matches.Any(m => m.GroupId == g.Id)
                && (output.Organization != "resource" || !selected.Any(m =>
                    m.Selected && m.GroupId == g.Id && m.InstanceId == batch.First().InstanceId)))
                .Select(g => g.Id).ToArray();
            var review = batch.Any(x => x.RequiresReview || !Path.IsPathFullyQualified(x.Path))
                || matches.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                    .Any(g => g.Any(x => x.Include.Count == 0) && g.Any(x => x.Include.Count != 0));
            result.Add(new(batch.Key, matches, missing, review));
        }
        if (result.Count == 0)
            result.Add(new("", [], groups.Values.Where(g => g.Required).Select(g => g.Id).ToArray(), false));
        return result;
    }
}

public enum PolicyField { Compression, Smart, Retention, SkipUnchanged, Interval, Filters }

public sealed record PolicyChange(PolicyField Field, string Before, string Current, string Proposed,
    bool Customized, bool RequiresConsent);

public static class RecipeSync
{
    public static string Value(RecipePolicy p, PolicyField field) => field switch
    {
        PolicyField.Compression => p.CompressionLevel?.ToString() ?? "",
        PolicyField.Smart => p.Smart?.ToString() ?? "",
        PolicyField.Retention => p.KeepCount?.ToString() ?? "",
        PolicyField.SkipUnchanged => p.SkipUnchanged?.ToString() ?? "",
        PolicyField.Interval => p.IntervalMinutes?.ToString() ?? "",
        PolicyField.Filters => JsonSerializer.Serialize(new RecipePolicy { Filters = p.Filters, Whitelist = p.Whitelist },
            RecipeJson.Default.RecipePolicy),
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    public static IEnumerable<PolicyChange> Changes(RecipePolicy baseline, RecipePolicy current, RecipePolicy next)
    {
        foreach (var field in Enum.GetValues<PolicyField>())
        {
            string before = Value(baseline, field), now = Value(current, field), proposed = Value(next, field);
            if (proposed.Length == 0 || now == proposed) continue;
            bool consent = field is PolicyField.Filters or PolicyField.Interval
                || field == PolicyField.Retention && next.KeepCount > 0
                    && (current.KeepCount is 0 or null || next.KeepCount < current.KeepCount);
            yield return new(field, before, now, proposed, before != now, consent);
        }
    }

    public static RecipePolicy Merge(RecipePolicy current, RecipePolicy next, IEnumerable<PolicyField> fields)
    {
        foreach (var field in fields)
            current = field switch
            {
                PolicyField.Compression => current with { CompressionLevel = next.CompressionLevel },
                PolicyField.Smart => current with { Smart = next.Smart },
                PolicyField.Retention => current with { KeepCount = next.KeepCount },
                PolicyField.SkipUnchanged => current with { SkipUnchanged = next.SkipUnchanged },
                PolicyField.Interval => current with { IntervalMinutes = next.IntervalMinutes },
                PolicyField.Filters => current with { Whitelist = next.Whitelist, Filters = [.. next.Filters] },
                _ => throw new ArgumentOutOfRangeException(nameof(fields))
            };
        return current;
    }
}
