using FolderRewind.Models;
using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;

namespace FolderRewind.Views;

public sealed partial class FolderManagerRow
{
    public event RoutedEventHandler? HistoryRequested;

    private void OnHistoryClick(object sender, RoutedEventArgs e)
    {
        if (GetActionFolder(sender) is not null) HistoryRequested?.Invoke(this, e);
    }

    private ManagedFolder? GetActionFolder(object sender)
    {
        if ((sender as FrameworkElement)?.DataContext is not ManagedFolder folder ||
            !ReferenceEquals(folder, Folder) || ViewModel?.CurrentConfig?.SourceFolders.Contains(folder) != true) return null;
        ViewModel.SetSelectedFolder(folder, true);
        return folder;
    }

    private void OnRemoveFolderClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.RemoveFolderCommand, GetActionFolder(sender));
    private void OnFavoriteToggleClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.ToggleFavoriteCommand, GetActionFolder(sender));
    private void OnPinToTopClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.PinFolderCommand, GetActionFolder(sender));
    private void OnOpenFolderClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.OpenFolderCommand, GetActionFolder(sender));
    private void OnOpenMiniWindowClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.OpenMiniWindowCommand, GetActionFolder(sender));
    private void OnShowFolderDetailsClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.ShowDetailsCommand, GetActionFolder(sender));
    private void OnFolderActionsOpening(object sender, object args)
    {
        if (sender is not MenuFlyout flyout) return;
        var config = ViewModel.CurrentConfig;
        var available = config is not null && Services.Plugins.V3.PluginV3SpatialPreview.CanPreview(config);
        var canClearRegion = config is not null && MinecraftRegionBackupPolicy.AppliesTo(config)
            && flyout.Target?.DataContext is ManagedFolder { MinecraftRegionSelection: not null };
        foreach (var item in flyout.Items)
            if (item is MenuFlyoutItem { Tag: "Browse" } browse) browse.Visibility = Visible(!ShowBrowseShortcut);
            else if (item is MenuFlyoutItem { Tag: "SpatialPreview" } preview)
                preview.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            else if (item is MenuFlyoutItem { Tag: "SpatialScope" } scope)
                scope.Visibility = config is not null && Services.Plugins.V3.PluginV3SpatialPreview.CanUseWorkspace(config, SpatialWorkspaceMode.Scope) ? Visibility.Visible : Visibility.Collapsed;
            else if (item is MenuFlyoutItem { Tag: "ClearMinecraftRegion" } clearRegion)
                clearRegion.Visibility = canClearRegion ? Visibility.Visible : Visibility.Collapsed;
            else if (item is MenuFlyoutItem { Tag: "VersionDetails" } details)
                details.Visibility = ViewModel.IsVersionHistory ? Visibility.Visible : Visibility.Collapsed;
    }
    private void OnManagedUpload(object sender, RoutedEventArgs e) => OpenManagedFolder(sender, true);
    private void OnManagedDownload(object sender, RoutedEventArgs e) => OpenManagedFolder(sender, false);
    private void OpenManagedFolder(object sender, bool upload)
    {
        if (GetActionFolder(sender) is { } folder && ViewModel.CurrentConfig is { } config)
            NavigationService.NavigateTo("ManagedCloudFolder", new ManagedCloudFolderRequest(config.Id, folder.Id, upload));
    }
    private void OnSpatialPreviewClick(object sender, RoutedEventArgs e)
    {
        if (GetActionFolder(sender) is { } folder && ViewModel.CurrentConfig is { } config
            && Guid.TryParse(folder.Id, out var id))
            NavigationService.NavigateTo("SpatialPreview", new SpatialPreviewNavigationParameter(config.Id, id));
    }
    private void OnSpatialScopeClick(object sender, RoutedEventArgs e)
    {
        if (GetActionFolder(sender) is not { } folder || ViewModel.CurrentConfig is not { } config || !Guid.TryParse(folder.Id, out var id)) return;
        if (!Services.Plugins.V3.PluginV3SpatialPreview.CanUseWorkspace(config, SpatialWorkspaceMode.Scope))
        {
            NotificationService.ShowWarning(I18n.GetString("SpatialWorkspace_ScopeUnavailable"));
            return;
        }
        NavigationService.NavigateTo("SpatialWorkspace", new SpatialWorkspaceNavigationParameter(config.Id, id, SpatialWorkspaceMode.Scope));
    }
    private void OnClearMinecraftRegionClick(object sender, RoutedEventArgs e) =>
        ExecuteCommand(ViewModel.ClearMinecraftRegionSelectionCommand, GetActionFolder(sender));
    private void OnBackupFolderClick(object sender, RoutedEventArgs e)
    {
        if (GetActionFolder(sender) is not null) ExecuteCommand(ViewModel.BackupSelectedCommand);
    }
    private void OnRelocateSource(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.RelocateSourceCommand, GetActionFolder(sender));
    private void OnRenameFolderClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.RenameFolderCommand, GetActionFolder(sender));
    private void OnEditSourceScopeClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.EditSourceScopeCommand, GetActionFolder(sender));
    private void OnChangeIconClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.ChangeIconCommand, GetActionFolder(sender));
    private static void ExecuteCommand(System.Windows.Input.ICommand command, object? parameter = null)
    {
        if (command.CanExecute(parameter)) command.Execute(parameter);
    }
}
