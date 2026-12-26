namespace FolderRewind.Recipes;

/// <summary>Only portable declarations belong here. Project IDs, authority and plug-in state are local.</summary>
public sealed record RecipePackage
{
    [System.Text.Json.Serialization.JsonRequired] public string Format { get; set; } = null!;
    public Recipe? Recipe { get; set; }
    public List<DiscoveryDefinition> Definitions { get; set; } = [];
}

public sealed record Recipe
{
    [System.Text.Json.Serialization.JsonRequired] public string Id { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string Version { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string Name { get; set; } = null!;
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Guidance { get; set; } = "";
    public List<string> RequiredPlugins { get; set; } = [];
    [System.Text.Json.Serialization.JsonRequired] public List<RecipeOutput> Outputs { get; set; } = null!;
}

public sealed record RecipeOutput
{
    [System.Text.Json.Serialization.JsonRequired] public string Id { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string Name { get; set; } = null!;
    public string OwnerId { get; set; } = "folderrewind.core";
    public string KindId { get; set; } = "default";
    public string Organization { get; set; } = "instance";
    public string Storage { get; set; } = "history";
    public RecipePolicy Policy { get; set; } = new();
    [System.Text.Json.Serialization.JsonRequired] public List<RecipeGroup> Groups { get; set; } = null!;
}

public sealed record RecipePolicy
{
    public int? CompressionLevel { get; set; }
    public bool? Smart { get; set; }
    public int? KeepCount { get; set; }
    public bool? SkipUnchanged { get; set; }
    public int? IntervalMinutes { get; set; }
    public bool Whitelist { get; set; }
    public List<RecipeFilter> Filters { get; set; } = [];
}

public sealed record RecipeFilter
{
    [System.Text.Json.Serialization.JsonRequired] public string Pattern { get; set; } = null!;
    public string Target { get; set; } = "Any";
    public int Semantics { get; set; } = 2;
}

public sealed record RecipeGroup
{
    [System.Text.Json.Serialization.JsonRequired] public string Id { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string Name { get; set; } = null!;
    public bool Required { get; set; } = true;
    public string ProviderId { get; set; } = "manual";
    public string DefinitionId { get; set; } = "";
    public string DefinitionVersion { get; set; } = "";
    public string Role { get; set; } = "";
    public List<string> Include { get; set; } = [];
}

public sealed record DiscoveryDefinition
{
    [System.Text.Json.Serialization.JsonRequired] public string Id { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string Version { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string Name { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public List<DiscoveryRule> Rules { get; set; } = null!;
}

public sealed record DiscoveryRule
{
    [System.Text.Json.Serialization.JsonRequired] public string Role { get; set; } = null!;
    [System.Text.Json.Serialization.JsonRequired] public string Root { get; set; } = null!;
    public string Hint { get; set; } = "";
    public string Path { get; set; } = "";
    public List<string> Markers { get; set; } = [];
    public List<string> Include { get; set; } = [];
}
