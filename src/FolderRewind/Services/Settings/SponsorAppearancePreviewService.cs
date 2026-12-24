using FolderRewind.Models;
using System;

namespace FolderRewind.Services;

/// <summary>UI-thread display override. Config saves, license checks and scheme snapshots never see a preview.</summary>
internal static class SponsorAppearancePreviewService
{
    internal static SponsorAppearanceSnapshot? Preview { get; private set; }
    internal static event Action? Ended;
    private static readonly SponsorAppearanceSnapshot Standard = new();

    internal static SponsorAppearanceSnapshot Saved => SponsorService.IsUnlocked
        && ConfigService.CurrentConfig?.GlobalSettings is { } settings
        ? SponsorAppearanceService.Current(settings) : Standard;

    internal static SponsorAppearanceSnapshot Visible
    {
        get
        {
            var value = Preview ?? Saved;
            var effective = PersonalizationThemePolicy.Resolve(value.AccentColorIndex, value.BackgroundEnabled,
                Preview is not null || SponsorService.IsUnlocked, AccessibilityThemeService.IsHighContrast);
            if (effective.AccentIndex == value.AccentColorIndex && effective.BackgroundEnabled == value.BackgroundEnabled)
                return value;
            return value with { AccentColorIndex = effective.AccentIndex, BackgroundEnabled = effective.BackgroundEnabled };
        }
    }

    internal static void Show(SponsorAppearanceSnapshot value)
    {
        Preview = value;
        MainWindowService.ApplySponsorVisuals();
    }

    internal static void End()
    {
        // Invalidate a pending file picker/decoder even before its first visual is ready.
        var wasVisible = Preview is not null;
        Preview = null;
        Ended?.Invoke();
        if (wasVisible) MainWindowService.ApplySponsorVisuals();
    }
}
