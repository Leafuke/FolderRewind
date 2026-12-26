using FolderRewind.Models;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FolderRewind.Services.Discovery;

public static class DiscoveryCandidateMerger
{
    public static IReadOnlyList<DiscoveredGameCandidate> Merge(
        IEnumerable<DiscoveryProviderResult> providerResults, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(providerResults);

        var merged = new List<DiscoveredGameCandidate>();
        foreach (var candidate in providerResults
                     .Where(result => result != null)
                     .SelectMany(result => result.Candidates ?? Array.Empty<DiscoveredGameCandidate>()))
        {
            token.ThrowIfCancellationRequested();
            var existing = merged.FirstOrDefault(item => IsSameGame(item, candidate));
            if (existing == null)
            {
                merged.Add(CloneCandidate(candidate));
                continue;
            }

            MergeInstallations(existing, candidate);
            MergeBackupSets(existing, candidate);
        }

        CheckScopes(merged, token);

        return merged
            .OrderBy(candidate => candidate.Definition.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static bool IsSameGame(DiscoveredGameCandidate left, DiscoveredGameCandidate right)
    {
        if (string.Equals(left.StableKey, right.StableKey, StringComparison.Ordinal))
        {
            return true;
        }

        var leftIds = BuildExternalIdentitySet(left.Definition.ExternalIds);
        var rightIds = BuildExternalIdentitySet(right.Definition.ExternalIds);
        if (leftIds.Overlaps(rightIds))
        {
            return true;
        }

        if (!string.Equals(
                left.Definition.ProviderId,
                right.Definition.ProviderId,
                StringComparison.OrdinalIgnoreCase)
            && HasMergeEvidence(left)
            && HasMergeEvidence(right)
            && (left.Definition.Aliases.Any(alias =>
                NameEquals(alias, right.Definition.DisplayName))
            || right.Definition.Aliases.Any(alias =>
                NameEquals(alias, left.Definition.DisplayName))))
        {
            return true;
        }

        return false;
    }

    private static HashSet<string> BuildExternalIdentitySet(IReadOnlyDictionary<string, string> ids)
    {
        return ids
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .SelectMany(pair => pair.Value
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(value => $"{pair.Key.Trim().ToLowerInvariant()}:{value.ToLowerInvariant()}"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool HasMergeEvidence(DiscoveredGameCandidate candidate) =>
        candidate.Installations.Any(installation => installation.Evidence.Any(evidence =>
            evidence.Confidence >= DiscoveryConfidence.Medium))
        || candidate.BackupSets.SelectMany(set => set.Resources).Any(resource =>
            resource.Confidence >= DiscoveryConfidence.Medium);

    private static bool NameEquals(string left, string right) =>
        string.Equals(NormalizeName(left), NormalizeName(right), StringComparison.Ordinal);

    private static string NormalizeName(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static DiscoveredGameCandidate CloneCandidate(DiscoveredGameCandidate source)
    {
        return new DiscoveredGameCandidate
        {
            StableKey = source.StableKey,
            Definition = source.Definition,
            Installations = source.Installations.Where(item => DiscoveryPathPolicy.IsValidOrReport(item.BasePath)).ToList(),
            BackupSets = source.BackupSets.Select(set => CloneBackupSet(set, source.Definition)).ToList()
        };
    }

    private static BackupSetCandidate CloneBackupSet(BackupSetCandidate source, GameDefinition definition)
    {
        return new BackupSetCandidate
        {
            StableKey = source.StableKey,
            OriginalDefinition = source.OriginalDefinition ?? definition,
            Identity = source.Identity,
            DisplayName = source.DisplayName,
            DiscoveryRevision = source.DiscoveryRevision,
            PluginDraftContext = source.PluginDraftContext,
            Resources = source.Resources.Where(HasValidResourcePath).ToList()
        };
    }

    private static void MergeInstallations(
        DiscoveredGameCandidate target,
        DiscoveredGameCandidate incoming)
    {
        foreach (var installation in incoming.Installations.Where(item => DiscoveryPathPolicy.IsValidOrReport(item.BasePath)))
        {
            if (target.Installations.Any(existing =>
                    string.Equals(existing.InstallationId, installation.InstallationId, StringComparison.OrdinalIgnoreCase)
                    || (existing.Store == installation.Store
                        && string.Equals(existing.StoreGameId, installation.StoreGameId, StringComparison.OrdinalIgnoreCase)
                        && PathEquals(existing.BasePath, installation.BasePath))))
            {
                continue;
            }

            target.Installations.Add(installation);
        }
    }

    private static void MergeBackupSets(
        DiscoveredGameCandidate target,
        DiscoveredGameCandidate incoming)
    {
        foreach (var backupSet in incoming.BackupSets)
        {
            var existing = target.BackupSets.FirstOrDefault(item =>
                item.Identity.HasSameStableIdentity(backupSet.Identity));
            if (existing == null)
            {
                target.BackupSets.Add(CloneBackupSet(backupSet, incoming.Definition));
                continue;
            }

            foreach (var resource in backupSet.Resources.Where(HasValidResourcePath))
            {
                if (!existing.Resources.Any(item =>
                        string.Equals(item.ResourceId, resource.ResourceId, StringComparison.OrdinalIgnoreCase)))
                {
                    existing.Resources.Add(resource);
                }
            }
        }
    }

    private static void CheckScopes(IEnumerable<DiscoveredGameCandidate> candidates, CancellationToken token)
    {
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roots = new Dictionary<string, List<(string Game, BackupResourceCandidate Resource)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in candidates)
        foreach (var resource in game.BackupSets.SelectMany(set => set.Resources))
        {
            token.ThrowIfCancellationRequested();
            if (resource.SupportState != BackupResourceSupportState.Supported || resource.Kind == BackupResourceKind.Registry
                || !DiscoveryPathPolicy.TryNormalizeAbsolutePath(resource.FixedRoot, out var path)) continue;
            if (!directories.TryGetValue(path, out var physical))
            {
                physical = resource.FixedRootExists && !path.StartsWith(@"\\", StringComparison.Ordinal)
                    ? WorkspaceSourceDirectory.TryRead(path)?.PhysicalPath ?? path : path;
                directories[path] = physical;
            }
            if (!roots.TryGetValue(physical, out var entries)) roots[physical] = entries = [];
            entries.Add((game.StableKey, resource));
        }

        foreach (var (path, entries) in roots)
        {
            token.ThrowIfCancellationRequested();
            var sorted = entries.OrderByDescending(item => item.Resource.IsSpecializedProvider)
                .ThenByDescending(item => item.Resource.ProviderPriority).ToArray();
            // Bound the cost of pairwise glob comparisons for a heavily shared directory.
            if (sorted.Length > 64)
            {
                foreach (var item in sorted.Skip(1)) Warn(sorted[0].Resource, item.Resource);
                for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
                    if (roots.TryGetValue(parent, out var parents))
                        foreach (var entry in parents) Warn(sorted[0].Resource, entry.Resource);
                continue;
            }
            for (var index = 0; index < sorted.Length; index++)
            {
                var (game, first) = sorted[index];
                if (first.IsSuppressed) continue;
                for (var otherIndex = index + 1; otherIndex < sorted.Length; otherIndex++)
                {
                    token.ThrowIfCancellationRequested();
                    var (otherGame, second) = sorted[otherIndex];
                    if (second.IsSuppressed || ReferenceEquals(first, second)) continue;
                    if (first.IsSpecializedProvider && !second.IsSpecializedProvider && game == otherGame
                        && !first.IsAuxiliary && !second.RequiresAccountConfirmation && second.AccountId.Length == 0
                        && ResourcesEquivalent(first, second))
                    {
                        second.SuppressedByProviderId = first.ProviderId;
                        second.SuppressionReason = string.Format(I18n.GetString("GameDiscovery_Suppression_EquivalentScope"), first.ResourceId);
                    }
                    else if (ScopesOverlap(first, second, token)) Warn(first, second);
                }
                for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
                    if (roots.TryGetValue(parent, out var parents))
                        foreach (var entry in parents.Where(item => !item.Resource.IsSuppressed)) Warn(first, entry.Resource);
            }
        }
    }

    private static void Warn(BackupResourceCandidate first, BackupResourceCandidate second)
    {
        if (first.ConflictWarning.Length == 0)
            first.ConflictWarning = string.Format(I18n.GetString("Discovery_Rules_Conflict"), second.DisplayName);
        if (second.ConflictWarning.Length == 0)
            second.ConflictWarning = string.Format(I18n.GetString("Discovery_Rules_Conflict"), first.DisplayName);
    }

    private static bool ResourcesEquivalent(BackupResourceCandidate left, BackupResourceCandidate right)
    {
        if (left.Kind == BackupResourceKind.Registry || right.Kind == BackupResourceKind.Registry)
        {
            return left.Kind == right.Kind
                   && string.Equals(left.OriginalExpression, right.OriginalExpression, StringComparison.OrdinalIgnoreCase);
        }

        if (!PathEquals(left.FixedRoot, right.FixedRoot))
        {
            return false;
        }

        return left.IncludePatterns.Count == right.IncludePatterns.Count
               && left.IncludePatterns.ToHashSet(StringComparer.OrdinalIgnoreCase)
                   .SetEquals(right.IncludePatterns);
    }

    private static bool ScopesOverlap(BackupResourceCandidate left, BackupResourceCandidate right, CancellationToken token)
    {
        if (left.IncludePatterns.Count == 0 || right.IncludePatterns.Count == 0
            || !PathEquals(left.FixedRoot, right.FixedRoot)
            || left.IncludePatterns.Intersect(right.IncludePatterns, StringComparer.OrdinalIgnoreCase).Any()
            || left.IncludePatterns.Concat(right.IncludePatterns).Any(pattern => pattern.Contains('['))) return true;
        try
        {
            var a = new MergePathLanguage();
            var b = new MergePathLanguage();
            foreach (var pattern in left.IncludePatterns) a.AddGlob("", pattern);
            foreach (var pattern in right.IncludePatterns) b.AddGlob("", pattern);
            return MergePathLanguage.Counterexample(a, b, false, token) != null;
        }
        catch (MergePathLanguage.LimitException) { return true; }
    }

    private static bool PathEquals(string left, string right) => DiscoveryPathPolicy.Equals(left, right);

    private static bool HasValidResourcePath(BackupResourceCandidate resource) =>
        resource.Kind == BackupResourceKind.Registry || DiscoveryPathPolicy.IsValidOrReport(resource.FixedRoot);
}
