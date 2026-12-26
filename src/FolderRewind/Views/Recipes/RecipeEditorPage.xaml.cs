using FolderRewind.Recipes;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class RecipeEditorPage : Page
{
    public RecipeEditorViewModel ViewModel { get; } = new();
    private bool _allowNavigation;
    private bool _leaving;
    private string TestRootHint => I18n.GetString("RecipeEditor_TestRootHint");
    private string ClearRootLabel => I18n.GetString("Recipes_ClearRoot");

    public RecipeEditorPage() => InitializeComponent();
    private Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private Visibility Hide(bool value) => Show(!value);

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            if (e.Parameter is RecipePackage package) await ViewModel.InitializeAsync(package);
            else ViewModel.Error = I18n.GetString("RecipeEditor_Missing");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ViewModel.Error = error.Message; }
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        if (_allowNavigation) return;
        if (ViewModel.Busy) { e.Cancel = true; return; }
        if (!ViewModel.HasChanges) return;
        e.Cancel = true;
        if (_leaving) return;
        _leaving = true;
        TaskObserver.Observe(ConfirmDiscardAsync(e.SourcePageType, e.Parameter, e.NavigationMode), nameof(RecipeEditorPage));
    }

    private async Task ConfirmDiscardAsync(Type page, object? parameter, NavigationMode mode)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = I18n.GetString("RecipeEditor_DiscardTitle"),
                Content = I18n.GetString("RecipeEditor_DiscardBody"),
                PrimaryButtonText = I18n.GetString("RecipeEditor_Discard"),
                CloseButtonText = I18n.GetString("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;
            _allowNavigation = true;
            if (mode == NavigationMode.Back) Frame.GoBack(NavigationAnimationService.CreateTransition(isBack: true));
            else Frame.Navigate(page, parameter, NavigationAnimationService.CreateTransition());
        }
        finally { _allowNavigation = false; _leaving = false; }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.Dispose();
        base.OnNavigatedFrom(e);
    }

    private void OnOutput(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ComboBox { SelectedItem: EditableRecipeOutput item } && item != ViewModel.Output)
            ViewModel.SelectOutput(item);
    }

    private void OnGroup(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ComboBox { SelectedItem: EditableRecipeGroup item } && item != ViewModel.Group)
            ViewModel.SelectGroup(item);
    }

    private void OnDefinition(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ComboBox { SelectedItem: EditableRecipeDefinition item } && item != ViewModel.Definition)
            ViewModel.UseDefinition(item);
    }

    private void OnRule(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ComboBox { SelectedItem: EditableRecipeRule item } && item != ViewModel.Rule)
            ViewModel.SelectRule(item);
    }

    private void OnAddOutput(object sender, RoutedEventArgs e) => ViewModel.AddOutput();
    private void OnRemoveOutput(object sender, RoutedEventArgs e) => ViewModel.RemoveOutput();
    private void OnAddGroup(object sender, RoutedEventArgs e) => ViewModel.AddGroup();
    private void OnRemoveGroup(object sender, RoutedEventArgs e) => ViewModel.RemoveGroup();
    private void OnNewDefinition(object sender, RoutedEventArgs e) => ViewModel.NewDefinition();
    private void OnAddRule(object sender, RoutedEventArgs e) => ViewModel.AddRule();
    private async void OnRemoveRule(object sender, RoutedEventArgs e) =>
        await ViewModel.RemoveRuleAsync(count => AppDialogService.Default.ConfirmAsync(
            I18n.GetString("Recipes_Confirm"), I18n.Format("RecipeEditor_ConfirmManual", count),
            I18n.GetString("Common_Confirm"), XamlRoot, true));
    private void OnAddFilter(object sender, RoutedEventArgs e) => ViewModel.Output.Filters.Add(new());
    private void OnRemoveFilter(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EditableRecipeFilter item }) ViewModel.Output.Filters.Remove(item);
    }
    private void OnBumpVersion(object sender, RoutedEventArgs e) => ViewModel.BumpVersion(false);
    private void OnBumpDefinition(object sender, RoutedEventArgs e) => ViewModel.BumpVersion(true);
    private void OnDuplicate(object sender, RoutedEventArgs e) => ViewModel.MakeCopy();
    private void OnBack(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Recipes");
    private void OnStop(object sender, RoutedEventArgs e) => ViewModel.StopPreview();
    private async void OnTest(object sender, RoutedEventArgs e) => await ViewModel.PreviewAsync();
    private async void OnPickRoot(object sender, RoutedEventArgs e) => await PickRootAsync(false);
    private async void OnClearRoot(object sender, RoutedEventArgs e)
    {
        ViewModel.TestRoot = "";
        await ViewModel.PreviewAsync();
    }
    private async void OnInfer(object sender, RoutedEventArgs e) => await PickRootAsync(true);

    private async Task PickRootAsync(bool infer)
    {
        var rule = ViewModel.Rule;
        try
        {
            var path = await MainWindowService.PickFolderPathAsync("FolderRewind.RecipeEditor.Root",
                MainWindowService.SuggestedPickerLocation.ComputerFolder);
            if (string.IsNullOrWhiteSpace(path) || !ReferenceEquals(Frame?.Content, this) || rule != ViewModel.Rule) return;
            if (infer) await ViewModel.InferAsync(path);
            else
            {
                ViewModel.TestRoot = path;
                await ViewModel.PreviewAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ViewModel.Error = error.Message; }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var entry = await ViewModel.SaveAsync();
        if (entry is not null && ReferenceEquals(Frame?.Content, this)) NavigationService.NavigateTo("Recipes", entry);
    }
}
