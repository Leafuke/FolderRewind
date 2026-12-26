using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.Services.Discovery;

public static class DiscoverySetIdentityMatcher
{
    public static T? FindUnique<T>(
        DiscoverySetIdentity identity,
        IEnumerable<T>? candidates,
        Func<T, DiscoveryOrigin?> originSelector)
        where T : class
    {
        var matches = FindMatches(identity, candidates, originSelector);
        return matches.Count == 1 ? matches[0] : null;
    }

    internal static IReadOnlyList<T> FindMatches<T>(
        DiscoverySetIdentity identity, IEnumerable<T>? candidates,
        Func<T, DiscoveryOrigin?> originSelector)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(originSelector);
        var materialized = (candidates ?? Array.Empty<T>())
            .Where(candidate => originSelector(candidate)?.Identity != null)
            .ToList();
        var exact = materialized.Where(candidate =>
                originSelector(candidate)!.Identity.HasSameStableIdentity(identity))
            .ToList();
        if (exact.Count > 0) return exact;

        var externalKeys = identity.ExternalIdentityKeys();
        if (externalKeys.Count == 0)
        {
            return [];
        }
        var external = materialized.Where(candidate =>
                string.Equals(
                    originSelector(candidate)!.Identity.ProviderId,
                    identity.ProviderId,
                    StringComparison.OrdinalIgnoreCase)
                && originSelector(candidate)!.Identity.SetId == identity.SetId
                && originSelector(candidate)!.Identity.ExternalIdentityKeys().Overlaps(externalKeys))
            .ToList();
        return external;
    }
}
