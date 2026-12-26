using FolderRewind.Models;
using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading.Tasks;
using Windows.UI;

namespace FolderRewind.Views.Settings;

internal static class AppearanceDialogs
{
    internal static async Task<SponsorThemeExport?> RequestExportAsync(SponsorAppearanceScheme scheme)
    {
        var name = new TextBox { Header = I18n.GetString("Appearance_Name"), MaxLength = 100, Text = scheme.Name };
        var author = new TextBox { Header = I18n.GetString("Appearance_Author"), MaxLength = 100, Text = scheme.Author };
        var description = new TextBox
        {
            Header = I18n.GetString("Appearance_Description"), Text = scheme.Description, MaxLength = 1000,
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MaxHeight = 120
        };
        var image = new CheckBox
        {
            Content = I18n.GetString("Appearance_IncludeImage"),
            IsEnabled = SponsorThemePackageService.HasImage(scheme.Appearance)
        };
        var title = new CheckBox { Content = I18n.GetString("Appearance_IncludeTitle") };
        var icon = new CheckBox { Content = I18n.GetString("Appearance_IncludeIcon") };
        var body = new StackPanel { Spacing = 8, Children = { name, author, description, image, title, icon } };
        var dialog = new ContentDialog
        {
            Title = I18n.GetString("Appearance_ExportTitle"), Content = body,
            PrimaryButtonText = I18n.GetString("Appearance_ExportAction"), CloseButtonText = I18n.GetString("Common_Cancel"),
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text)
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        if (await AppDialogService.Default.ShowCustomAsync(dialog) != ContentDialogResult.Primary) return null;
        return new(name.Text, author.Text, description.Text, image.IsChecked == true, title.IsChecked == true, icon.IsChecked == true);
    }

    internal static async Task<SponsorAccentPalette?> EditPaletteAsync(SponsorAccentPalette palette, Action<SponsorAccentPalette> preview, bool canApply)
    {
        var mode = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { I18n.GetString("Appearance_BaseColor"), I18n.GetString("Appearance_LightColor"), I18n.GetString("Appearance_DarkColor") },
            SelectedIndex = 0
        };
        var automatic = new CheckBox { Content = I18n.GetString("Appearance_AutomaticColor"), Visibility = Visibility.Collapsed };
        var picker = new ColorPicker
        {
            IsAlphaEnabled = false, IsColorChannelTextInputVisible = true, IsHexInputVisible = true,
            Color = SponsorAccentResources.Parse(palette.Base)
        };
        AutomationProperties.SetAutomationId(mode, "AppearanceColorMode");
        AutomationProperties.SetName(mode, I18n.GetString("Appearance_ColorTitle"));
        AutomationProperties.SetAutomationId(picker, "AppearanceColorPicker");
        var body = new StackPanel { Spacing = 8, Children = { mode, automatic, picker } };
        // The vertical picker plus RGB fields can exceed the available height at 125% scaling.
        var viewport = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var dialog = new ContentDialog
        {
            Title = I18n.GetString(canApply ? "Appearance_ColorTitle" : "Appearance_PreviewColor"), Content = viewport,
            PrimaryButtonText = canApply ? I18n.GetString("Appearance_Apply") : string.Empty,
            CloseButtonText = I18n.GetString("Common_Cancel")
        };

        dialog.Resources["ContentDialogMaxWidth"] = 700d;
        var root = MainWindowService.GetXamlRoot();
        void FitPicker()
        {
            var horizontal = root?.Size.Width >= 740;
            picker.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
            viewport.MaxHeight = Math.Max(120, (root?.Size.Height ?? 640) - 200);
        }
        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FitPicker();

        var updating = false;
        static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        void UpdatePicker()
        {
            updating = true;
            try
            {
                var pair = SponsorAccentResources.Resolve(palette);
                automatic.Visibility = mode.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
                automatic.IsChecked = mode.SelectedIndex switch { 1 => palette.Light == null, 2 => palette.Dark == null, _ => false };
                picker.IsEnabled = automatic.IsChecked != true;
                picker.Color = mode.SelectedIndex switch
                {
                    1 => pair.Light, 2 => pair.Dark, _ => SponsorAccentResources.Parse(palette.Base)
                };
            }
            finally { updating = false; }
        }

        mode.SelectionChanged += (_, _) => UpdatePicker();
        automatic.Click += (_, _) =>
        {
            var value = automatic.IsChecked == true ? null : Hex(picker.Color);
            palette = mode.SelectedIndex == 1 ? palette with { Light = value } : palette with { Dark = value };
            UpdatePicker();
            preview(palette);
        };
        picker.ColorChanged += (_, args) =>
        {
            if (updating || !picker.IsEnabled) return;
            var hex = Hex(args.NewColor);
            palette = mode.SelectedIndex switch
            {
                1 => palette with { Light = hex },
                2 => palette with { Dark = hex },
                _ => palette with { Base = hex }
            };
            preview(palette);
        };
        FitPicker();
        if (root != null) root.Changed += OnRootChanged;
        try
        {
            preview(palette);
            return await AppDialogService.Default.ShowCustomAsync(dialog) == ContentDialogResult.Primary ? palette : null;
        }
        finally
        {
            if (root != null) root.Changed -= OnRootChanged;
        }
    }
}
