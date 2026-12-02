using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class CloudRecoveryPage
{
    private async void OnAdopt(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAnalyzeRecovery) return;
        var navigation = _navigation;
        _refreshTimer.Stop();
        try
        {
            CloudSetupViewModel.AdoptionPreview? preview = null;
            await Run(async token => preview = await ViewModel.PreviewAdoptionAsync(token));
            if (!_active || navigation != _navigation || preview is null) return;
            CloudAdoptionSelection? selection;
            if (preview.ExistingRevision is { } revision)
            {
                if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudAdoption_Reconnect"),
                    I18n.Format("CloudAdoption_ReconnectPrompt", preview.ExistingName ?? ""), I18n.GetString("CloudAdoption_Reconnect"), XamlRoot)) return;
                selection = new("", "", [], "", "", false, revision);
            }
            else selection = await ChooseLocalBindingsAsync(preview);
            if (!_active || navigation != _navigation || selection is null) return;
            CloudAdoptionResult? result = null;
            await Run(async token => result = await ViewModel.AdoptAsync(preview, selection, token));
            if (_active && navigation == _navigation && result is { WorkflowId: { } workflow })
                NavigationService.NavigateTo("Migration", new MigrationWizardRequest(MigrationWizardMode.Continue, WorkflowId: workflow));
        }
        catch (Exception error)
        {
            if (_active && navigation == _navigation) ViewModel.Message = CloudCommandSecurity.Redact(error.Message);
        }
        finally { if (_active && navigation == _navigation) UpdateRefreshTimer(); }
    }

    private sealed record AdoptionSourceControls(CloudAdoptionOrigin Origin, CheckBox Selected, TextBox Path, ComboBox Tip);

    private async Task<CloudAdoptionSelection?> ChooseLocalBindingsAsync(CloudSetupViewModel.AdoptionPreview preview)
    {
        var history = preview.History;
        var pending = preview.Pending;
        var panel = new StackPanel { Spacing = 12, MinWidth = 340 };
        panel.Children.Add(new Expander { Header = I18n.GetString("CloudTask_Debug"),
            Content = new TextBlock { Text = I18n.Format("CloudAdoption_Id", history.Repository.ConfigId), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap } });
        panel.Children.Add(new TextBlock { Text = I18n.GetString("CloudAdoption_LocalRecovery"), TextWrapping = TextWrapping.Wrap });
        var name = new TextBox { Header = I18n.GetString("HomePage_ConfigNameHeader"), Text = pending?.ProjectName ?? history.Repository.DisplayName ?? "" };
        AutomationProperties.SetAutomationId(name, "CloudAdoptionProjectName");
        panel.Children.Add(name);
        var (parent, parentRow) = CreateFolderInput("CloudAdoption_Parent", "CloudAdoptionBackupParent", pending?.Parent);
        panel.Children.Add(parentRow);
        var actualRoot = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        AutomationProperties.SetAutomationId(actualRoot, "CloudAdoptionActualBackupRoot");
        void UpdateRoot()
        {
            try
            {
                actualRoot.Text = Path.IsPathFullyQualified(parent.Text)
                    ? I18n.GetString("Setup_ActualBackupRootCard.Header") + "\n" + ProjectBackupRootReservation.NormalizeRoot(parent.Text)
                    : "";
            }
            catch (ArgumentException) { actualRoot.Text = ""; }
        }
        parent.TextChanged += (_, _) => UpdateRoot();
        UpdateRoot();
        panel.Children.Add(actualRoot);
        var kinds = PluginService.GetAllSupportedConfigKinds(includeEncrypted: true);
        var kind = new ComboBox { Header = I18n.GetString("HomePage_ConfigKindHeader"), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = kinds.Select(item => item.DisplayName).ToArray() };
        AutomationProperties.SetAutomationId(kind, "CloudAdoptionKind");
        if (pending is not null)
            kind.SelectedIndex = Array.FindIndex(kinds.ToArray(), option => option.Kind.OwnerId == pending.KindOwner
                && option.Kind.KindId == pending.KindId && option.IsEncrypted == pending.IsEncrypted);
        panel.Children.Add(kind);
        panel.Children.Add(new TextBlock { Text = I18n.GetString("CloudAdoption_SourceHeader"), TextWrapping = TextWrapping.Wrap });
        var entries = new List<AdoptionSourceControls>();
        foreach (var origin in history.Sources)
        {
            var persisted = pending?.Sources.FirstOrDefault(source => Guid.Parse(source.SourceId) == origin.SourceId.Value);
            var entry = new StackPanel { Spacing = 4 };
            var sourceName = string.IsNullOrWhiteSpace(origin.Name) ? origin.SourceId.ToString() : origin.Name;
            var check = new CheckBox { Content = sourceName, IsEnabled = origin.Branches.Length > 0,
                IsChecked = persisted is not null && origin.Branches.Length > 0 };
            AutomationProperties.SetAutomationId(check, "CloudAdoptionSource_" + origin.SourceId);
            entry.Children.Add(check);
            if (origin.Branches.Length == 0)
            {
                entry.Children.Add(new TextBlock { Text = I18n.GetString("CloudAdoption_NoTip"), TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(entry);
                continue;
            }
            if (!string.IsNullOrWhiteSpace(origin.PathHint))
                entry.Children.Add(new TextBlock { Text = origin.PathHint, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            var branches = new ComboBox { Header = I18n.GetString("CloudAdoption_SourceTip"), HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = origin.Branches.Select(branch => branch.Name + " · " + branch.VersionId.ToString()[..8]).ToArray() };
            AutomationProperties.SetAutomationId(branches, "CloudAdoptionTip_" + origin.SourceId);
            branches.SelectedIndex = persisted is not null
                ? Array.FindIndex(origin.Branches.ToArray(), branch => branch.UpdateId.ToString() == persisted.BranchUpdateId)
                : origin.Branches.Length == 1 ? 0 : -1;
            var (path, pathRow) = CreateFolderInput("CloudAdoption_LocalPath", "CloudAdoptionLocalSource_" + origin.SourceId, persisted?.LocalPath);
            var inputs = new StackPanel { Spacing = 6, Visibility = check.IsChecked == true ? Visibility.Visible : Visibility.Collapsed };
            inputs.Children.Add(branches);
            inputs.Children.Add(pathRow);
            check.Checked += (_, _) => inputs.Visibility = Visibility.Visible;
            check.Unchecked += (_, _) => inputs.Visibility = Visibility.Collapsed;
            entry.Children.Add(inputs);
            panel.Children.Add(entry);
            entries.Add(new(origin, check, path, branches));
        }
        var issue = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        panel.Children.Add(issue);
        var dialog = new ContentDialog
        {
            Title = I18n.GetString("CloudAdoption_Title"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 474 },
            PrimaryButtonText = I18n.GetString("CloudAdoption_Confirm"),
            CloseButtonText = I18n.GetString("Common_Cancel")
        };
        AutomationProperties.SetAutomationId(dialog, "CloudAdoptionDialog");
        CloudAdoptionSelection? result = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var selected = entries.Where(entry => entry.Selected.IsChecked == true).ToArray();
            if (string.IsNullOrWhiteSpace(name.Text) || kind.SelectedIndex < 0 || !Path.IsPathFullyQualified(parent.Text)
                || selected.Length == 0 || selected.Any(entry => !Path.IsPathFullyQualified(entry.Path.Text) || entry.Tip.SelectedIndex < 0))
            {
                args.Cancel = true;
                issue.Message = I18n.GetString("CloudAdoption_InvalidSources");
                issue.IsOpen = true;
                issue.StartBringIntoView();
                return;
            }
            var option = kinds[kind.SelectedIndex];
            var sources = selected.Select(entry => new CloudAdoptionSource(entry.Origin.SourceId.ToString(),
                string.IsNullOrWhiteSpace(entry.Origin.Name) ? entry.Origin.SourceId.ToString() : entry.Origin.Name,
                entry.Path.Text, entry.Origin.Branches[entry.Tip.SelectedIndex].UpdateId.ToString())).ToImmutableArray();
            result = new(name.Text, parent.Text, sources, option.Kind.OwnerId, option.Kind.KindId, option.IsEncrypted);
        };
        return await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot) == ContentDialogResult.Primary ? result : null;
    }

    private static (TextBox Input, Grid Row) CreateFolderInput(string resource, string automationId, string? path)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var input = new TextBox { Header = I18n.GetString(resource), Text = path ?? "" };
        AutomationProperties.SetAutomationId(input, automationId);
        row.Children.Add(input);
        var pick = new Button { Content = I18n.GetString("Common_Browse.Content"), VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetAutomationId(pick, automationId + "Browse");
        Grid.SetColumn(pick, 1);
        row.Children.Add(pick);
        pick.Click += async (_, _) =>
        {
            var folder = await MainWindowService.PickFolderPathAsync("FolderRewind." + automationId, MainWindowService.SuggestedPickerLocation.ComputerFolder);
            if (!string.IsNullOrEmpty(folder)) input.Text = folder;
        };
        return (input, row);
    }
}
