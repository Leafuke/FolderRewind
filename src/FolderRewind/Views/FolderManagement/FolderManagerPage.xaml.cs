using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.Services.Hotkeys;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Windows.System;

namespace FolderRewind.Views
{
    public sealed partial class FolderManagerPage : Page
    {
        public FolderManagerPageViewModel ViewModel { get; }
        private bool? _compactToolbar;
        private bool _pageActive;
        private long _viewportRevision;
        private FolderViewportAnchor? _folderViewportAnchor;
        private bool _folderResetObserved;
        private BackupConfig? _observedConfig;
        private sealed record FolderViewportAnchor(string ConfigId, string FolderId, double Top);
        private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e)
        {
            var compact = e.NewSize.Width < 1000;
            if (_compactToolbar == compact) return;
            _compactToolbar = compact;
            var textVisibility = compact ? Visibility.Collapsed : Visibility.Visible;
            // Keep both rows in place. Reclaim space from labels rather than
            // moving commands or the comment field into extra rows.
            foreach (var label in new UIElement[] { ProjectLabel, SelectedLabel, BackupCommentLabel,
                AddFolderText, AddFolderChevron, BackupConfigText, BackupSelectedText, HistoryText, FolderCopyLabel })
                label.Visibility = textVisibility;
            CommentIcon.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            CommentBox.PlaceholderText = I18n.GetString(compact
                ? "FolderManager_CompactCommentPlaceholder" : "FolderManager_CommentPlaceholder.PlaceholderText");
            SelectionColumn.Width = new GridLength(compact ? 160 : 240);
            Grid.SetColumn(ConfigSelector, compact ? 0 : 1);
            Grid.SetColumnSpan(ConfigSelector, compact ? 2 : 1);
            Grid.SetColumn(SelectedFolderName, compact ? 1 : 2);
            Grid.SetColumnSpan(SelectedFolderName, compact ? 2 : 1);
            foreach (var content in new[] { AddFolderContent, BackupConfigContent, BackupSelectedContent, HistoryContent, FolderCopyContent })
                content.Spacing = compact ? 0 : 8;
            foreach (var button in new Control[] { AddFolderButton, BackupConfigButton, BackupSelectedButton, HistoryButton, FolderCopyButton })
                button.Padding = compact ? new Thickness(8, 4, 8, 4) : new Thickness(12, 4, 12, 4);
        }

        public FolderManagerPage()
        {
            ViewModel = new(new FolderManagerInteractionService(() => XamlRoot));
            this.InitializeComponent();

            ViewModel.PendingFolderSelectionRequested += TryApplyPendingSelection;
            ViewModel.CurrentFoldersViewRefreshing += CaptureFolderViewport;
            ViewModel.CurrentFoldersViewRefreshed += RestoreFolderViewportAfterRefresh;
            ViewModel.CurrentFoldersView.CollectionChanged += OnFolderProjectionChanged;
            ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ViewModel.CurrentConfig) &&
                    !ReferenceEquals(_observedConfig, ViewModel.CurrentConfig))
                {
                    _observedConfig = ViewModel.CurrentConfig;
                    _viewportRevision++;
                }
            };
            FolderList.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler((_, _) => _viewportRevision++), handledEventsToo: true);
            FolderList.AddHandler(UIElement.PointerWheelChangedEvent,
                new PointerEventHandler((_, _) => _viewportRevision++), handledEventsToo: true);
            FolderList.AddHandler(UIElement.KeyDownEvent,
                new KeyEventHandler((_, _) => _viewportRevision++), handledEventsToo: true);
            Loaded += (_, __) => TryApplyPendingSelection();
        }

        private void OnFolderContainerContentChanging(
            ListViewBase sender,
            ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue)
            {
                AutomationProperties.SetName(args.ItemContainer, string.Empty);
                AutomationProperties.SetAutomationId(args.ItemContainer, string.Empty);
                return;
            }

            if (args.Item is not ManagedFolder folder)
            {
                return;
            }

            AutomationProperties.SetName(args.ItemContainer, folder.DisplayName);
            AutomationProperties.SetAutomationId(args.ItemContainer, $"FolderManagerFolder_{folder.Id}");
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _pageActive = true;
            Bindings.Update();

            ViewModel.Activate();

            try
            {
                HotkeyManager.Invoked -= HotkeyManager_Invoked;
                HotkeyManager.Invoked += HotkeyManager_Invoked;
            }
            catch
            {
            }

            if (e.Parameter is ManagerNavigationParameter managerParam)
            {
                ApplyManagerNavigation(managerParam);
                return;
            }

            if (e.Parameter is ManagedFolder folder)
            {
                var parent = ViewModel.FindConfigByFolderPath(folder.Path);
                if (parent != null)
                {
                    ViewModel.CurrentConfig = parent;
                    ViewModel.SetPendingFolderPath(folder.Path);
                    TryApplyPendingSelection();
                    return;
                }
            }

            if (e.Parameter is BackupConfig config)
            {
                var match = ViewModel.FindConfigById(config.Id);
                if (match != null)
                {
                    ViewModel.CurrentConfig = match;
                }
            }
            else
            {
                ViewModel.EnsureCurrentConfigSelectedFromSettings();
            }

            ViewModel.RefreshCurrentFoldersView();
            TryApplyPendingSelection();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _pageActive = false;
            _viewportRevision++;
            _folderViewportAnchor = null;

            try
            {
                HotkeyManager.Invoked -= HotkeyManager_Invoked;
            }
            catch
            {
            }

            ViewModel.Deactivate();
            Bindings.StopTracking();
        }

        private void HotkeyManager_Invoked(object? sender, HotkeyInvokedEventArgs e)
        {
            if (e.HotkeyId == HotkeyManager.Action_BackupSelectedFolder)
                DispatcherQueue.TryEnqueue(() => ExecuteCommand(ViewModel.HotkeyBackupCommand));
        }


        private void ApplyManagerNavigation(ManagerNavigationParameter param)
        {
            BackupConfig? match = null;

            if (!string.IsNullOrWhiteSpace(param.ConfigId))
            {
                match = ViewModel.FindConfigById(param.ConfigId);
            }

            if (match == null && !string.IsNullOrWhiteSpace(param.FolderPath))
            {
                match = ViewModel.FindConfigByFolderPath(param.FolderPath);
            }

            if (match != null)
            {
                ViewModel.CurrentConfig = match;
            }
            else if (ViewModel.CurrentConfig == null && ViewModel.Configs.Count > 0)
            {
                ViewModel.CurrentConfig = ViewModel.Configs[0];
            }

            if (!string.IsNullOrWhiteSpace(param.FolderPath))
            {
                ViewModel.SetPendingFolderPath(param.FolderPath);
            }

            TryApplyPendingSelection();
        }

        private void TryApplyPendingSelection()
        {
            var request = ViewModel.PendingSelection;
            if (request is null)
            {
                return;
            }

            _viewportRevision++;

            if (ViewModel.CurrentConfig?.SourceFolders == null || FolderList == null)
            {
                return;
            }

            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (ViewModel.ApplyPendingSelection(request) && ViewModel.SelectedFolderItem is { } target)
                    FolderList.ScrollIntoView(target);
            });
        }

        private void CaptureFolderViewport()
        {
            _viewportRevision++;
            _folderViewportAnchor = null;
            _folderResetObserved = false;
            if (!_pageActive || ViewModel.CurrentConfig is not { } config ||
                FolderList.ItemsPanelRoot is not ItemsStackPanel panel ||
                FindScrollViewer(FolderList) is not { } scroll) return;
            var index = panel.FirstVisibleIndex;
            if (index < 0 || index >= ViewModel.CurrentFoldersView.Count ||
                ViewModel.CurrentFoldersView[index] is not ManagedFolder folder ||
                FolderList.ContainerFromIndex(index) is not FrameworkElement container) return;
            var top = container.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
            _folderViewportAnchor = new(config.Id, folder.Id, top);
        }

        private void OnFolderProjectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_folderViewportAnchor is not null && e.Action == NotifyCollectionChangedAction.Reset)
                _folderResetObserved = true;
        }

        private void RestoreFolderViewportAfterRefresh()
        {
            var anchor = _folderViewportAnchor;
            _folderViewportAnchor = null;
            if (!_folderResetObserved || anchor is null) return;
            var revision = _viewportRevision;
            _ = DispatcherQueue.TryEnqueue(() => TaskObserver.Observe(
                RestoreFolderViewportAsync(anchor, revision), nameof(FolderManagerPage)));
        }

        private async Task RestoreFolderViewportAsync(FolderViewportAnchor anchor, long revision)
        {
            if (!CanRestoreViewport(anchor, revision)) return;
            var folder = ViewModel.CurrentFoldersView.OfType<ManagedFolder>()
                .FirstOrDefault(item => string.Equals(item.Id, anchor.FolderId, StringComparison.OrdinalIgnoreCase));
            if (folder is null) return;
            FolderList.ScrollIntoView(folder, ScrollIntoViewAlignment.Leading);
            // A virtualized item may be realized on a later layout pass.
            for (var attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(25);
                if (!CanRestoreViewport(anchor, revision)) return;
                if (FolderList.ContainerFromItem(folder) is not FrameworkElement container ||
                    FindScrollViewer(FolderList) is not { } scroll) continue;
                var top = container.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
                var offset = Math.Clamp(scroll.VerticalOffset + top - anchor.Top, 0, scroll.ScrollableHeight);
                scroll.ChangeView(null, offset, null, disableAnimation: true);
                return;
            }
        }

        private bool CanRestoreViewport(FolderViewportAnchor anchor, long revision) =>
            _pageActive && _viewportRevision == revision && ViewModel.CurrentConfig?.Id == anchor.ConfigId;

        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer scroll) return scroll;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
            return null;
        }

        private ManagedFolder? GetActionFolder(object sender)
        {
            if ((sender as FrameworkElement)?.DataContext is not ManagedFolder folder ||
                ViewModel.CurrentConfig?.SourceFolders.Contains(folder) != true) return null;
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
                if (item is MenuFlyoutItem { Tag: "SpatialPreview" } preview)
                    preview.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
                else if (item is MenuFlyoutItem { Tag: "SpatialScope" } scope)
                    scope.Visibility = config is not null && Services.Plugins.V3.PluginV3SpatialPreview.CanUseWorkspace(config, SpatialWorkspaceMode.Scope) ? Visibility.Visible : Visibility.Collapsed;
                else if (item is MenuFlyoutItem { Tag: "ClearMinecraftRegion" } clearRegion)
                    clearRegion.Visibility = canClearRegion ? Visibility.Visible : Visibility.Collapsed;
                else if (item is MenuFlyoutItem { Tag: "VersionDetails" } details)
                    details.Visibility = ViewModel.IsVersionHistory ? Visibility.Visible : Visibility.Collapsed;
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
        private void OnRetrySource(object sender, RoutedEventArgs e)
        {
            if (GetActionFolder(sender) is not null) ExecuteCommand(ViewModel.BackupSelectedCommand);
        }
        private void OnRelocateSource(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.RelocateSourceCommand, GetActionFolder(sender));
        private void OnRenameFolderClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.RenameFolderCommand, GetActionFolder(sender));
        private void OnEditSourceScopeClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.EditSourceScopeCommand, GetActionFolder(sender));
        private void OnChangeIconClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.ChangeIconCommand, GetActionFolder(sender));
        private void OnAddSingleFolderClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.AddSingleFolderCommand);
        private void OnAddSubFoldersClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.AddSubFoldersCommand);
        private void OnPluginDiscoverFoldersClick(object sender, RoutedEventArgs e) => ExecuteCommand(ViewModel.PluginDiscoverCommand);
        private static void ExecuteCommand(System.Windows.Input.ICommand command, object? parameter = null)
        {
            if (command.CanExecute(parameter)) command.Execute(parameter);
        }

        private void OnHistoryClick(object sender, RoutedEventArgs e)
        {
            if (!ViewModel.IsVersionHistory || !ViewModel.CanBackupSelected || ViewModel.SelectedFolder is not { } folder || ViewModel.CurrentConfig is not { } config)
            {
                return;
            }

            var param = ManagerNavigationParameter.ForFolder(config.Id, folder.Path);
            _ = NavigationService.NavigateTo("History", param);
        }

        private void OnDescriptionEditorKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (sender is not TextBox { DataContext: ManagedFolder folder } input) return;
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                input.Text = folder.Description;
                FolderList.Focus(FocusState.Programmatic);
            }
            else if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                SaveDescription(input);
                FolderList.Focus(FocusState.Programmatic);
            }
        }

        private void OnDescriptionEditorLostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox input) SaveDescription(input);
        }

        private void SaveDescription(TextBox input)
        {
            if (input.DataContext is ManagedFolder folder)
                ExecuteCommand(ViewModel.SaveDescriptionCommand, new FolderManagerPageViewModel.DescriptionEdit(folder, input.Text));
        }
    }
}
