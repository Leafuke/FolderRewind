using FolderRewind.Models;
using FolderRewind.Recipes;
using FolderRewind.Services;
using FolderRewind.Services.Discovery;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class RecipePage : Page
{
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _operation;
    private BackupSetCandidate? _target;
    private static string T(string id) => I18n.GetString("Recipes_" + id);
    private static string F(string id, params object[] args) => I18n.Format("Recipes_" + id, args);

    public RecipePage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Run(async token =>
        {
            switch (e.Parameter)
            {
                case BackupConfig project:
                    Reset("Extract");
                    Body.Children.Add(Label(T("ExtractHint")));
                    var row = Card(project.Name);
                    ActionButton(row, "Infer", ct => ExtractAsync(project, true, ct), true);
                    ActionButton(row, "Manual", ct => ExtractAsync(project, false, ct));
                    break;
                case BackupSetCandidate set:
                    _target = set;
                    await LibraryAsync(token);
                    break;
                case RecipeEntry entry:
                    await DetailsAsync(entry, token);
                    break;
                case "import":
                    await LibraryAsync(token);
                    await ImportAsync(token);
                    break;
                case "tracking":
                    Tracking();
                    break;
                case "instances":
                    Instances();
                    break;
                default:
                    await LibraryAsync(token);
                    break;
            }
        });
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _life.Cancel();
        base.OnNavigatedFrom(e);
    }

    private async void Run(Func<CancellationToken, Task> action)
    {
        if (_operation != null || _life.IsCancellationRequested) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _operation = request;
        Banner.IsOpen = false;
        Body.IsHitTestVisible = false;
        Activity.IsActive = true;
        CancelOperation.Visibility = Visibility.Visible;
        try { await action(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_life.IsCancellationRequested)
                Feedback(error switch
                {
                    System.Net.Http.HttpRequestException => T("CatalogUnavailable"),
                    TimeoutException => T("Timeout"),
                    InvalidDataException => F("Invalid", error.Message),
                    _ => error.Message
                }, InfoBarSeverity.Error);
        }
        finally
        {
            _operation = null;
            Body.IsHitTestVisible = true;
            Activity.IsActive = false;
            CancelOperation.Visibility = Visibility.Collapsed;
        }
    }

    private void Feedback(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        Banner.Severity = severity;
        Banner.Message = message;
        Banner.IsOpen = true;
    }

    private void Stop(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void LibraryClick(object sender, RoutedEventArgs e) => Run(LibraryAsync);
    private void OfficialClick(object sender, RoutedEventArgs e) => Run(OfficialAsync);
    private void TrackingClick(object sender, RoutedEventArgs e) => Run(_ => { Tracking(); return Task.CompletedTask; });
    private void InstancesClick(object sender, RoutedEventArgs e) => Run(_ => { Instances(); return Task.CompletedTask; });

    private static TextBlock Label(string text, bool heading = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
        Style = (Style)Application.Current.Resources[heading ? "BodyStrongTextBlockStyle" : "BodyTextBlockStyle"]
    };

    private void Reset(string title)
    {
        Body.Children.Clear();
        Scroller.ChangeView(null, 0, null, true);
        Body.Children.Add(new TextBlock { Text = T(title), Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
    }

    private StackPanel Card(string heading, string? description = null)
    {
        var panel = new StackPanel { Padding = new(16), Spacing = 8, CornerRadius = new(8) };
        panel.SetBinding(Panel.BackgroundProperty, new Microsoft.UI.Xaml.Data.Binding
        {
            Source = CardSurface, Path = new PropertyPath("Background")
        });
        panel.Children.Add(Label(heading, true));
        if (!string.IsNullOrWhiteSpace(description)) panel.Children.Add(Label(description));
        Body.Children.Add(panel);
        return panel;
    }

    private static StackPanel Row(Panel parent)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        parent.Children.Add(new ScrollViewer
        {
            Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        return row;
    }

    private Button ActionButton(Panel panel, string key, Func<CancellationToken, Task> run, bool primary = false)
    {
        var button = new Button { Content = T(key) };
        AutomationProperties.SetAutomationId(button, "Recipe" + key);
        if (primary) button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        button.Click += (_, _) => Run(run);
        panel.Children.Add(button);
        return button;
    }

    private static ComboBox Picker(Panel panel, string key, string[] keys, int selected, Action<int> change)
    {
        var box = new ComboBox
        {
            Header = T(key), ItemsSource = keys.Select(T).ToArray(), SelectedIndex = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 165
        };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) change(box.SelectedIndex); };
        panel.Children.Add(box);
        return box;
    }

    private static CheckBox Check(Panel panel, string text, bool value, Action<bool> change)
    {
        var check = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = value };
        AutomationProperties.SetName(check, text);
        check.Click += (_, _) => change(check.IsChecked == true);
        panel.Children.Add(check);
        return check;
    }

    private Task<bool> Confirm(string text, CancellationToken token) =>
        AppDialogService.Default.ConfirmAsync(T("Confirm"), text, I18n.GetString("Common_Confirm"), XamlRoot, true, token);

    private static Task EditAsync(RecipePackage package)
    {
        NavigationService.NavigateTo("RecipeEditor", package);
        return Task.CompletedTask;
    }

    private static async Task ExtractAsync(BackupConfig project, bool infer, CancellationToken token)
    {
        var package = await RecipePolicyMapper.FromProjectAsync(project, infer, token);
        token.ThrowIfCancellationRequested();
        await EditAsync(package);
    }

    private async Task LibraryAsync(CancellationToken token)
    {
        Reset("Mine");
        var row = Row(Body);
        ActionButton(row, "New", _ => EditAsync(RecipePolicyMapper.Empty()), true);
        ActionButton(row, "NewDefinition", _ => EditAsync(RecipePolicyMapper.Empty(true)));
        ActionButton(row, "Import", ImportAsync);
        if (_target != null)
        {
            var target = Card(_target.DisplayName, T("Matched"));
            ActionButton(Row(target), "AllRecipes", async ct => { _target = null; await LibraryAsync(ct); });
        }
        var count = 0;
        foreach (var entry in ConfigService.CurrentConfig.Recipes.Library.OrderBy(e => e.IsDefinition)
                     .ThenBy(e => e.Name).ThenByDescending(e => Version.TryParse(e.Version, out var v) ? v : null))
        {
            if (_target != null)
            {
                if (entry.IsDefinition) continue;
                var candidate = await RecipeLibrary.LoadAsync(entry.Digest, token);
                if (candidate.Recipe?.Outputs.SelectMany(o => o.Groups).Any(g => DiscoveryDefinitionMatchPolicy.Matches(
                    g.ProviderId, g.DefinitionId, _target.Identity.ProviderId, _target.Identity.DefinitionId)) != true) continue;
            }
            count++;
            var card = Card(EntryName(entry), entry.Code.Length > 0 ? entry.Code : entry.Id);
            var actions = Row(card);
            ActionButton(actions, "Details", ct => DetailsAsync(entry, ct), true);
            ActionButton(actions, "Remove", async ct =>
            {
                if (!await Confirm(T("RemoveHint"), ct)) return;
                await RecipeLibrary.EditAsync(s => s.Library.RemoveAll(x => x.Digest == entry.Digest), ct);
                await LibraryAsync(ct);
            });
        }
        if (count == 0) Body.Children.Add(Label(T("EmptyLibrary")));
        if (_target != null)
        {
            var cached = await OfficialRecipeCatalog.ReadCachedAsync(token);
            if (cached != null)
                foreach (var match in cached.Recipes.Where(i => i.Matches(_target.Identity.ProviderId, _target.Identity.DefinitionId)))
                    CatalogCard(match);
            ActionButton(Body, "SearchOfficial", OfficialAsync);
        }
    }

    private static string EntryName(RecipeEntry entry) =>
        $"{T(entry.IsDefinition ? "Definition" : "Plan")} · {entry.Name}  {entry.Version}" + (entry.Recommended ? " ★" : "");

    private async Task ImportAsync(CancellationToken token)
    {
        var path = await MainWindowService.PickFilePathAsync("FolderRewind.Recipes.Import", [".json"]);
        if (path == null) return;
        var data = await RecipeLibrary.ReadBytesAsync(path, token);
        RecipePackage package;
        try { package = await Task.Run(() => RecipeCodec.Read(data), token); }
        catch (InvalidDataException)
        {
            Feedback(T("InvalidImport"), InfoBarSeverity.Error);
            return;
        }
        var entry = await RecipeLibrary.AddAsync(package, token);
        await DetailsAsync(entry, token);
        Feedback(T("Imported"));
    }

    private async Task OfficialAsync(CancellationToken token)
    {
        Reset("Catalog");
        var search = new TextBox { Header = T("Search"), PlaceholderText = T("SearchHint") };
        Body.Children.Add(search);
        AutomationProperties.SetAutomationId(search, "RecipeSearch");
        ActionButton(Body, "Reload", OfficialAsync);
        var catalog = await OfficialRecipeCatalog.GetAsync(token);
        token.ThrowIfCancellationRequested();
        if (catalog.UsedCache) Feedback(T("Cached"), InfoBarSeverity.Warning);
        var cards = new List<(RecipeCatalogItem Item, StackPanel Card)>();
        foreach (var item in catalog.Recipes.Concat(catalog.Definitions))
        {
            if (_target != null && !item.Matches(_target.Identity.ProviderId, _target.Identity.DefinitionId)) continue;
            cards.Add((item, CatalogCard(item)));
        }
        var empty = Label(T("NoMatches"));
        Body.Children.Add(empty);
        void Filter()
        {
            var term = search.Text.Trim();
            var found = false;
            foreach (var (item, card) in cards)
            {
                var match = (item.Name + " " + item.ShareCode + " " + item.Id + " " + item.Description + " " + item.Author)
                    .Contains(term, StringComparison.OrdinalIgnoreCase);
                card.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                found |= match;
            }
            empty.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
    }

    private StackPanel CatalogCard(RecipeCatalogItem item)
    {
        var panel = Card($"{item.Name} · {item.Version}   [{item.ShareCode}]" + (item.IsRecommended ? " ★" : ""),
            string.Join(Environment.NewLine, new[] { item.Author, item.Description, string.Join(", ", item.RequiredPlugins) }
                .Where(x => x.Length > 0)));
        ActionButton(Row(panel), "Download", async ct =>
        {
            var data = await OfficialRecipeCatalog.DownloadAsync(item, ct);
            var entry = await RecipeLibrary.AddAsync(RecipeCodec.Read(data), ct, item);
            await DetailsAsync(entry, ct);
        });
        return panel;
    }

    private async Task DetailsAsync(RecipeEntry entry, CancellationToken token)
    {
        var package = await RecipeLibrary.LoadAsync(entry.Digest, token);
        token.ThrowIfCancellationRequested();
        Reset("Details");
        var card = Card(EntryName(entry), entry.Id + (entry.Code.Length > 0 ? " · " + entry.Code : ""));
        if (package.Recipe is { } recipe)
        {
            foreach (var line in new[] { recipe.Author, recipe.Description, recipe.Guidance, string.Join(", ", recipe.RequiredPlugins) })
                if (line.Length != 0) card.Children.Add(Label(line));
            foreach (var output in recipe.Outputs)
            {
                var panel = Card(output.Name, PolicyText(output));
                foreach (var group in output.Groups)
                    panel.Children.Add(Label($"{T(group.Required ? "Required" : "Optional")} · {group.Name} · {ProviderText(group)} {group.DefinitionId} {group.Role} {string.Join(", ", group.Include)}"));
            }
        }
        else
        {
            var def = package.Definitions.Single();
            foreach (var rule in def.Rules)
                card.Children.Add(Label($"{rule.Role} · {rule.Root} {rule.Hint} / {rule.Path} · {string.Join(", ", rule.Include)}"));
            ActionButton(card, entry.Enabled ? "Disable" : "Enable", async ct =>
            {
                if (!entry.Enabled && !await Confirm(T("EnableHint"), ct)) return;
                await RecipeLibrary.EditAsync(state =>
                {
                    foreach (var other in state.Library.Where(x => x.Id == entry.Id && x.IsDefinition).ToList())
                        state.Library[state.Library.IndexOf(other)] = other with { Enabled = !entry.Enabled && other.Digest == entry.Digest };
                }, ct);
                await LibraryAsync(ct);
            });
        }
        var row = Row(Body);
        if (!entry.IsDefinition)
            ActionButton(row, "Use", ct => BeginAsync(package, entry.Digest, null, ct), true);
        ActionButton(row, "Edit", _ => EditAsync(package));
        ActionButton(row, "Export", ct => ExportAsync(package, false, ct));
        ActionButton(row, "Submit", ct => ExportAsync(package, true, ct));
    }

    private static string ProviderText(RecipeGroup group) =>
        group.ProviderId is "manual" or "recipe" ? T("Provider_" + group.ProviderId) : group.ProviderId;

    private static string PolicyText(RecipeOutput output)
    {
        var policy = output.Policy;
        var info = new List<string> { T(output.Storage), T(output.Organization) };
        if (policy.Smart.HasValue) info.Add(T(policy.Smart.Value ? "Smart" : "Full"));
        if (policy.CompressionLevel.HasValue) info.Add(F("CompressionValue", policy.CompressionLevel));
        if (policy.KeepCount.HasValue) info.Add(F("KeepValue", policy.KeepCount));
        if (policy.IntervalMinutes.HasValue) info.Add(F("IntervalValue", policy.IntervalMinutes));
        if (policy.SkipUnchanged is true) info.Add(T("SkipUnchanged"));
        if (policy.Filters.Count != 0)
            info.Add(T(policy.Whitelist ? "Include" : "Exclude") + " " + string.Join(", ", policy.Filters.Select(f => f.Pattern)));
        return string.Join(" · ", info);
    }

    private async Task ExportAsync(RecipePackage package, bool submit, CancellationToken token)
    {
        var bytes = RecipeCodec.Write(package);
        var view = new StackPanel { Spacing = 10 };
        view.Children.Add(Label(T(submit ? "ContributionHint" : "Privacy")));
        view.Children.Add(new TextBox { Text = Encoding.UTF8.GetString(bytes), IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MaxHeight = 340, MinWidth = 320 });
        var dialog = new ContentDialog
        {
            Title = T("PublicPreview"), Content = view, PrimaryButtonText = T("SaveFile"),
            CloseButtonText = I18n.GetString("Common_Cancel"), XamlRoot = XamlRoot
        };
        if (await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot, token) != ContentDialogResult.Primary) return;
        var path = await MainWindowService.PickSaveFilePathAsync("FolderRewind.Recipes.Export",
            new Dictionary<string, IReadOnlyList<string>> { [T("Plan")] = [RecipeCodec.Extension] },
            package.Recipe?.Id ?? package.Definitions.Single().Id);
        if (path == null) return;
        await AtomicFileService.WriteAsync(path, (stream, ct) => stream.WriteAsync(bytes.AsMemory(), ct).AsTask(), token);
        Feedback(T("Exported"), InfoBarSeverity.Success);
        if (submit && await Confirm(T("IssueHint"), token))
            await Windows.System.Launcher.LaunchUriAsync(new Uri(OfficialRecipeCatalog.ContributionUrl));
    }
}
