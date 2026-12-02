using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Views;

internal static class CloudProjectSettingsDialogs
{
    internal static async Task<ProjectSettingsChoice[]> ChooseChangesAsync(ProjectSettingsReview review, XamlRoot root)
    {
        if (review.Differences.IsEmpty && review.UnboundSources == 0)
        {
            await AppDialogService.Default.ShowMessageAsync(I18n.GetString("CloudProjectSettings_Title"),
                I18n.GetString("CloudProjectSettings_NothingToApply"), root);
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
        return await AppDialogService.Default.ShowCustomAsync(dialog, root) == ContentDialogResult.Primary
            ? [.. values.Where(value => value.Check.IsChecked == true).Select(value => value.Choice)] : [];
    }

    internal static TextBlock SettingsText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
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
        if (!observation.IsCurrent) panel.Children.Add(SettingsText(I18n.GetString("CloudProjectSettings_RequireFresh")));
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
                details.Children.Add(SettingsText(ProjectSettingsReviewService.Label(row.Field) + "\n" + row.Value));
        };
        if (items.Length == 1) options.SelectedIndex = 0;
        return await AppDialogService.Default.ShowCustomAsync(dialog, root) == ContentDialogResult.Primary && options.SelectedIndex >= 0
            ? items[options.SelectedIndex] : null;
    }
}
