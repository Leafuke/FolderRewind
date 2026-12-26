using FolderRewind.Models;
using FolderRewind.Recipes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Discovery;

internal sealed class RecipeDiscoveryProvider : IGameDiscoveryProvider
{
    public DiscoveryProviderDescriptor Descriptor { get; } = new()
    {
        Id = RecipeDiscoveryService.ProviderId,
        DisplayName = I18n.GetString("Discovery_Rules_Title"),
        Priority = 20
    };

    public async Task<DiscoveryProviderResult> DiscoverAsync(DiscoveryRequest request,
        IProgress<DiscoveryProgress>? progress, CancellationToken cancellationToken)
    {
        // Background scans read only enabled local packages and the approved, cached official generation.
        var official = await UiDispatcherService.RunOnUiAsync(() => ConfigService.CurrentConfig.Recipes.OfficialDefinitionsEnabled);
        var definitions = new List<DiscoveryDefinition>();
        definitions.AddRange(await UiDispatcherService.RunOnUiAsync(() => RecipeLibrary.EnabledDefinitionsAsync(cancellationToken)));
        if (official)
            definitions.AddRange(await OfficialRecipeCatalog.ReadDefinitionsAsync(cancellationToken));
        if (request.Mode == DiscoveryRequestMode.PresetTargeted)
            definitions.RemoveAll(def => !request.Definitions.Any(target =>
                string.Equals(target.ProviderId, Descriptor.Id, StringComparison.OrdinalIgnoreCase)
                && target.DefinitionId == def.Id));
        return await RecipeDiscoveryService.ScanAsync(definitions, request, preview: false, cancellationToken)
            .ConfigureAwait(false);
    }
}

public static class RecipeDiscoveryService
{
    public const string ProviderId = "recipe";

    public static Task<GameDiscoveryResult> ResolveAsync(DiscoveryDefinition definition, string? manualRoot,
        CancellationToken token) => ResolveAsync([definition], string.IsNullOrWhiteSpace(manualRoot) ? [] : [manualRoot], token);

    public static async Task<GameDiscoveryResult> ResolveAsync(IReadOnlyList<DiscoveryDefinition> definitions,
        IReadOnlyList<string> userRoots, CancellationToken token)
    {
        var request = await UiDispatcherService.RunOnUiAsync(() => LocalRequest(userRoots));
        var result = await ScanAsync(definitions, request, preview: true, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new GameDiscoveryResult { Candidates = DiscoveryCandidateMerger.Merge([result], token), Diagnostics = result.Diagnostics };
    }

    public static Task<DiscoveryRule> InferAsync(string folderPath, string role,
        IReadOnlyList<string> includePatterns, CancellationToken token) =>
        Task.Run(() => DiscoveryRuleEngine.Infer(folderPath, role, includePatterns, KnownRoots(), token), token);

    internal static DiscoveryRequest LocalRequest(IReadOnlyList<string>? userRoots = null)
    {
        var roots = ConfigService.CurrentConfig.GlobalSettings.GameDiscovery.LibraryRoots;
        return new DiscoveryRequest
        {
            UserRoots = userRoots?.ToArray() ?? [],
            StoreRoots = roots.Where(root => root.IsEnabled && !root.IsAutoDetected)
                .GroupBy(root => root.Store)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(root => root.Path).ToList()),
            DisabledAutoRoots = roots.Where(root => root.IsAutoDetected && !root.IsEnabled).Select(root => root.Path).ToList()
        };
    }

    internal static Task<DiscoveryProviderResult> ScanAsync(IReadOnlyList<DiscoveryDefinition> definitions,
        DiscoveryRequest request, bool preview, CancellationToken token) =>
        Task.Run(() => Scan(definitions, request, preview, token), token);

    private static DiscoveryProviderResult Scan(IReadOnlyList<DiscoveryDefinition> definitions, DiscoveryRequest request,
        bool preview, CancellationToken token)
    {
        var diagnostics = new List<DiscoveryDiagnostic>();
        var selected = new List<DiscoveryDefinition>();
        foreach (var group in definitions.GroupBy(definition => definition.Id))
        {
            token.ThrowIfCancellationRequested();
            if (group.Skip(1).Any() && group.Select(RecipeCodec.DefinitionDigest).Distinct().Skip(1).Any())
            {
                diagnostics.Add(Diagnostic("Collision", group.Key, group.Key));
                continue;
            }
            selected.Add(group.First());
        }

        var known = KnownRoots();
        var byLocation = new Dictionary<(string Root, string Hint), IReadOnlyList<RuleLocation>>();
        IReadOnlyList<DetectedGameInstallation>? installations = null;
        IReadOnlyList<RuleLocation> Locate(DiscoveryRule rule)
        {
            if (byLocation.TryGetValue((rule.Root, rule.Hint), out var cached)) return cached;
            IEnumerable<RuleLocation> locations;
            if (preview && request.UserRoots.Count == 1 && rule.Root is "process" or "installation")
            {
                // A user can locate an offline game explicitly. Still run the entire rule including
                // markers and Include, and never represent this match as a verified installation.
                var selectedRoot = request.UserRoots[0];
                locations = [new RuleLocation(selectedRoot,
                    Key("manual", Path.TrimEndingDirectorySeparator(selectedRoot).ToUpperInvariant()), ManualOverride: true)];
            }
            else if (rule.Root == "installation")
            {
                if (installations is null)
                {
                    var result = new LauncherInstallationDiscoveryService().Scan(
                        request.StoreRoots, request.DisabledAutoRoots, token);
                    diagnostics.AddRange(result.Diagnostics);
                    installations = result.Installations;
                }

                locations = installations.Where(item =>
                    string.Equals(item.StoreGameId, rule.Hint, StringComparison.OrdinalIgnoreCase)
                    || string.Equals($"{item.Store}.{item.StoreGameId}", rule.Hint, StringComparison.OrdinalIgnoreCase))
                    .Select(item =>
                    {
                        var id = Key(item.Store.ToString(), item.StoreGameId, item.BasePath.ToUpperInvariant());
                        return new RuleLocation(item.BasePath, id, id);
                    });
            }
            else if (rule.Root == "process")
            {
                var paths = ProcessPathService.GetRunningProcessDirectories(rule.Hint, out var failed);
                if (failed) diagnostics.Add(Diagnostic("Inaccessible", "", rule.Hint));
                locations = paths.Select(path => new RuleLocation(path, Key("process", path.ToUpperInvariant())));
            }
            else if (rule.Root == "manual")
                locations = request.UserRoots.Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(path => new RuleLocation(path, Key("manual", Path.TrimEndingDirectorySeparator(path).ToUpperInvariant())));
            else if (known.TryGetValue(rule.Root, out var path) && !string.IsNullOrWhiteSpace(path))
                locations = [new RuleLocation(path, "profile")];
            else locations = [];
            return byLocation[(rule.Root, rule.Hint)] = locations.ToArray();
        }

        var scan = DiscoveryRuleEngine.Resolve(selected, Locate, token);
        foreach (var issue in scan.Diagnostics)
        {
            token.ThrowIfCancellationRequested();
            // Missing games are normal during full machine discovery. Report misses in targeted previews.
            if (!preview && issue.Issue is RuleIssue.NoRoot or RuleIssue.NotFound) continue;
            diagnostics.Add(Diagnostic(issue.Issue.ToString(), issue.DefinitionId,
                $"{issue.DefinitionId} · {issue.Role} ({issue.Root})", issue.Path));
        }

        var candidates = new List<DiscoveredGameCandidate>();
        foreach (var matches in scan.Hits.GroupBy(hit => hit.Definition.Id))
        {
            token.ThrowIfCancellationRequested();
            var definition = matches.First().Definition;
            var game = new GameDefinition
            {
                ProviderId = ProviderId, DefinitionId = definition.Id, DisplayName = definition.Name
            };
            var sets = new List<BackupSetCandidate>();
            foreach (var instance in matches.GroupBy(hit => hit.Location.InstanceId))
            {
                var resources = instance.Select(CreateResource)
                    .DistinctBy(resource => resource.ResourceId).ToList();
                sets.Add(new BackupSetCandidate
                {
                    Identity = new() { ProviderId = ProviderId, DefinitionId = definition.Id, SetId = instance.Key },
                    StableKey = Key(ProviderId, definition.Id, instance.Key),
                    OriginalDefinition = game,
                    DiscoveryRevision = definition.Version,
                    DisplayName = definition.Name,
                    Resources = resources
                });
            }
            candidates.Add(new() { StableKey = $"{ProviderId}:{definition.Id}", Definition = game, BackupSets = sets });
        }
        return new()
        {
            ProviderId = ProviderId,
            Candidates = candidates,
            Diagnostics = diagnostics,
            Statistics = new() { DefinitionsConsidered = selected.Count, ResourcesFound = scan.Hits.Count }
        };
    }

    private static BackupResourceCandidate CreateResource(RuleHit hit)
    {
        var rule = hit.Rule;
        var include = rule.Include.Count == 0 ? Array.Empty<string>()
            : BackupSourceScopePatternSet.NormalizeAndValidate(rule.Include).ToArray();
        return new BackupResourceCandidate
        {
            ResourceId = Key(hit.Definition.Id, rule.Role, hit.Location.InstanceId, hit.Path.ToUpperInvariant(),
                string.Join('|', include.OrderBy(pattern => pattern, StringComparer.OrdinalIgnoreCase))),
            InstanceId = hit.Location.InstanceId, InstallationId = hit.Location.InstallationId,
            ProviderId = ProviderId, ProviderPriority = 20, Role = rule.Role,
            DisplayName = $"{hit.Definition.Name} · {rule.Role}",
            FixedRoot = hit.Path, FixedRootExists = true,
            Kind = include.Length == 0 ? BackupResourceKind.Directory : BackupResourceKind.FileSet,
            IncludePatterns = include,
            OriginalExpression = $"{rule.Root}/{rule.Path}",
            RequiresExplicitConfirmation = hit.RequiresReview,
            IsSelectedByDefault = !hit.RequiresReview,
            SafetyWarning = hit.RequiresReview ? I18n.GetString("Discovery_Rules_Review") : "",
            Evidence = [new DiscoveryEvidence
            {
                Kind = "recipe-rule", Source = ProviderId,
                Description = I18n.Format("Discovery_Rules_Evidence", rule.Root, rule.Path, string.Join(", ", rule.Markers)),
                Confidence = hit.RequiresReview || rule.Markers.Count == 0 ? DiscoveryConfidence.Medium : DiscoveryConfidence.High
            }]
        };
    }

    private static DiscoveryDiagnostic Diagnostic(string issue, string definitionId, string detail, string path = "") =>
        new()
        {
            Severity = issue is "NotFound" or "NoRoot" ? DiscoveryDiagnosticSeverity.Information : DiscoveryDiagnosticSeverity.Warning,
            Code = $"recipe-{issue.ToLowerInvariant()}",
            ProviderId = ProviderId, DefinitionId = definitionId, RootPath = path, Category = "recipe",
            Message = issue == "Truncated" ? I18n.GetString("GameDiscovery_Diagnostic_ResultLimit")
                : I18n.Format($"Discovery_Rules_{issue}", detail)
        };

    private static string Key(params string[] parts) => DiscoveryTrackingSettings.Key(parts).ToLowerInvariant();

    private static IReadOnlyDictionary<string, string> KnownRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new Dictionary<string, string>
        {
            ["documents"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["local"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["roaming"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["low"] = KnownFolder(new("A520A1A4-1780-4FF6-BD18-167343C5AF16"), Path.Combine(home, "AppData", "LocalLow")),
            ["savedGames"] = KnownFolder(new("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4"), Path.Combine(home, "Saved Games"))
        };
    }

    // These two known folders have no Environment.SpecialFolder value. Honor shell redirection.
    private static string KnownFolder(Guid id, string fallback)
    {
        const uint dontVerify = 0x4000;
        var status = SHGetKnownFolderPath(in id, dontVerify, IntPtr.Zero, out var path);
        try { return status == 0 ? Marshal.PtrToStringUni(path) ?? fallback : fallback; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);
}
