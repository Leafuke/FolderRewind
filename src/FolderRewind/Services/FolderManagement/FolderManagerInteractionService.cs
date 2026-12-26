using FolderRewind.Models;
using FolderRewind.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal interface IFolderManagerInteractionService
{
    Task MessageAsync(string title, string message, CancellationToken token);
    Task<bool> ConfirmAsync(string title, string message, CancellationToken token, bool destructive = false, string? primaryButtonText = null);
    Task<IReadOnlyList<ManagedFolder>?> ChooseDiscoveredAsync(IReadOnlyList<ManagedFolder> candidates, IReadOnlyList<ManagedFolder> existing,
        IReadOnlyDictionary<string, string> warnings, CancellationToken token);
    Task<string?> PickFolderAsync(string identifier, CancellationToken token);
    Task<string?> PickIconAsync(CancellationToken token);
    Task<string?> RequestRenameAsync(ManagedFolder folder, CancellationToken token);
    Task<string?> RequestCopySlotNameAsync(ManagedFolder folder, string parent, string name, CancellationToken token) => Task.FromResult<string?>(null);
    Task<BackupSourceScope?> EditScopeAsync(BackupConfig config, ManagedFolder folder, CancellationToken token);
    Task ShowDetailsAsync(BackupConfig config, ManagedFolder folder, CancellationToken token);
    Task ShowConfigSettingsAsync(BackupConfig config, CancellationToken token);
    void Notify(string message, bool error = false);
}

internal sealed class FolderManagerInteractionService(Func<XamlRoot?> root) : IFolderManagerInteractionService
{
    public Task MessageAsync(string title, string message, CancellationToken token)
        => AppDialogService.Default.ShowMessageAsync(title, message, root(), cancellationToken: token);
    public Task<bool> ConfirmAsync(string title, string message, CancellationToken token, bool destructive = false, string? primaryButtonText = null)
        => AppDialogService.Default.ConfirmAsync(title, message, primaryButtonText ?? I18n.GetString("Common_Confirm"), root(), destructive, token);
    public async Task<IReadOnlyList<ManagedFolder>?> ChooseDiscoveredAsync(IReadOnlyList<ManagedFolder> candidates, IReadOnlyList<ManagedFolder> existing,
        IReadOnlyDictionary<string, string> warnings, CancellationToken token)
    {
        var list = new StackPanel { Spacing = 8 };
        var dialog = new ContentDialog { Title = I18n.GetString("FolderManager_PluginDiscover_ConfirmTitle"),
            Content = new ScrollViewer { Content = list, MaxHeight = 360 }, CloseButtonText = I18n.GetString("Common_Cancel") };
        var boxes = new List<(CheckBox Check, ManagedFolder Folder)>();
        foreach (var folder in candidates.Concat(existing))
        {
            var available = candidates.Contains(folder);
            var label = folder.DisplayName + (available ? "" : " · " + I18n.GetString("Discovery_AlreadyAdded")) + Environment.NewLine + folder.Path;
            var review = warnings.TryGetValue(folder.Path, out var warning);
            if (review) label += Environment.NewLine + warning;
            var check = new CheckBox { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsEnabled = available, IsChecked = available && !review, HorizontalAlignment = HorizontalAlignment.Stretch };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, label);
            if (available)
            {
                boxes.Add((check, folder));
                check.Checked += Update;
                check.Unchecked += Update;
            }
            list.Children.Add(check);
        }
        Update(null, null);
        return await AppDialogService.Default.ShowCustomAsync(dialog, root(), token) == ContentDialogResult.Primary
            ? boxes.Where(item => item.Check.IsChecked == true).Select(item => item.Folder).ToArray() : null;

        void Update(object? sender, RoutedEventArgs? args)
        {
            var count = boxes.Count(item => item.Check.IsChecked == true);
            dialog.PrimaryButtonText = I18n.Format("Discovery_AddSelected", count);
            dialog.IsPrimaryButtonEnabled = count > 0;
        }
    }
    public async Task<string?> PickFolderAsync(string identifier, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = await MainWindowService.PickFolderPathAsync(identifier, MainWindowService.SuggestedPickerLocation.ComputerFolder);
        token.ThrowIfCancellationRequested();
        return path;
    }
    public async Task<string?> PickIconAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = await MainWindowService.PickFilePathAsync(
            "FolderRewind.FolderManager.ChangeCover", new[] { ".png", ".jpg", ".jpeg" },
            MainWindowService.SuggestedPickerLocation.PicturesLibrary, viewMode: Windows.Storage.Pickers.PickerViewMode.Thumbnail);
        token.ThrowIfCancellationRequested();
        return path;
    }
    public async Task<string?> RequestRenameAsync(ManagedFolder folder, CancellationToken token)
    {
        var dialog = new FolderRenameDialog();
        var leaf = Path.GetFileName(folder.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        dialog.Initialize(folder, FolderRenameService.PreviewRename(folder, leaf));
        return await AppDialogService.Default.ShowCustomAsync(dialog, root(), token) == ContentDialogResult.Primary
            ? dialog.ViewModel.NewLeafName : null;
    }
    public async Task<string?> RequestCopySlotNameAsync(ManagedFolder folder, string parent, string name, CancellationToken token)
    {
        var input = new TextBox { Header = I18n.GetString("FolderCopy_SlotName.Header"), Text = name };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(input, "ManagerNewCopySlotName");
        var body = new StackPanel { Spacing = 8, Children =
            {
                new TextBlock { Text = I18n.Format("FolderCopy_ChooseSlot", folder.Path, parent), TextWrapping = TextWrapping.Wrap },
                input
            } };
        var dialog = new ContentDialog
        {
            Title = I18n.GetString("FolderCopy_SlotName.Header"),
            Content = body,
            PrimaryButtonText = I18n.GetString("Common_Confirm"),
            CloseButtonText = I18n.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        return await AppDialogService.Default.ShowCustomAsync(dialog, root(), token) == ContentDialogResult.Primary
            ? input.Text : null;
    }
    public async Task<BackupSourceScope?> EditScopeAsync(BackupConfig config, ManagedFolder folder, CancellationToken token)
    {
        var dialog = new SourceScopeEditorDialog(config, folder);
        return await AppDialogService.Default.ShowCustomAsync(dialog, root(), token) == ContentDialogResult.Primary ? dialog.ResultScope : null;
    }
    public async Task ShowDetailsAsync(BackupConfig config, ManagedFolder folder, CancellationToken token)
    {
        var dialog = new FolderDetailsDialog();
        var loading = dialog.InitializeAsync(config, folder);
        TaskObserver.Observe(loading, nameof(FolderDetailsDialog));
        await AppDialogService.Default.ShowCustomAsync(dialog, root(), token);
        try { await loading; }
        catch (OperationCanceledException) when (loading.IsCanceled) { }
    }
    public Task ShowConfigSettingsAsync(BackupConfig config, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NavigationService.NavigateTo("ConfigSettings", new ConfigSettingsNavigationParameter(config.Id));
        return Task.CompletedTask;
    }
    public void Notify(string message, bool error = false)
    {
        if (error) NotificationService.ShowError(message);
        else NotificationService.ShowSuccess(message);
    }
}
