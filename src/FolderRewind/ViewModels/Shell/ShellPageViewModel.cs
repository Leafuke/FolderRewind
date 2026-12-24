using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.IO;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FolderRewind.ViewModels
{
    public sealed class ShellPageViewModel : ViewModelBase, IDisposable
    {
        private bool _disposed;
        private string? _sponsorBackgroundImagePath;
        private bool _isSponsorBackgroundVisible;
        private SponsorBackgroundImageState _backgroundImageState;
        private int _backgroundLoadVersion;

        public string TitleText => GetTitleText();

        public FolderRewind.Models.GlobalSettings? Settings => ConfigService.CurrentConfig?.GlobalSettings;

        public void PersistPaneState(bool isOpen)
        {
            if (Settings is not { } settings || settings.IsNavPaneOpen == isOpen) return;
            var previous = settings.IsNavPaneOpen;
            TaskObserver.Observe(ConfigEditTransaction.ApplyAsync(() => settings.IsNavPaneOpen = isOpen,
                () => { if (settings.IsNavPaneOpen == isOpen) settings.IsNavPaneOpen = previous; },
                () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed")), nameof(ShellPageViewModel));
        }

        public string TitleIconGlyph => GetTitleIconGlyph();

        public bool IsSponsorBackgroundVisible => _isSponsorBackgroundVisible;

        private static Models.SponsorAppearanceSnapshot Appearance => SponsorAppearancePreviewService.Visible;

        private readonly ResourceDictionary _gradients = new()
        {
            Source = new Uri("ms-appx:///Styles/SponsorThemeResources.xaml")
        };

        public Brush? SponsorGradient
        {
            get
            {
                var value = Appearance;
                if (!SponsorAppearancePolicy.ShowGradient(value.ThemeId, value.BackgroundKind, value.BackgroundEnabled,
                    SponsorService.IsUnlocked || SponsorAppearancePreviewService.Preview != null, AccessibilityThemeService.IsHighContrast))
                    return null;
                var variant = IsDarkTheme() ? "Dark" : "Light";
                var key = $"Sponsor{char.ToUpperInvariant(value.ThemeId[0])}{value.ThemeId[1..]}BackgroundBrush";
                return _gradients.ThemeDictionaries[variant] is ResourceDictionary resources
                    && resources.TryGetValue(key, out var brush) ? brush as Brush : null;
            }
        }

        public bool IsAnySponsorBackgroundVisible => IsSponsorBackgroundVisible || SponsorGradient != null;

        public string? SponsorBackgroundImagePath => _sponsorBackgroundImagePath;
        public int SponsorBackgroundRevision => _backgroundLoadVersion;

        public int SponsorBackgroundStretchIndex => Appearance.BackgroundStretchIndex;

        public double SponsorBackgroundOpacity => Math.Clamp(
            Appearance.BackgroundOpacity,
            0,
            1);

        public double SponsorBackgroundOverlayOpacity => Math.Clamp(
            Appearance.BackgroundOverlayOpacity,
            0,
            1);

        public Color SponsorBackgroundOverlayColor => IsDarkTheme() ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;

        public ShellPageViewModel()
        {
            ConfigService.Saved += OnStateChanged;
            SponsorService.StateChanged += OnStateChanged;
            ThemeService.ThemeChanged += OnThemeChanged;
        }

        public async Task RefreshVisualsAsync(bool forceBackgroundImageReload = false)
        {
            if (_disposed)
            {
                return;
            }

            OnPropertyChanged(nameof(TitleText));
            OnPropertyChanged(nameof(TitleIconGlyph));
            OnPropertyChanged(nameof(SponsorBackgroundStretchIndex));
            OnPropertyChanged(nameof(SponsorBackgroundOpacity));
            OnPropertyChanged(nameof(SponsorBackgroundOverlayColor));
            OnPropertyChanged(nameof(SponsorBackgroundOverlayOpacity));
            OnPropertyChanged(nameof(SponsorGradient));
            OnPropertyChanged(nameof(IsAnySponsorBackgroundVisible));

            await RefreshBackgroundImageAsync(forceBackgroundImageReload);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _backgroundLoadVersion++;
            ConfigService.Saved -= OnStateChanged;
            SponsorService.StateChanged -= OnStateChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
        }

        private void OnThemeChanged(Microsoft.UI.Xaml.ElementTheme theme)
        {
            TaskObserver.Observe(RefreshVisualsAsync(), nameof(ShellPageViewModel));
        }

        private void OnStateChanged()
        {
            CoreFeatureValidationService.TryScheduleInitialValidation();
            EnqueueOnUiThread(() => TaskObserver.Observe(RefreshVisualsAsync(), nameof(ShellPageViewModel)));
        }

        private static string GetTitleText() => string.IsNullOrWhiteSpace(Appearance.TitleText)
            ? I18n.GetString("App_WindowTitle") : Appearance.TitleText.Trim();

        private static string GetTitleIconGlyph() => string.IsNullOrWhiteSpace(Appearance.TitleIconGlyph)
            ? IconCatalog.DefaultConfigIconGlyph : Appearance.TitleIconGlyph;

        private async Task RefreshBackgroundImageAsync(bool forceReload)
        {
            if (_disposed)
            {
                return;
            }

            var requestVersion = ++_backgroundLoadVersion;
            var currentState = GetSponsorBackgroundImageState();
            if (!currentState.ShouldDisplay || currentState.Path != _sponsorBackgroundImagePath)
                SetSponsorBackgroundImage(null, isVisible: false);
            var exists = currentState.ShouldDisplay && await Task.Run(() => File.Exists(currentState.Path));
            if (!SponsorBackgroundImageCachePolicy.IsCurrentLoad(requestVersion, _backgroundLoadVersion, _disposed)) return;
            currentState = currentState with { FileExists = exists };
            if (SponsorBackgroundImageCachePolicy.ShouldClear(currentState))
            {
                _backgroundImageState = currentState;
                _backgroundLoadVersion++;
                SetSponsorBackgroundImage(null, isVisible: false);
                return;
            }

            var shouldReload = SponsorBackgroundImageCachePolicy.ShouldReload(
                _backgroundImageState,
                currentState,
                _sponsorBackgroundImagePath != null,
                forceReload);
            if (!shouldReload)
            {
                return;
            }

            _backgroundImageState = currentState;

            try
            {
                var imagePath = currentState.Path;
                if (!SponsorBackgroundImageCachePolicy.IsCurrentLoad(
                        requestVersion,
                        _backgroundLoadVersion,
                        _disposed))
                {
                    return;
                }

                SetSponsorBackgroundImage(imagePath, isVisible: true);
                OnPropertyChanged(nameof(SponsorBackgroundRevision));
            }
            catch (Exception ex)
            {
                if (!SponsorBackgroundImageCachePolicy.IsCurrentLoad(
                        requestVersion,
                        _backgroundLoadVersion,
                        _disposed))
                {
                    return;
                }

                LogService.LogWarning(
                    I18n.Format("Sponsor_Log_BackgroundLoadFailed", ex.Message),
                    nameof(ShellPageViewModel));

                // 如果没有旧图，失败后保持隐藏；如果已有旧图，则继续显示旧图，
                // 避免一次加载失败让整个 Shell 突然变空。
                if (_sponsorBackgroundImagePath == null)
                {
                    SetSponsorBackgroundImage(null, isVisible: false);
                }
            }
        }

        private static SponsorBackgroundImageState GetSponsorBackgroundImageState()
        {
            var value = Appearance;
            var canDisplay = SponsorService.IsUnlocked || SponsorAppearancePreviewService.Preview != null;
            return new SponsorBackgroundImageState(value.BackgroundImagePath,
                value.BackgroundEnabled && value.BackgroundKind == Models.SponsorBackgroundKind.Image
                    && !AccessibilityThemeService.IsHighContrast,
                canDisplay, !string.IsNullOrWhiteSpace(value.BackgroundImagePath));
        }

        private void SetSponsorBackgroundImage(string? imagePath, bool isVisible)
        {
            var imageChanged = _sponsorBackgroundImagePath != imagePath;
            var visibilityChanged = _isSponsorBackgroundVisible != isVisible;

            _sponsorBackgroundImagePath = imagePath;
            _isSponsorBackgroundVisible = isVisible;

            if (imageChanged)
            {
                OnPropertyChanged(nameof(SponsorBackgroundImagePath));
            }

            if (visibilityChanged)
            {
                OnPropertyChanged(nameof(IsSponsorBackgroundVisible));
                OnPropertyChanged(nameof(IsAnySponsorBackgroundVisible));
            }
        }

        private static bool IsDarkTheme()
        {
            var theme = ThemeService.GetCurrentTheme();
            if (theme == Microsoft.UI.Xaml.ElementTheme.Dark)
            {
                return true;
            }

            if (theme == Microsoft.UI.Xaml.ElementTheme.Light)
            {
                return false;
            }

            try
            {
                var systemBackground = new UISettings().GetColorValue(UIColorType.Background);
                var luminance = (0.2126 * systemBackground.R) + (0.7152 * systemBackground.G) + (0.0722 * systemBackground.B);
                return luminance < 128;
            }
            catch
            {
                return false;
            }
        }
    }
}
