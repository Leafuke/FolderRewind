using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed partial class SettingsPageViewModel
{
    private int _previewThemeIndex = -1;
    private SponsorThemePreview? _importPreview;
    private int _previewGeneration;

    public bool CanPreviewAppearance => _active && !_isAppearanceOperationRunning && !_refreshingAppearanceSchemes;
    public bool CanChooseAccent => CanPreviewAppearance && !IsPreviewingAppearance;
    public bool IsPreviewingAppearance => _previewThemeIndex >= 0 || _importPreview != null;
    public bool CanApplyAppearancePreview => IsPreviewingAppearance && IsSponsorUnlocked && CanPreviewAppearance;
    public string ApplyPreviewText => I18n.GetString(_importPreview == null ? "Appearance_Apply" : "Appearance_ImportApply");

    public string AppearancePreviewText
    {
        get
        {
            if (!IsPreviewingAppearance) return "";
            var name = _importPreview?.Scheme.Name ?? BuiltinAppearanceThemeNames[_previewThemeIndex];
            var text = I18n.Format(IsSponsorUnlocked ? "Appearance_Preview" : "Appearance_PreviewLocked", name);
            if (_importPreview?.Scheme is not { } scheme) return text;
            var author = scheme.Author.Length > 0 ? I18n.Format("Appearance_PreviewAuthor", scheme.Author) : "";
            return string.Join(Environment.NewLine, new[] { text, author, scheme.Description }.Where(line => line.Length > 0));
        }
    }

    public void PreviewBuiltinTheme(int index)
    {
        if (!CanPreviewAppearance || index < 0 || index > SponsorAppearancePolicy.Themes.Count
            || index == BuiltinAppearanceThemeIndex) return;
        DiscardImport();
        _previewThemeIndex = index;
        var saved = SponsorAppearancePreviewService.Saved;
        SponsorAppearancePreviewService.Show(index == 0 ? SponsorAppearancePolicy.DefaultTheme(saved)
            : SponsorAppearancePolicy.ApplyTheme(saved, SponsorAppearancePolicy.Themes[index - 1].Id));
        RefreshAppearanceSchemeState();
    }

    public void CancelAppearancePreview() => SponsorAppearancePreviewService.End();

    private void OnPreviewEnded()
    {
        _previewGeneration++;
        if (!IsPreviewingAppearance) return;
        _previewThemeIndex = -1;
        DiscardImport();
        if (_active) RefreshAppearanceSchemeState();
    }

    private void DiscardImport()
    {
        if (_importPreview is not { } scheme) return;
        _importPreview = null;
        TaskObserver.Observe(SponsorThemePackageService.DiscardPreviewAsync(scheme), nameof(SponsorThemePackageService));
    }

    public Task ApplyAppearancePreviewAsync()
    {
        if (!CanApplyAppearancePreview) return Task.CompletedTask;
        var selected = _previewThemeIndex;
        var import = _importPreview;
        return RunAppearanceOperationAsync(async () =>
        {
            if (import != null) await SponsorThemePackageService.ImportAsync(import);
            else if (selected == 0) await SponsorAppearanceService.Controller.ApplyDefaultAsync();
            else await SponsorAppearanceService.Controller.ApplyThemeAsync(SponsorAppearancePolicy.Themes[selected - 1].Id);
            CancelAppearancePreview();
        }, previewOperation: true);
    }

    public Task PreviewPackageAsync() => RunAppearanceOperationAsync(async () =>
    {
        CancelAppearancePreview();
        var generation = _previewGeneration;
        var path = await MainWindowService.PickFilePathAsync("FolderRewind.Theme.Import", new[] { ".frtheme" },
            MainWindowService.SuggestedPickerLocation.DocumentsLibrary);
        if (path == null || !_active || generation != _previewGeneration) return;
        _importPreview = await SponsorThemePackageService.ReadPreviewAsync(path, SponsorAppearancePreviewService.Saved);
        if (!_active || generation != _previewGeneration)
        {
            DiscardImport();
            return;
        }
        SponsorAppearancePreviewService.Show(_importPreview.Scheme.Appearance);
    }, previewOperation: true);

    public Task ResetAppearanceAsync() => RunAppearanceOperationAsync(async () =>
    {
        if (await AppDialogService.Default.ConfirmAsync(I18n.GetString("Appearance_Reset"),
            I18n.GetString("Appearance_ResetConfirm"), I18n.GetString("Appearance_ResetAction"), isDestructive: true) && _active)
            await SponsorAppearanceService.ResetAsync();
    });

    internal Task ExportAppearanceAsync(Func<SponsorAppearanceScheme, Task<SponsorThemeExport?>> askOptions)
        => RunAppearanceOperationAsync(async () =>
        {
            var generation = _presentationGeneration;
            var current = SponsorAppearanceService.Current(Settings);
            var scheme = ActivePersonalAppearanceScheme ?? new SponsorAppearanceScheme
            {
                Name = SavedThemeIndex < 0 ? "" : BuiltinAppearanceThemeNames[SavedThemeIndex + 1]
            };
            var options = await askOptions(scheme with { Appearance = current });
            if (options == null || !_active || generation != _presentationGeneration) return;
            var path = await MainWindowService.PickSaveFilePathAsync("FolderRewind.Theme.Export",
                new Dictionary<string, IReadOnlyList<string>>
                {
                    [I18n.GetString("Appearance_FileType")] = new[] { ".frtheme" }
                }, "FolderRewind", MainWindowService.SuggestedPickerLocation.DocumentsLibrary);
            if (path == null || !_active || generation != _presentationGeneration) return;
            await SponsorThemePackageService.ExportAsync(path, current, options);
            NotificationService.ShowSuccess(I18n.GetString("Appearance_Exported"), I18n.GetString("Sponsor_Title"));
        });

    internal Task EditPaletteAsync(Func<SponsorAccentPalette, Action<SponsorAccentPalette>, bool, Task<SponsorAccentPalette?>> edit)
        => RunAppearanceOperationAsync(async () =>
        {
            if (IsPreviewingAppearance) return;
            var original = SponsorAppearancePreviewService.Saved;
            var generation = _previewGeneration;
            void Preview(SponsorAccentPalette palette)
            {
                if (_active && generation == _previewGeneration)
                    SponsorAppearancePreviewService.Show(original with
                    {
                        AccentColorIndex = SponsorAppearancePolicy.CustomAccentIndex, AccentPalette = palette
                    });
            }
            try
            {
                var result = await edit(original.AccentPalette ?? new("#0078D4"), Preview, IsSponsorUnlocked);
                if (result != null && _active && generation == _previewGeneration && IsSponsorUnlocked)
                    await SponsorAppearanceService.Controller.SetPaletteAsync(result);
            }
            finally { CancelAppearancePreview(); }
        }, previewOperation: true);
}
