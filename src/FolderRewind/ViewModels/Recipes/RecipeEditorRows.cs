using CommunityToolkit.Mvvm.ComponentModel;
using FolderRewind.Recipes;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;

namespace FolderRewind.ViewModels;

internal static class RecipeEditorFields
{
    public static string NewId(string prefix) => $"{prefix}.{Guid.NewGuid():N}";
    public static string Label(string field) => I18n.GetString("RecipeEditor_" + field);
    public static string[] Choices(params string[] fields) => fields.Select(Label).ToArray();
    public static string Lines(IEnumerable<string> lines) => string.Join(Environment.NewLine, lines);
    public static List<string> Split(string value) => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries
        | StringSplitOptions.TrimEntries).ToList();

    public static int? Number(string text, int min, int max, string label)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number >= min && number <= max) return number;
        throw new InvalidDataException(I18n.Format("RecipeEditor_InvalidNumber", Label(label), min, max));
    }
}

public sealed partial class EditableRecipeRule : ViewModelBase
{
    private static readonly string[] Roots = ["manual", "documents", "local", "roaming", "low", "savedGames", "installation", "process"];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] public partial string Role { get; set; } = "save";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label), nameof(NeedsHint))]
    public partial int Root { get; set; }
    [ObservableProperty] public partial string Hint { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] public partial string Path { get; set; } = "";
    [ObservableProperty] public partial string Markers { get; set; } = "";
    [ObservableProperty] public partial string Include { get; set; } = "";
    public bool NeedsHint => Root is 6 or 7;
    public string Label => $"{Role} · {Roots[Math.Clamp(Root, 0, Roots.Length - 1)]}/{Path}";

    public EditableRecipeRule() { }
    public EditableRecipeRule(DiscoveryRule rule)
    {
        Role = rule.Role;
        Root = Array.IndexOf(Roots, rule.Root);
        Hint = rule.Hint;
        Path = rule.Path;
        Markers = RecipeEditorFields.Lines(rule.Markers);
        Include = RecipeEditorFields.Lines(rule.Include);
    }

    internal DiscoveryRule Build() => new()
    {
        Root = Roots[Math.Clamp(Root, 0, Roots.Length - 1)],
        Role = Role.Trim(), Hint = NeedsHint ? Hint.Trim() : "",
        Path = Path.Trim().Replace('\\', '/'),
        Markers = RecipeEditorFields.Split(Markers), Include = RecipeEditorFields.Split(Include)
    };
}

public sealed partial class EditableRecipeDefinition : ViewModelBase
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] public partial string Id { get; set; } = RecipeEditorFields.NewId("location");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] public partial string Name { get; set; } = RecipeEditorFields.Label("NewDefinition");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label))] public partial string Version { get; set; } = "1.0.0";
    public string Label => $"{Name} · {Version} · {Id}";
    public ObservableCollection<EditableRecipeRule> Rules { get; } = [];

    public EditableRecipeDefinition() => Rules.Add(new());
    public EditableRecipeDefinition(DiscoveryDefinition value)
    {
        Id = value.Id;
        Version = value.Version;
        Name = value.Name;
        foreach (var rule in value.Rules) Rules.Add(new(rule));
    }

    internal DiscoveryDefinition Build() => new()
    {
        Id = Id.Trim(), Version = Version.Trim(), Name = Name.Trim(),
        Rules = Rules.Select(item => item.Build()).ToList()
    };
}

public sealed partial class EditableRecipeGroup : ViewModelBase
{
    [ObservableProperty] public partial string Id { get; set; } = RecipeEditorFields.NewId("group");
    [ObservableProperty] public partial string Name { get; set; } = RecipeEditorFields.Label("NewGroup");
    [ObservableProperty] public partial bool Required { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UsesPlugin), nameof(UsesExternal), nameof(HasRole))]
    public partial int Source { get; set; }
    [ObservableProperty] public partial string Provider { get; set; } = "";
    [ObservableProperty] public partial string ExternalId { get; set; } = "";
    [ObservableProperty] public partial string Role { get; set; } = "";
    [ObservableProperty] public partial string Include { get; set; } = "";
    public bool UsesPlugin => Source == 3;
    public bool UsesExternal => Source >= 2;
    public bool HasRole => Source >= 1;
    internal EditableRecipeDefinition? Definition { get; set; }

    public EditableRecipeGroup() { }
    internal EditableRecipeGroup(RecipeGroup group, IEnumerable<EditableRecipeDefinition> definitions)
    {
        Id = group.Id;
        Name = group.Name;
        Required = group.Required;
        Include = RecipeEditorFields.Lines(group.Include);
        Source = group.ProviderId switch { "manual" => 0, "recipe" => 1, "ludusavi" => 2, _ => 3 };
        Provider = UsesPlugin ? group.ProviderId : "";
        ExternalId = UsesExternal ? group.DefinitionId : "";
        Role = group.Role;
        if (Source == 1) Definition = definitions.Single(d => d.Id == group.DefinitionId && d.Version == group.DefinitionVersion);
    }

    internal RecipeGroup Build() => new()
    {
        Id = Id.Trim(), Name = Name.Trim(), Required = Required,
        ProviderId = Source switch { 0 => "manual", 1 => "recipe", 2 => "ludusavi", _ => Provider.Trim() },
        DefinitionId = Source == 1 ? Definition!.Id.Trim() : UsesExternal ? ExternalId.Trim() : "",
        DefinitionVersion = Source == 1 ? Definition!.Version.Trim() : "",
        Role = HasRole ? Role.Trim() : "", Include = RecipeEditorFields.Split(Include)
    };
}

public sealed partial class EditableRecipeFilter : ViewModelBase
{
    internal static readonly string[] Kinds = ["Any", "File", "Directory"];
    public string[] Labels { get; } = RecipeEditorFields.Choices("Any", "File", "Directory");
    [ObservableProperty] public partial string Pattern { get; set; } = "";
    [ObservableProperty] public partial int Target { get; set; }
    [ObservableProperty] public partial bool Legacy { get; set; }
    public EditableRecipeFilter() { }
    internal EditableRecipeFilter(RecipeFilter item)
    {
        Pattern = item.Pattern;
        Target = Array.IndexOf(Kinds, item.Target);
        Legacy = item.Semantics == 1;
    }

    internal RecipeFilter Build() => new()
    {
        Pattern = Pattern.Trim(), Target = Kinds[Math.Clamp(Target, 0, 2)], Semantics = Legacy && Target == 0 ? 1 : 2
    };
}

public sealed partial class EditableRecipeOutput : ViewModelBase
{
    private static readonly string[] Organizations = ["instance", "resource", "aggregate"];
    [ObservableProperty] public partial string Id { get; set; } = RecipeEditorFields.NewId("project");
    [ObservableProperty] public partial string Name { get; set; } = RecipeEditorFields.Label("NewOutput");
    [ObservableProperty] public partial string OwnerId { get; set; } = "folderrewind.core";
    [ObservableProperty] public partial string KindId { get; set; } = "default";
    [ObservableProperty] public partial int Organization { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsHistory))] public partial int Storage { get; set; }
    public bool IsHistory => Storage == 0;
    [ObservableProperty] public partial string Compression { get; set; } = "";
    [ObservableProperty] public partial string Retention { get; set; } = "";
    [ObservableProperty] public partial string Interval { get; set; } = "";
    [ObservableProperty] public partial int Smart { get; set; }
    [ObservableProperty] public partial int SkipUnchanged { get; set; }
    [ObservableProperty] public partial bool Whitelist { get; set; }
    public ObservableCollection<EditableRecipeFilter> Filters { get; } = [];
    public ObservableCollection<EditableRecipeGroup> Groups { get; } = [];

    public EditableRecipeOutput() => Groups.Add(new());
    internal EditableRecipeOutput(RecipeOutput output, IEnumerable<EditableRecipeDefinition> definitions)
    {
        Id = output.Id;
        Name = output.Name;
        OwnerId = output.OwnerId;
        KindId = output.KindId;
        Organization = Array.IndexOf(Organizations, output.Organization);
        Storage = output.Storage == "history" ? 0 : 1;
        var policy = output.Policy;
        Compression = policy.CompressionLevel?.ToString(CultureInfo.InvariantCulture) ?? "";
        Retention = policy.KeepCount?.ToString(CultureInfo.InvariantCulture) ?? "";
        Interval = policy.IntervalMinutes?.ToString(CultureInfo.InvariantCulture) ?? "";
        Smart = Choice(policy.Smart);
        SkipUnchanged = Choice(policy.SkipUnchanged);
        Whitelist = policy.Whitelist;
        foreach (var item in policy.Filters) Filters.Add(new(item));
        foreach (var group in output.Groups) Groups.Add(new(group, definitions));
    }

    private static int Choice(bool? value) => value is null ? 0 : value == true ? 1 : 2;
    private static bool? Optional(int value) => value switch { 1 => true, 2 => false, _ => null };

    internal RecipeOutput Build() => new()
    {
        Id = Id.Trim(), Name = Name.Trim(), OwnerId = OwnerId.Trim(), KindId = KindId.Trim(),
        Organization = Organizations[Math.Clamp(Organization, 0, 2)], Storage = IsHistory ? "history" : "copy",
        Groups = Groups.Select(group => group.Build()).ToList(),
        Policy = new RecipePolicy
        {
            CompressionLevel = IsHistory ? RecipeEditorFields.Number(Compression, 0, 9, "Compression.Header") : null,
            KeepCount = IsHistory ? RecipeEditorFields.Number(Retention, 0, 100000, "Retention.Header") : null,
            IntervalMinutes = RecipeEditorFields.Number(Interval, 1, 525600, "Interval.Header"),
            Smart = IsHistory ? Optional(Smart) : null, SkipUnchanged = IsHistory ? Optional(SkipUnchanged) : null,
            Whitelist = Whitelist, Filters = Filters.Select(item => item.Build()).ToList()
        }
    };
}
