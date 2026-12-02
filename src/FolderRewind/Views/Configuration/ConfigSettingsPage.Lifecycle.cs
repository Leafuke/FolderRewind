using FolderRewind.Models;
using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Linq;
using System.Collections.Generic;
using CommunityToolkit.WinUI.Controls;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class ConfigSettingsPage
{
    private bool _allowNavigation;
    private bool _leaving;
    private ConfigSettingsNavigationParameter? _requestedSection;
    private void OnContinueProjectMigration(object sender, RoutedEventArgs e)
        => NavigationService.NavigateTo("Migration", new MigrationWizardRequest(MigrationWizardMode.Continue, ConfigId: Config.Id));
    private void OnApplyPerformance(object sender, RoutedEventArgs e) => ViewModel.ApplyPendingPerformance();
    private void OnUndoPerformance(object sender, RoutedEventArgs e) => ViewModel.UndoPerformance();
    private void OnManageProvider(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Settings", NavigationService.SettingsPluginsTarget);
    private sealed record SearchHit(SelectorBarItem Tab, string Label, FrameworkElement? Field, Expander[] Parents, int Rank)
    {
        public override string ToString() => Field is null ? Label : Label + " · " + Tab.Text;
    }
    private void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!_isDialogReady || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var query = sender.Text.Trim();
        var hits = new List<SearchHit>();
        if (query.Length > 0)
            foreach (var tab in ConfigSelectorBar.Items)
            {
                if (tab.Tag is not string group || !IsSettingsGroupVisible(group)) continue;
                var label = tab.Text;
                if (label.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                    hits.Add(new(tab, label, null, [], label.Equals(query, StringComparison.CurrentCultureIgnoreCase) ? 0 : 2));
                else if (I18n.GetString("SettingsProject_Search" + group).Split('|').Any(word => word.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
                    hits.Add(new(tab, label, null, [], 4));
                if (GetTabNameFromTag(group) is not { } name || FindName(name) is not ScrollViewer page) continue;
                if (ConfigSelectorBar.SelectedItem != tab) page.Visibility = Visibility.Collapsed;
                if (page.Content is FrameworkElement body) Collect(body, tab, []);
            }
        sender.ItemsSource = hits.OrderBy(h => h.Rank).ThenBy(h => h.Label).ToArray();
        SearchFeedback.Visibility = query.Length > 0 && hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchFeedback.Text = I18n.GetString("SettingsProject_SearchNoResults");

        void Collect(FrameworkElement element, SelectorBarItem tab, Expander[] parents)
        {
            if (element.Visibility != Visibility.Visible) return;
            var header = element switch { SettingsCard card => card.Header as string, Expander exp => exp.Header as string, _ => null };
            if (header?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true)
                hits.Add(new(tab, header, element, parents, header.Equals(query, StringComparison.CurrentCultureIgnoreCase) ? 1 : 3));
            if (element is Panel panel)
                foreach (var child in panel.Children.OfType<FrameworkElement>()) Collect(child, tab, parents);
            else if (element is Expander expander && expander.Content is FrameworkElement content)
                Collect(content, tab, [.. parents, expander]);
            else if (element is ContentControl control && control.Content is FrameworkElement nested)
                Collect(nested, tab, parents);
        }
    }
    private void OnSubmitSearch(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var hit = args.ChosenSuggestion as SearchHit ?? (sender.ItemsSource as SearchHit[])?.FirstOrDefault();
        if (hit is null || string.IsNullOrWhiteSpace(sender.Text)) return;
        if (ConfigSelectorBar.SelectedItem != hit.Tab) ConfigSelectorBar.SelectedItem = hit.Tab;
        foreach (var parent in hit.Parents) parent.IsExpanded = true;
        if (hit.Field is not null) DispatcherQueue.TryEnqueue(() => hit.Field.StartBringIntoView());
    }
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var request = e.Parameter as ConfigSettingsNavigationParameter;
        try { ViewModel.BeginDraft(request?.ConfigId ?? ""); }
        catch { NavigationService.NavigateTo("Home"); return; }
        Rebind(ViewModel.Config);
        ViewModel.ConfirmInitializeRepository = root => AppDialogService.Default.ConfirmAsync(I18n.GetString("ProjectCloud_InitTitle"), I18n.Format("CloudPublication_InitializeConfirm", root), I18n.GetString("Common_Confirm"), XamlRoot);
        ViewModel.ActivateActions();
        _requestedSection = request;
        if (IsLoaded) ApplyRequestedSection();
        else Loaded += OnSettingsLoaded;
        ViewModel.AcceptDraftNormalization();
        ViewModel.ObserveCopyReceipts();
        SettingsSearchBox.Text = "";
        SearchFeedback.Visibility = Visibility.Collapsed;
    }

    private void OnSettingsLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnSettingsLoaded;
        // SelectorBar 初始化模板时会选回首项，等首次布局完成后再定位到任务所指的文件规则。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyRequestedSection);
    }

    private void ApplyRequestedSection()
    {
        if (_requestedSection is not { } request) return;
        _requestedSection = null;
        ConfigSelectorBar.SelectedItem = ConfigSelectorBar.Items.FirstOrDefault(i =>
            IsSettingsGroupVisible(i.Tag as string) && string.Equals(i.Tag as string, request.Group, StringComparison.Ordinal)) ?? ConfigSelectorBar.Items[0];
        NavigateToLockedCopyFile(request.LockedFile);
    }
    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        if (!_allowNavigation && ViewModel.IsSavingSettings) { e.Cancel = true; return; }
        if (_allowNavigation || !ViewModel.HasUnsavedChanges) return;
        e.Cancel = true;
        if (_leaving) return;
        _leaving = true;
        TaskObserver.Observe(ConfirmLeaveAsync(e.SourcePageType, e.Parameter, e.NavigationMode), nameof(ConfigSettingsPage));
    }
    private async Task ConfirmLeaveAsync(Type destination, object? parameter, NavigationMode navigationMode)
    {
        try
        {
            var dialog = new ContentDialog { Title = I18n.GetString("SettingsProject_Unsaved"), Content = I18n.GetString("SettingsProject_UnsavedBody"),
                PrimaryButtonText = I18n.GetString("SettingsProject_SaveAction"), SecondaryButtonText = I18n.GetString("SettingsProject_Discard"), CloseButtonText = I18n.GetString("Common_Cancel") };
            var answer = await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot);
            if (answer == ContentDialogResult.None) return;
            if (answer == ContentDialogResult.Primary)
            {
                await ViewModel.SaveCommand.ExecuteAsync(null);
                if (!ViewModel.LastSaveSucceeded || ViewModel.HasUnsavedChanges) return;
            }
            _allowNavigation = true;
            try
            {
                // Resume the original navigation mode; a confirmed Back must not push a new entry.
                if (navigationMode == NavigationMode.Back)
                    Frame.GoBack(NavigationAnimationService.CreateTransition(isBack: true));
                else
                    Frame.Navigate(destination, parameter, NavigationAnimationService.CreateTransition());
            }
            finally { _allowNavigation = false; }
        }
        finally { _leaving = false; }
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Loaded -= OnSettingsLoaded;
        _endLocationEditor?.TrySetResult(false);
        _requestedSection = null;
        ViewModel.CancelActions();
        ViewModel.StopObservingCopyReceipts();
        ViewModel.Unbind();
        Config.PropertyChanged -= OnDialogConfigPropertyChanged;
        Config.Cloud.PropertyChanged -= OnDialogCloudPropertyChanged;
        base.OnNavigatedFrom(e);
    }
    private void OnContinueEditing(object sender, RoutedEventArgs e) => SettingsSearchBox.Focus(FocusState.Programmatic);
    private async void OnReloadSettings(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsSavingSettings) return;
        if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("SettingsProject_ReloadTitle"),
            ViewModel.ReloadConfirmationText, I18n.GetString("SettingsProject_Reload.Content"), XamlRoot)) return;
        try { ViewModel.BeginDraft(Config.Id); Rebind(ViewModel.Config); ViewModel.AcceptDraftNormalization(); Bindings.Update(); }
        catch (Exception error) { NotificationService.ShowError(error.Message); }
    }
    private void OnCancelClick(object sender, RoutedEventArgs e)
    { _allowNavigation = true; NavigationService.NavigateTo("Manager", ManagerNavigationParameter.ForConfig(Config.Id)); }
}
