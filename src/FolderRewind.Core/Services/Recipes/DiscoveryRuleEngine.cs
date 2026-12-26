using System.Diagnostics;
using System.IO.Enumeration;
using FolderRewind.Services;

namespace FolderRewind.Recipes;

/// <summary>Only the Host may supply absolute roots. The package supplies validated relative data.</summary>
public sealed record RuleLocation(string Directory, string InstanceId, string InstallationId = "", bool ManualOverride = false);

public sealed record RuleHit(DiscoveryDefinition Definition, DiscoveryRule Rule, RuleLocation Location,
    string Path, bool RequiresReview);

public enum RuleIssue { Invalid, NoRoot, NotFound, Unsafe, Inaccessible, Truncated }

public sealed record RuleDiagnostic(string DefinitionId, string Role, RuleIssue Issue, string Root, string Path);

public sealed record RuleScan(IReadOnlyList<RuleHit> Hits, IReadOnlyList<RuleDiagnostic> Diagnostics);

public static class DiscoveryRuleEngine
{
    public static RuleScan Resolve(IEnumerable<DiscoveryDefinition> definitions,
        Func<DiscoveryRule, IReadOnlyList<RuleLocation>> locate, CancellationToken token,
        int entryLimit = 25000, int hitLimit = 2000)
    {
        token.ThrowIfCancellationRequested();
        var hits = new List<RuleHit>();
        var diagnostics = new List<RuleDiagnostic>();
        var elapsed = Stopwatch.StartNew();
        var remaining = entryLimit;
        var truncated = false;
        foreach (var definition in definitions)
        {
            foreach (var rule in definition.Rules)
            {
                bool Next()
                {
                    token.ThrowIfCancellationRequested();
                    if (truncated) return false;
                    if (--remaining >= 0 && elapsed.Elapsed < TimeSpan.FromSeconds(10)) return true;
                    truncated = true;
                    return false;
                }

                void Report(RuleIssue issue, string path = "")
                {
                    if (diagnostics.Count < 512)
                        diagnostics.Add(new(definition.Id, rule.Role, issue, rule.Root, path));
                }

                if (!Next()) break;
                try { RecipeCodec.ValidateRule(rule); }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException)
                {
                    Report(RuleIssue.Invalid);
                    continue;
                }

                var locations = locate(rule);
                if (locations.Count == 0) Report(RuleIssue.NoRoot);
                var segments = rule.Path.Length == 0 ? [] : rule.Path.Split('/');
                foreach (var location in locations)
                {
                    if (!Next()) break;
                    var start = hits.Count;
                    var reported = diagnostics.Count;
                    var root = location.Directory;
                    if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)
                        || root.StartsWith(@"\\", StringComparison.Ordinal)
                        || root.StartsWith("//", StringComparison.Ordinal))
                    {
                        Report(RuleIssue.Unsafe, root);
                        continue;
                    }

                    void Walk(string directory, int depth)
                    {
                        if (!Next()) return;
                        try
                        {
                            var attributes = File.GetAttributes(directory);
                            if ((attributes & FileAttributes.Directory) == 0) return;
                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                Report(RuleIssue.Unsafe, directory);
                                return;
                            }
                            if (depth < segments.Length)
                            {
                                var part = segments[depth];
                                if (part != "*")
                                {
                                    Walk(Path.Combine(directory, part), depth + 1);
                                    return;
                                }
                                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                                {
                                    if (!Next()) return;
                                    if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                                        Walk(entry, depth + 1);
                                }
                                return;
                            }

                            if (rule.Markers.Count != 0)
                            {
                                var missing = rule.Markers.ToHashSet(StringComparer.OrdinalIgnoreCase);
                                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                                {
                                    if (!Next()) return;
                                    if ((File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                                        continue;
                                    var name = Path.GetFileName(entry);
                                    missing.RemoveWhere(marker => FileSystemName.MatchesSimpleExpression(marker, name, ignoreCase: true));
                                    if (missing.Count == 0) break;
                                }
                                if (missing.Count != 0) return;
                            }
                            var broad = BackupSourceRootSafetyPolicy.IsBroadRoot(directory)
                                || (depth == 0 && rule.Root is "low" or "savedGames");
                            if (broad && rule.Include.Count == 0)
                            {
                                Report(RuleIssue.Unsafe, directory);
                                return;
                            }

                            if (hits.Count >= hitLimit) { truncated = true; return; }
                            hits.Add(new(definition, rule, location, directory,
                                broad || location.ManualOverride || segments.Contains("*") || locations.Count > 1));
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                        {
                            // Most games will not be installed. A miss is not a permission failure.
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                            or ArgumentException or NotSupportedException or System.Security.SecurityException)
                        {
                            Report(RuleIssue.Inaccessible, directory);
                        }
                    }

                    try { Walk(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), 0); }
                    catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
                    {
                        Report(RuleIssue.Unsafe, root);
                    }
                    if (start == hits.Count && reported == diagnostics.Count && !truncated) Report(RuleIssue.NotFound, root);
                }
            }
            if (truncated) break;
        }

        token.ThrowIfCancellationRequested();
        if (truncated) diagnostics.Add(new("", "", RuleIssue.Truncated, "", ""));
        return new(hits, diagnostics);
    }

    /// <summary>Unknown roots stay manual. Do not guess a portable path using machine or account names.</summary>
    public static DiscoveryRule Infer(string directory, string role, IReadOnlyList<string> includePatterns,
        IReadOnlyDictionary<string, string> knownRoots, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException(nameof(directory));
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var rule = new DiscoveryRule
        {
            Root = "manual", Role = role, Include = includePatterns.Select(pattern => pattern.Replace('\\', '/')).ToList()
        };
        RecipeCodec.ValidateRule(rule);
        foreach (var marker in new[] { "level.dat", "profile.json", "settings.ini", "options.txt", "gameinfo.txt" })
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(Path.Combine(directory, marker)))
            {
                rule.Markers.Add(marker);
                break;
            }
        }
        foreach (var (name, path) in knownRoots.OrderByDescending(pair => pair.Value.Length))
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(path)) continue;
            var relative = Path.GetRelativePath(path, directory).Replace('\\', '/');
            if (relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal)
                || Path.IsPathRooted(relative)) continue;
            var segments = relative.Split('/');
            for (var index = 0; index < segments.Length; index++)
            {
                var value = segments[index];
                var parent = index > 0 ? segments[index - 1].ToLowerInvariant() : "";
                if (value.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)
                    || value.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                    || value.Contains('@') || Guid.TryParse(value, out _)
                    || value.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
                    || (value.Length >= 4 && value.All(char.IsAsciiDigit))
                    || (value.Length >= 12 && value.All(char.IsAsciiHexDigit))
                    || parent is "accounts" or "profiles" or "users" or "userdata" or "players" or "saves" or "minecraftworlds")
                    segments[index] = "*";
            }

            var inferred = rule with { Root = name, Path = string.Join('/', segments) };
            try { RecipeCodec.ValidateRule(inferred); return inferred; }
            catch (InvalidDataException) { return rule; }
        }
        return rule;
    }
}
