using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.ComponentModel;
using Windows.System;

namespace FolderRewind.Views;

public sealed partial class FolderManagerRow : UserControl
{
    public static readonly DependencyProperty FolderProperty = DependencyProperty.Register(
        nameof(Folder), typeof(ManagedFolder), typeof(FolderManagerRow),
        new PropertyMetadata(null, (owner, args) => ((FolderManagerRow)owner).ChangeFolder(args.OldValue as ManagedFolder)));
    public ManagedFolder Folder { get => (ManagedFolder)GetValue(FolderProperty); set => SetValue(FolderProperty, value); }
    private FolderManagerPageViewModel ViewModel { get; set; } = null!;
    private ListViewItem? _container;
    private long _selectionToken;
    private bool _hover;
    private bool _focused;
    private bool ShowBrowseShortcut => ActualWidth >= 720;
    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    public FolderManagerRow()
    {
        InitializeComponent();
        Unloaded += (_, _) => Detach();
        SizeChanged += (_, _) => UpdateColumns();
    }

    internal void Attach(FolderManagerPageViewModel viewModel, ListViewItem container)
    {
        Detach();
        ViewModel = viewModel;
        _container = container;
        _selectionToken = container.RegisterPropertyChangedCallback(ListViewItem.IsSelectedProperty, (_, _) => UpdateActions());
        container.PointerEntered += OnPointerEntered;
        container.PointerExited += OnPointerExited;
        container.GotFocus += OnFocusChanged;
        container.LostFocus += OnFocusChanged;
        viewModel.PropertyChanged += OnViewChanged;
        if (Folder is not null) Folder.PropertyChanged += OnFolderChanged;
        UpdateFolderIdentity();
        UpdateDescription();
        UpdateColumns();
    }

    private void Detach()
    {
        if (_container is not { } container) return;
        FinishEdit(save: true, returnFocus: false);
        container.UnregisterPropertyChangedCallback(ListViewItem.IsSelectedProperty, _selectionToken);
        container.PointerEntered -= OnPointerEntered;
        container.PointerExited -= OnPointerExited;
        container.GotFocus -= OnFocusChanged;
        container.LostFocus -= OnFocusChanged;
        ViewModel.PropertyChanged -= OnViewChanged;
        if (Folder is not null) Folder.PropertyChanged -= OnFolderChanged;
        _container = null;
        _hover = _focused = false;
    }

    private void ChangeFolder(ManagedFolder? previous)
    {
        if (_container is null) return;
        FinishEdit(save: true, returnFocus: false);
        if (previous is not null) previous.PropertyChanged -= OnFolderChanged;
        if (Folder is not null) Folder.PropertyChanged += OnFolderChanged;
        UpdateFolderIdentity();
        UpdateDescription();
        UpdateActions();
    }

    private void OnFolderChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ManagedFolder.Description))
        {
            UpdateDescription();
            UpdateActions();
        }
        if (args.PropertyName is nameof(ManagedFolder.Path) or nameof(ManagedFolder.DisplayName)) UpdateFolderIdentity();
    }

    private void UpdateFolderIdentity()
    {
        if (_container is null || Folder is null) return;
        AutomationProperties.SetName(_container, Folder.DisplayName);
        AutomationProperties.SetHelpText(_container, Folder.Path);
        ToolTipService.SetToolTip(_container, Folder.Path);
    }

    private void OnViewChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModel.CanExecuteActions) or nameof(ViewModel.IsVersionHistory))
            UpdateCommandState();
    }

    private void UpdateCommandState()
    {
        HistorySlot.Visibility = Visible(ViewModel.IsVersionHistory && ActualWidth >= 440);
        Backup.IsEnabled = Browse.IsEnabled = History.IsEnabled = ViewModel.CanExecuteActions;
    }

    private void UpdateColumns()
    {
        if (_container is null) return;
        bool stackStatus = ActualWidth < 560;
        StatusColumn.Width = new GridLength(stackStatus ? 0 : ActualWidth >= 720 ? 150 : 112);
        Grid.SetRow(Status, stackStatus ? 1 : 0);
        Grid.SetColumn(Status, stackStatus ? 1 : 2);
        Grid.SetColumnSpan(Status, stackStatus ? 3 : 1);
        BrowseSlot.Visibility = Visible(ShowBrowseShortcut);
        RepairActions.Orientation = stackStatus ? Orientation.Vertical : Orientation.Horizontal;
        UpdateCommandState();
        UpdateActions();
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e) { _hover = true; UpdateActions(); }
    private void OnPointerExited(object sender, PointerRoutedEventArgs e) { _hover = false; UpdateActions(); }

    private void OnFocusChanged(object sender, RoutedEventArgs args)
    {
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (focused is not null && focused != _container) focused = VisualTreeHelper.GetParent(focused);
        _focused = focused is not null;
        UpdateActions();
    }

    private void UpdateActions()
    {
        if (_container is null || Folder is null) return;
        bool active = _container.IsSelected || _hover || _focused;
        Browse.Visibility = Visible(active && ShowBrowseShortcut);
        History.Visibility = Visible(active);
        DescriptionButton.Visibility = Visible(_editor is null && (_container.IsSelected || !string.IsNullOrEmpty(Folder.Description)));
    }

    private void UpdateDescription()
    {
        if (Folder is null) return;
        DescriptionText.Text = string.IsNullOrEmpty(Folder.Description) ? I18n.GetString("FolderManager_AddDescriptionLabel") : Folder.Description;
        ToolTipService.SetToolTip(DescriptionButton, DescriptionText.Text);
    }

    private TextBox? _editor;
    private string _originalDescription = string.Empty;
    private ManagedFolder? _editingFolder;
    private BackupConfig? _editingProject;
    private bool _composing;

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (_editor is not null || GetActionFolder(sender) is not { } folder) return;
        _editingFolder = folder;
        _editingProject = ViewModel.CurrentConfig;
        var input = new TextBox { Text = folder.Description ?? string.Empty, MinWidth = 0,
            PlaceholderText = I18n.GetString("FolderManager_AddDescriptionLabel") };
        _editor = input;
        _originalDescription = input.Text;
        AutomationProperties.SetAutomationId(input, "FolderManagerDescription_" + folder.Id);
        AutomationProperties.SetName(input, I18n.GetString("FolderManager_AddDescription.AutomationProperties.Name"));
        input.KeyDown += OnEditorKeyDown;
        input.TextCompositionStarted += (_, _) => _composing = true;
        input.TextCompositionEnded += (_, _) => _composing = false;
        input.Loaded += (_, _) =>
        {
            if (_editor == input) input.Focus(FocusState.Programmatic);
        };
        InlineEditor.Content = input;
        input.LostFocus += (_, _) => { if (_editor == input) FinishEdit(save: true, returnFocus: false); };
        input.SelectionStart = input.Text.Length;
        UpdateActions();
    }

    private void OnEditorKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_composing || args.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        args.Handled = true;
        FinishEdit(save: args.Key == VirtualKey.Enter, returnFocus: true);
    }

    private void FinishEdit(bool save, bool returnFocus)
    {
        if (_editor is not { } input || _editingFolder is not { } folder) return;
        var project = _editingProject;
        var value = input.Text;
        _editor = null;
        _editingFolder = null;
        _editingProject = null;
        _composing = false;
        if (save && value != _originalDescription)
            TaskObserver.Observe(ViewModel.SaveFolderDescriptionAsync(project, folder, value), nameof(FolderManagerRow));
        UpdateActions();
        if (returnFocus && ReferenceEquals(folder, Folder) && _container is not null)
            DescriptionButton.Focus(FocusState.Keyboard);
        InlineEditor.Content = null;
    }
}
