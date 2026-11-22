using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class CloudProjectPage
{
    private async void OnConfigureProjectSettings(object sender, RoutedEventArgs e) => await ConfigureProjectSettingsAsync();
    private async void OnRetryProjectSettings(object sender, RoutedEventArgs e) => await Run(ViewModel.RetryProjectSettingsAsync);

    private async Task ConfigureProjectSettingsAsync()
    {
        var navigation = _navigation;
        try
        {
            var options = ViewModel.ReadProjectSettingsOptions();
            var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
            panel.Children.Add(SettingsText(I18n.GetString(options.Fields == ProjectSettingsFields.None ? "CloudProjectSettings_Off" : "CloudProjectSettings_On")));
            var fields = Enum.GetValues<ProjectSettingsFields>().Where(field => field != ProjectSettingsFields.None)
                .Select(field => (Field: field, Check: new CheckBox
                { Content = ProjectSettingsReviewService.Label(field), IsChecked = options.Fields.HasFlag(field), IsEnabled = options.TargetKey is not null }))
                .ToArray();
            foreach (var item in fields)
            {
                AutomationProperties.SetAutomationId(item.Check, "CloudProjectSettingsConsent_" + item.Field);
                panel.Children.Add(item.Check);
            }
            var display = new StackPanel { Spacing = 4 };
            panel.Children.Add(display);
            var dialog = new ContentDialog
            {
                Title = I18n.GetString("CloudProjectSettings_Title"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 460, HorizontalScrollMode = ScrollMode.Disabled },
                PrimaryButtonText = I18n.GetString("CloudProjectSettings_Consent"),
                SecondaryButtonText = I18n.GetString("CloudProjectSettings_Disable"),
                CloseButtonText = I18n.GetString("Common_Cancel")
            };
            ProjectSettingsFields selection = default;
            ProjectSettingsProjectionResult preview = new(null, default);
            void RefreshPreview()
            {
                selection = fields.Where(item => item.Check.IsChecked == true).Aggregate(ProjectSettingsFields.None, (set, item) => set | item.Field);
                preview = ProjectSettingsProjection.Read(options.Project, selection);
                display.Children.Clear();
                if (preview.Content is { } content)
                    foreach (var group in ProjectSettingsReviewService.Describe(content).GroupBy(row => row.Field))
                    {
                        display.Children.Add(SettingsText(ProjectSettingsReviewService.Label(group.Key)));
                        display.Children.Add(SettingsText(string.Join("\n", group.Select(row => row.Value))));
                    }
                if (preview.Skipped != ProjectSettingsFields.None) display.Children.Add(SettingsText(I18n.GetString("CloudProjectSettings_Skipped")));
                dialog.IsPrimaryButtonEnabled = options.TargetKey is not null && preview.Content is not null;
            }
            foreach (var item in fields) { item.Check.Checked += (_, _) => RefreshPreview(); item.Check.Unchecked += (_, _) => RefreshPreview(); }
            RefreshPreview();
            var result = await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot);
            if (!_active || navigation != _navigation) return;
            if (result == ContentDialogResult.Primary) ViewModel.SaveProjectSettings(options, selection, preview);
            else if (result == ContentDialogResult.Secondary) ViewModel.SaveProjectSettings(options, ProjectSettingsFields.None, new(null, default));
        }
        catch (Exception error) { if (_active && navigation == _navigation) ViewModel.ReportProjectSettingsFailure(error); }
    }

    private async void OnBrowseProjectSettings(object sender, RoutedEventArgs e)
    {
        var navigation = _navigation;
        try
        {
            ProjectSettingsCatalogObservation? observation = null;
            await Run(async token => observation = await ViewModel.BrowseProjectSettingsAsync(false, token));
            if (!_active || navigation != _navigation || observation is null) return;
            var selected = await CloudProjectSettingsDialogs.ChooseAsync(observation, XamlRoot);
            if (!_active || navigation != _navigation || selected is null) return;
            var review = ViewModel.ReviewProjectSettings(observation, selected.SnapshotId);
            var choices = await ChooseChangesAsync(review);
            if (_active && navigation == _navigation && choices.Length > 0)
                await Run(token => ViewModel.ApplyProjectSettingsAsync(review, choices, token));
        }
        catch (Exception error) { if (_active && navigation == _navigation) ViewModel.ReportProjectSettingsFailure(error); }
    }

    private async Task<ProjectSettingsChoice[]> ChooseChangesAsync(ProjectSettingsReview review)
    {
        if (review.Differences.IsEmpty && review.UnboundSources == 0)
        {
            await AppDialogService.Default.ShowMessageAsync(I18n.GetString("CloudProjectSettings_Title"),
                I18n.GetString("CloudProjectSettings_NothingToApply"), XamlRoot);
            return [];
        }
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        var values = new List<(ProjectSettingsChoice Choice, CheckBox Check)>();
        foreach (var item in review.Differences)
        {
            var check = new CheckBox { Content = item.DisplayName, IsEnabled = item.CanApply };
            AutomationProperties.SetAutomationId(check, "CloudProjectSettingsChange_" + item.Choice.Field + "_" + item.Choice.Source);
            values.Add((item.Choice, check));
            panel.Children.Add(check);
            panel.Children.Add(SettingsText(I18n.GetString("CloudProjectSettings_Current") + "\n" + item.LocalValue));
            panel.Children.Add(SettingsText(I18n.GetString("CloudProjectSettings_Proposed") + "\n" + item.CloudValue));
            if (!item.CanApply) panel.Children.Add(SettingsText(I18n.GetString("CloudProjectSettings_NotAvailable")));
        }
        if (review.UnboundSources > 0) panel.Children.Add(SettingsText(I18n.Format("CloudProjectSettings_UnboundSources", review.UnboundSources)));
        var dialog = new ContentDialog
        {
            Title = I18n.GetString("CloudProjectSettings_Review"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 470, HorizontalScrollMode = ScrollMode.Disabled },
            PrimaryButtonText = I18n.GetString("CloudProjectSettings_Apply"),
            CloseButtonText = I18n.GetString("Common_Cancel"),
            IsPrimaryButtonEnabled = false
        };
        void Update() => dialog.IsPrimaryButtonEnabled = values.Any(value => value.Check.IsChecked == true);
        foreach (var item in values) { item.Check.Checked += (_, _) => Update(); item.Check.Unchecked += (_, _) => Update(); }
        return await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot) == ContentDialogResult.Primary
            ? [.. values.Where(value => value.Check.IsChecked == true).Select(value => value.Choice)] : [];
    }

    internal static TextBlock SettingsText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
}

internal static class CloudProjectSettingsDialogs
{
    internal static async Task<ProjectSettingsSnapshot?> ChooseAsync(ProjectSettingsCatalogObservation observation, XamlRoot root, bool readOnly = false)
    {
        var title = I18n.GetString("CloudProjectSettings_Title");
        if (observation.Catalog.Candidates.IsEmpty)
        {
            await AppDialogService.Default.ShowMessageAsync(title,
                I18n.GetString(observation.IsCurrent ? "CloudProjectSettings_None" : "CloudProjectSettings_RequireFresh"), root);
            return null;
        }
        var items = observation.Catalog.Candidates;
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        if (!observation.IsCurrent) panel.Children.Add(CloudProjectPage.SettingsText(I18n.GetString("CloudProjectSettings_RequireFresh")));
        var options = new ComboBox { Header = I18n.GetString("CloudProjectSettings_SelectSnapshot"), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = items.Select(candidate => (candidate.Content.ProjectName is { } name ? name + " · " : "")
                + UserDisplayFormatter.LongDateTime(candidate.PublishedAtUtc.LocalDateTime) + " · " + candidate.SnapshotId[..8]).ToArray() };
        AutomationProperties.SetAutomationId(options, "CloudProjectSettingsCandidates");
        panel.Children.Add(options);
        var details = new StackPanel { Spacing = 6 };
        panel.Children.Add(details);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer { Content = panel, MaxHeight = 420, HorizontalScrollMode = ScrollMode.Disabled },
            PrimaryButtonText = readOnly ? "" : I18n.GetString("CloudProjectSettings_Review"),
            CloseButtonText = I18n.GetString("Common_Close"),
            IsPrimaryButtonEnabled = false
        };
        options.SelectionChanged += (_, _) =>
        {
            details.Children.Clear();
            dialog.IsPrimaryButtonEnabled = !readOnly && observation.IsCurrent && options.SelectedIndex >= 0;
            if (options.SelectedIndex < 0) return;
            foreach (var row in ProjectSettingsReviewService.Describe(items[options.SelectedIndex].Content))
                details.Children.Add(CloudProjectPage.SettingsText(ProjectSettingsReviewService.Label(row.Field) + "\n" + row.Value));
        };
        if (items.Length == 1) options.SelectedIndex = 0;
        return await AppDialogService.Default.ShowCustomAsync(dialog, root) == ContentDialogResult.Primary && options.SelectedIndex >= 0
            ? items[options.SelectedIndex] : null;
    }
}
