using System;
using FolderRewind.Models;
using Windows.Storage;

namespace FolderRewind.Services;

/// <summary>The presence of the local record, including a negative one, completes legacy migration.</summary>
internal readonly record struct SponsorEntitlementCache(bool Owned, long VerifiedTicks, long PendingSinceTicks)
{
    private const string Key = "SponsorEntitlement.v1";

    internal bool Pending => PendingSinceTicks > 0;
    // Only a confirmed negative Store result can end a pending purchase after this window.
    internal bool AwaitingSync => Pending && DateTime.UtcNow.Ticks - PendingSinceTicks < TimeSpan.FromMinutes(15).Ticks;

    internal static SponsorEntitlementCache Load(GlobalSettings settings)
    {
        try
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            if (values.TryGetValue(Key, out var stored))
            {
                if (stored is ApplicationDataCompositeValue data)
                {
                    ClearLegacy(settings);
                    return new(data["Owned"] is true, data["Verified"] is long ticks ? ticks : 0, data["PendingSince"] is long pending ? pending : 0);
                }
                return default;
            }

            var legacy = new SponsorEntitlementCache(settings.SponsorEntitlementCached,
                settings.SponsorEntitlementLastVerifiedUtc.Ticks, 0);
            if (legacy.Save()) ClearLegacy(settings);
            return legacy;
        }
        catch (Exception error)
        {
            LogService.LogWarning(error.Message, nameof(SponsorEntitlementCache));
            return default;
        }
    }

    private static void ClearLegacy(GlobalSettings settings)
    {
        settings.SponsorEntitlementCached = false;
        settings.SponsorEntitlementLastVerifiedUtc = default;
    }

    internal bool Save()
    {
        try
        {
            ApplicationData.Current.LocalSettings.Values[Key] = new ApplicationDataCompositeValue
            {
                ["Owned"] = Owned, ["Verified"] = VerifiedTicks, ["PendingSince"] = PendingSinceTicks
            };
            return true;
        }
        catch (Exception error)
        {
            LogService.LogWarning(error.Message, nameof(SponsorEntitlementCache));
            return false;
        }
    }
}
