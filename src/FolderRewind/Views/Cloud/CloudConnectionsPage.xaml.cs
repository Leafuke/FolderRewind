using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Linq;

namespace FolderRewind.Views;

public sealed partial class CloudConnectionsPage : Page
{
    public CloudConnectionsViewModel ViewModel { get; } = new();
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;
    public CloudConnectionsPage() { InitializeComponent(); Loaded += (_, _) => ViewModel.Refresh(); Unloaded += (_, _) => _lifetime.Cancel(); }
    private void OnConnectionActionsSizeChanged(object sender, SizeChangedEventArgs e)
    { if (sender is StackPanel panel) panel.Orientation = e.NewSize.Width < 640 ? Orientation.Vertical : Orientation.Horizontal; }
    private void OnSelected(object sender, SelectionChangedEventArgs e) => ViewModel.SelectedProfileId = ((sender as ListView)?.SelectedItem as CloudConnectionDisplay)?.Id;
    private void OnConnectionContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not CloudConnectionDisplay connection) return;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(args.ItemContainer, connection.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(args.ItemContainer, "CloudConnection_" + connection.Id);
    }
    private void OnCreateShared(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("CloudSetup", new CloudSetupNavigationParameter(ManageConnection: true));
    private void OnCreateReadOnly(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("CloudSetup", new CloudSetupNavigationParameter(ManageConnection: true) { ReadOnlyAccess = true });
    private async void OnCreateProject(object sender, RoutedEventArgs e)
    {
        var projects = ConfigService.CurrentConfig.BackupConfigs.ToArray();
        var select = new ComboBox { ItemsSource = projects, DisplayMemberPath = nameof(BackupConfig.Name), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(select, "CloudConnectionOwner");
        var dialog = new ContentDialog { Title = I18n.GetString("ConnectionLibrary_ChooseProject"), Content = select,
            PrimaryButtonText = I18n.GetString("Common_Confirm"), CloseButtonText = I18n.GetString("Common_Cancel") };
        if (await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot) == ContentDialogResult.Primary && select.SelectedItem is BackupConfig project)
            NavigationService.NavigateTo("CloudSetup", new CloudSetupNavigationParameter(project.Id, true));
    }
    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile() is { } profile) NavigationService.NavigateTo("CloudSetup", new CloudSetupNavigationParameter(ManageConnection: true, ProfileId: profile.Id));
    }
    private void OnReauthenticate(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile() is { } profile) NavigationService.NavigateTo("CloudSetup",
            new CloudSetupNavigationParameter(ManageConnection: true, ProfileId: profile.Id, Reauthenticate: true));
    }
    private CloudConnectionProfile? SelectedProfile()
    {
        var profile = CloudConnectionNavigationPolicy.FindProfile(ConfigService.CurrentConfig.CloudConnections, ViewModel.SelectedProfileId);
        if (profile is null) { Result.Text = I18n.GetString("CloudConnection_ProfileMissing"); ViewModel.Refresh(); }
        return profile;
    }
    private async void OnPromote(object sender, RoutedEventArgs e)
    {
        if (_busy || ViewModel.SelectedProfileId is null) return; _busy = true;
        try { await ViewModel.PromoteAsync(_lifetime.Token); }
        catch (Exception ex) { Result.Text = CloudCommandSecurity.Redact(ex.Message); }
        finally { _busy = false; }
    }
    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_busy || ViewModel.SelectedProfileId is null) return;
        var name = ViewModel.Connections.First(c => c.Id == ViewModel.SelectedProfileId).Name;
        if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudConnections_DeleteTitle"), I18n.Format("CloudConnections_DeleteDescription", name), I18n.GetString("Common_Confirm"), XamlRoot)) return;
        _busy = true;
        try { await ViewModel.DeleteAsync(_lifetime.Token); }
        catch (Exception ex) { Result.Text = CloudCommandSecurity.Redact(ex.Message); }
        finally { _busy = false; }
    }
}
