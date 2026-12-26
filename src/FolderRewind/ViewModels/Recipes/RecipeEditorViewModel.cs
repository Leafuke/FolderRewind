using CommunityToolkit.Mvvm.ComponentModel;
using FolderRewind.Recipes;
using FolderRewind.Services;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static FolderRewind.ViewModels.RecipeEditorFields;

namespace FolderRewind.ViewModels;

public sealed partial class RecipeEditorViewModel : ViewModelBase, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _preview;
    private EditableRecipeOutput? _suggestedOutput;
    private byte[]? _original;
    private bool _live;
    private bool _disposed;

    public ObservableCollection<EditableRecipeOutput> Outputs { get; } = [];
    public ObservableCollection<EditableRecipeDefinition> Definitions { get; } = [];
    public string[] Organizations { get; } = Choices("Instance", "Resource", "Aggregate");
    public string[] Modes { get; } = Choices("History", "Copy");
    public string[] Roots { get; } = Choices("Manual", "Documents", "Local", "Roaming", "Low", "SavedGames", "Installation", "Process");
    public string[] Providers { get; } = Choices("Manual", "RuleSource", "Ludusavi", "Plugin");
    public string[] ModeChoices { get; } = Choices("Inherit", "Smart", "Full");
    public string[] BooleanChoices { get; } = Choices("Inherit", "On", "Off");

    [ObservableProperty] public partial string Id { get; set; } = "";
    [ObservableProperty] public partial string Version { get; set; } = "";
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Author { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Guidance { get; set; } = "";
    [ObservableProperty] public partial string Plugins { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDefinition), nameof(Title))]
    public partial bool IsRecipe { get; set; }
    [ObservableProperty] public partial EditableRecipeOutput Output { get; set; } = new();
    [ObservableProperty] public partial EditableRecipeGroup Group { get; set; } = new();
    [ObservableProperty] public partial EditableRecipeDefinition Definition { get; set; } = new();
    [ObservableProperty] public partial EditableRecipeRule Rule { get; set; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasTestRoot))]
    public partial string TestRoot { get; set; } = "";
    [ObservableProperty] public partial string Preview { get; set; } = Label("PreviewHelp");
    [ObservableProperty] public partial bool IsTesting { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool Busy { get; set; }
    public string Title => Label(IsRecipe ? "Recipe" : "Definition");
    public bool ShowDefinition => !IsRecipe || Group.Source == 1;
    public bool CanChooseRoot => Rule.Root == 0 || Rule.NeedsHint;
    public bool HasTestRoot => TestRoot.Length > 0;
    public bool HasError => Error.Length != 0;
    public bool CanEdit => !Busy;
    partial void OnNameChanged(string oldValue, string newValue)
    {
        if (_suggestedOutput is null) return;
        if (_suggestedOutput.Name == oldValue) _suggestedOutput.Name = newValue;
        else _suggestedOutput = null;
    }

    public bool HasChanges
    {
        get
        {
            if (_original is null) return false;
            try { return !_original.SequenceEqual(RecipeCodec.Write(Build())); }
            catch (Exception) { return true; }
        }
    }

    public async Task InitializeAsync(RecipePackage package)
    {
        Busy = true;
        try
        {
            _original = RecipeCodec.Write(package);
            foreach (var definition in package.Definitions) Definitions.Add(new(definition));
            IsRecipe = package.Recipe != null;
            if (package.Recipe is not { } recipe)
            {
                UseDefinition(Definitions.Single());
                return;
            }
            Name = recipe.Name;
            Id = recipe.Id;
            Version = recipe.Version;
            Author = recipe.Author;
            Description = recipe.Description;
            Guidance = recipe.Guidance;
            Plugins = Lines(recipe.RequiredPlugins);
            foreach (var output in recipe.Outputs) Outputs.Add(new(output, Definitions));
            SelectOutput(Outputs[0]);
            if (recipe.Name == I18n.GetString("Recipes_NewName") && Outputs.Count == 1
                && Output.Id == "main" && Output.Name == recipe.Name
                && !ConfigService.CurrentConfig.Recipes.Library.Any(item => !item.IsDefinition && item.Id == Id))
                _suggestedOutput = Output;
            // An unreadable entry must not prevent editing an offline package.
            var saved = ConfigService.CurrentConfig.Recipes.Library.Where(e => e.IsDefinition).ToArray();
            foreach (var entry in saved)
            {
                if (Definitions.Any(d => d.Id == entry.Id && d.Version == entry.Version)) continue;
                try
                {
                    var local = await RecipeLibrary.LoadAsync(entry.Digest, _lifetime.Token);
                    _lifetime.Token.ThrowIfCancellationRequested();
                    Definitions.Add(new(local.Definitions.Single()));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                { Error = I18n.Format("RecipeEditor_Unavailable", entry.Name); }
            }
        }
        finally { Busy = false; }
    }

    public void SelectOutput(EditableRecipeOutput output)
    {
        Output = output;
        SelectGroup(output.Groups[0]);
    }

    public void AddOutput()
    {
        var item = new EditableRecipeOutput { Name = $"{Label("NewOutput")} {Outputs.Count + 1}" };
        Outputs.Add(item);
        SelectOutput(item);
    }

    public void RemoveOutput()
    {
        if (Outputs.Count <= 1) { Error = Label("LastOutput"); return; }
        var old = Output;
        SelectOutput(Outputs.First(item => item != old));
        Outputs.Remove(old);
    }

    public void SelectGroup(EditableRecipeGroup group)
    {
        Group.PropertyChanged -= GroupChanged;
        Group = group;
        Group.PropertyChanged += GroupChanged;
        SelectProvider();
    }

    private void GroupChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(Group.Source)) SelectProvider();
        if (_live && args.PropertyName is nameof(Group.Include) or nameof(Group.Role))
            _ = PreviewAsync(debounce: true);
    }

    private void SelectProvider()
    {
        StopPreview();
        if (Group.Source == 1)
        {
            if (Group.Definition is null) NewDefinition();
            else UseDefinition(Group.Definition);
        }
        OnPropertyChanged(nameof(ShowDefinition));
    }

    public void AddGroup()
    {
        var item = new EditableRecipeGroup { Name = $"{Label("NewGroup")} {Output.Groups.Count + 1}" };
        Output.Groups.Add(item);
        SelectGroup(item);
    }

    public void RemoveGroup()
    {
        if (Output.Groups.Count <= 1) { Error = Label("LastGroup"); return; }
        var old = Group;
        SelectGroup(Output.Groups.First(item => item != old));
        Output.Groups.Remove(old);
    }

    public void NewDefinition()
    {
        var definition = new EditableRecipeDefinition();
        Definitions.Add(definition);
        UseDefinition(definition);
    }

    public void UseDefinition(EditableRecipeDefinition definition)
    {
        if (IsRecipe && Group.Source != 1) return;
        StopPreview();
        if (IsRecipe)
        {
            Group.Definition = definition;
            if (!definition.Rules.Any(rule => rule.Role == Group.Role))
                Group.Role = definition.Rules[0].Role;
        }
        Definition = definition;
        TestRoot = "";
        SelectRule(definition.Rules[0]);
    }

    public void SelectRule(EditableRecipeRule rule)
    {
        StopPreview();
        TestRoot = "";
        Rule.PropertyChanged -= RuleChanged;
        Rule = rule;
        Rule.PropertyChanged += RuleChanged;
        OnPropertyChanged(nameof(CanChooseRoot));
    }

    public void AddRule()
    {
        var rule = new EditableRecipeRule { Role = IsRecipe ? Group.Role : Rule.Role };
        Definition.Rules.Add(rule);
        SelectRule(rule);
    }

    private EditableRecipeGroup[] GroupsLosingRule()
    {
        if (!IsRecipe) return [];
        return Outputs.SelectMany(output => output.Groups)
            .Where(group => group.Source == 1 && ReferenceEquals(group.Definition, Definition)
                && (Definition.Rules.Count == 1 || group.Role.Trim() == Rule.Role.Trim())
                && !Definition.Rules.Any(other => other != Rule && other.Role.Trim() == group.Role.Trim()))
            .ToArray();
    }

    private static IReadOnlyList<string> CombinedScope(List<string> rule, List<string> group, CancellationToken token)
    {
        RecipeCodec.ValidateRule(new() { Role = "scope", Root = "manual", Include = rule });
        RecipeCodec.ValidateRule(new() { Role = "scope", Root = "manual", Include = group });
        return rule.Count == 0 ? group : group.Count == 0 ? rule : SourceScopeIntersection.Intersect(rule, group, token);
    }

    public async Task RemoveRuleAsync(Func<int, Task<bool>> confirm)
    {
        if (Busy || _disposed) return;
        if (!IsRecipe && Definition.Rules.Count <= 1) { Error = Label("LastRule"); return; }
        Busy = true;
        Error = "";
        StopPreview();
        try
        {
            var groups = GroupsLosingRule();
            if (groups.Length != 0)
            {
                if (!await confirm(groups.Length)) return;
                var scope = Split(Rule.Include);
                var previous = groups.Select(group => Split(group.Include)).ToArray();
                var token = _lifetime.Token;
                // Compute every intersection before changing any group. Failed or empty
                // intersections must never turn a partial scope into a whole directory.
                var merged = await Task.Run(() => previous.Select(patterns =>
                {
                    token.ThrowIfCancellationRequested();
                    return Lines(CombinedScope(scope, patterns, token));
                }).ToArray(), token);
                token.ThrowIfCancellationRequested();
                for (int index = 0; index < groups.Length; index++)
                {
                    var group = groups[index];
                    group.Include = merged[index];
                    group.Definition = null;
                    group.Role = "";
                    group.Source = 0;
                }
            }

            var old = Rule;
            if (Definition.Rules.Count > 1)
            {
                SelectRule(Definition.Rules.First(item => item != old));
                Definition.Rules.Remove(old);
            }
            else
            {
                old.PropertyChanged -= RuleChanged;
                foreach (var group in Outputs.SelectMany(output => output.Groups))
                    if (ReferenceEquals(group.Definition, Definition)) group.Definition = null;
                Definitions.Remove(Definition);
                TestRoot = "";
            }
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) { Error = I18n.Format("RecipeEditor_Invalid", error.Message); }
        finally { Busy = false; }
    }

    public void MakeCopy()
    {
        if (IsRecipe)
        {
            Name = I18n.Format("RecipeEditor_CopyName", Name);
            Id = NewId("recipe");
            Version = "1.0.0";
        }
        else
        {
            Definition.Name = I18n.Format("RecipeEditor_CopyName", Definition.Name);
            Definition.Id = NewId("location");
            Definition.Version = "1.0.0";
        }
        Error = "";
    }

    public void BumpVersion(bool definition)
    {
        string version = definition ? Definition.Version : Version;
        if (!System.Version.TryParse(version, out var current) || current.Build is < 0 or int.MaxValue || current.Revision >= 0)
        {
            Error = Label("InvalidVersion");
            return;
        }
        string next = $"{current.Major}.{current.Minor}.{current.Build + 1}";
        if (definition) Definition.Version = next;
        else Version = next;
        Error = "";
    }

    private RecipePackage Build()
    {
        if (!IsRecipe) return RecipeCodec.DefinitionPackage(Definition.Build());
        var used = Outputs.SelectMany(o => o.Groups).Where(g => g.Source == 1).Select(g => g.Definition).ToHashSet();
        if (used.Contains(null)) throw new InvalidDataException(Label("NoDefinition"));
        foreach (var group in Outputs.SelectMany(o => o.Groups).Where(g => g.Source == 1))
        {
            if (!group.Definition!.Rules.Any(rule => rule.Role.Trim() == group.Role.Trim()))
                throw new InvalidDataException(I18n.Format("RecipeEditor_MissingRole", group.Name, group.Role));
        }
        return new RecipePackage
        {
            Format = RecipeCodec.Format,
            Recipe = new Recipe
            {
                Name = Name.Trim(), Id = Id.Trim(), Version = Version.Trim(),
                Description = Description, Guidance = Guidance, Author = Author.Trim(),
                RequiredPlugins = Split(Plugins), Outputs = Outputs.Select(output => output.Build()).ToList()
            },
            Definitions = Definitions.Where(used.Contains).Select(definition => definition.Build()).ToList()
        };
    }

    public async Task<RecipeEntry?> SaveAsync()
    {
        if (Busy || _disposed) return null;
        Busy = true;
        Error = "";
        StopPreview();
        try
        {
            var package = Build();
            RecipeCodec.Validate(package);
            var saved = await RecipeLibrary.AddAsync(package, _lifetime.Token);
            _original = null;
            return saved;
        }
        catch (OperationCanceledException) when (_disposed) { return null; }
        catch (InvalidDataException e) { Error = I18n.Format("RecipeEditor_Invalid", e.Message); }
        catch (Exception e) { Error = e.Message; }
        finally { Busy = false; }
        return null;
    }

    public async Task InferAsync(string folder)
    {
        if (Busy || _disposed) return;
        StopPreview();
        Error = "";
        Busy = true;
        try
        {
            var draft = await RecipeDiscoveryService.InferAsync(folder, Rule.Role.Trim(), Split(Rule.Include), _lifetime.Token);
            if (_disposed) return;
            Rule.Root = new EditableRecipeRule(draft).Root;
            Rule.Hint = draft.Hint;
            Rule.Path = draft.Path;
            Rule.Markers = Lines(draft.Markers);
            TestRoot = draft.Root == "manual" ? folder : "";
            Preview = Label("ReviewInferred");
        }
        finally { Busy = false; }
    }

    private void RuleChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(Rule.Root))
        {
            TestRoot = "";
            OnPropertyChanged(nameof(CanChooseRoot));
        }
        if (_live && args.PropertyName is not (nameof(Rule.Label) or nameof(Rule.NeedsHint)))
            _ = PreviewAsync(debounce: true);
    }

    public void StopPreview()
    {
        _live = false;
        _preview?.Cancel();
        _preview = null;
        IsTesting = false;
        Preview = Label("PreviewHelp");
    }

    public async Task PreviewAsync(bool debounce = false)
    {
        if (_disposed || Busy) return;
        _preview?.Cancel();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _preview = operation;
        _live = true;
        IsTesting = true;
        Preview = Label("Testing");
        try
        {
            if (debounce) await Task.Delay(350, operation.Token);
            var test = Definition.Build() with { Rules = [Rule.Build()] };
            RecipeCodec.Validate(RecipeCodec.DefinitionPackage(test));
            if (test.Rules[0].Root == "manual" && TestRoot.Length == 0)
            {
                Preview = Label("PickFirst");
                return;
            }
            var result = await RecipeDiscoveryService.ResolveAsync(test, TestRoot, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            var matches = result.Candidates.SelectMany(c => c.BackupSets).SelectMany(set => set.Resources).ToArray();
            var lines = new List<string> { I18n.Format("RecipeEditor_Result", matches.Length) };
            var groupScope = IsRecipe && Rule.Role.Trim() == Group.Role.Trim() ? Split(Group.Include) : [];
            var roots = matches.Select(item => item.FixedRoot).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
            var scope = await Task.Run(() => CombinedScope(test.Rules[0].Include, groupScope, operation.Token), operation.Token);
            var examples = await Task.Run(() => SampleFiles(roots, scope, operation.Token), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (examples.Count > 0) lines.Add(Label("TestScope"));
            foreach (var item in matches.Take(24))
            {
                lines.Add(item.FixedRoot);
                lines.Add(scope.Count == 0 ? Label("AllFiles") : string.Join(", ", scope));
                if (item.RequiresExplicitConfirmation) lines.Add(Label("ReviewMatch"));
                lines.AddRange(item.Evidence.Select(e => e.Description));
                var overlaps = ConfigService.CurrentConfig.BackupConfigs
                    .Where(project => project.SourceFolders.Any(f => DiscoveryPathPolicy.Equals(f.Path, item.FixedRoot)))
                    .Select(project => project.Name).ToArray();
                if (overlaps.Length > 0) lines.Add(I18n.Format("Recipes_Overlap", string.Join(", ", overlaps)));
                if (examples.TryGetValue(item.FixedRoot, out var files)) lines.AddRange(files);
            }
            if (examples.Count > 0) lines.Add(Label("TestScopeLimit"));
            if (matches.Length > 24) lines.Add(Label("PreviewLimit"));
            lines.AddRange(result.Diagnostics.Take(12).Select(diagnostic => diagnostic.Message));
            Preview = Lines(lines);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (ReferenceEquals(_preview, operation)) Preview = I18n.Format("RecipeEditor_Invalid", e.Message);
        }
        finally
        {
            if (ReferenceEquals(_preview, operation))
            {
                IsTesting = false;
                _preview = null;
            }
        }
    }

    private static Dictionary<string, List<string>> SampleFiles(string[] roots, IReadOnlyList<string> scope, CancellationToken token)
    {
        var samples = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var matcher = scope.Count == 0 ? null : BackupSourceScopePatternSet.Compile(scope);
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) continue;
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            var files = new List<string>();
            int included = 0, excluded = 0;
            foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", options).Take(96))
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                var name = Path.GetFileName(path);
                if (matcher == null || matcher.IsMatch(name))
                {
                    if (++included <= 3) files.Add("+ " + name);
                }
                else if (++excluded <= 3) files.Add("− " + name);
                if (included >= 3 && excluded >= 3) break;
            }
            if (files.Count != 0) samples[root] = files;
        }
        return samples;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        StopPreview();
        Rule.PropertyChanged -= RuleChanged;
        Group.PropertyChanged -= GroupChanged;
        _lifetime.Dispose();
    }
}
