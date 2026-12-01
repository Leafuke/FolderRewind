using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;

namespace FolderRewind.Views;

public sealed partial class BackupSetupPage : Page
{
    public BackupSetupViewModel ViewModel { get; } = new();
    internal MinecraftGameBackupViewModel GameBackup { get; } = new();
    private bool _active;
    private readonly CancellationTokenSource _lifetime = new();
    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ContentLayout.Width = Math.Min(960, Math.Max(0, e.NewSize.Width - 48));
        var orientation = ContentLayout.Width < 600 ? Orientation.Vertical : Orientation.Horizontal;
        FooterButtons.Orientation = orientation;
        ResultButtons.Orientation = orientation;
    }
    private BackupSetupScenario _entryScenario;
    public BackupSetupPage()
    {
        InitializeComponent();
        Loaded += OnPageLoaded;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BackupSetupViewModel.Stage) && ViewModel.IsResult)
                GameBackup.RefreshConnection();
        };
    }
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _active = true;
        ViewModel.Initialize(e.Parameter as BackupSetupNavigationParameter);
        GameBackup.Reset();
        _entryScenario = (e.Parameter as BackupSetupNavigationParameter)?.Scenario ?? BackupSetupScenario.None;
        base.OnNavigatedTo(e);
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e) { _active = false; _lifetime.Cancel(); base.OnNavigatedFrom(e); }
    public InfoBarSeverity Severity(SetupMessageSeverity severity) => (InfoBarSeverity)severity;
    public Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ShowNot(bool value) => Show(!value);
    public static Visibility ShowResultDetails(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private bool CanOpenGameBackup(bool canEdit, bool canConfigure) => canEdit && canConfigure;
    private async void OnResultDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string text }) return;
        var details = new TextBlock { Text = text, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(details, "SetupResultDetailsText");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(details, I18n.GetString("Setup_ResultDetailsTitle"));
        await AppDialogService.Default.ShowCustomAsync(new ContentDialog
        {
            Title = I18n.GetString("Setup_ResultDetailsTitle"),
            Content = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = Math.Max(96, Math.Min(420, XamlRoot.Size.Height - 220)) },
            CloseButtonText = I18n.GetString("Common_Close")
        }, XamlRoot);
    }
    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { if (_active) ViewModel.ShowError(ex.Message); }
    }
    private async void OnAddFolder(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var path = await MainWindowService.PickFolderPathAsync("FolderRewind.Setup.Source", MainWindowService.SuggestedPickerLocation.ComputerFolder);
        if (_active && !string.IsNullOrWhiteSpace(path)) ViewModel.AddSource(path);
    });
    private void OnRemove(object sender, RoutedEventArgs e) { if (sender is Button { Tag: string path }) ViewModel.RemoveSource(path); }
    private async void OnDestination(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var path = await MainWindowService.PickFolderPathAsync("FolderRewind.Setup.Destination", MainWindowService.SuggestedPickerLocation.ComputerFolder);
        if (_active && !string.IsNullOrWhiteSpace(path)) ViewModel.Destination = path;
    });
    private async void OnNext(object sender, RoutedEventArgs e) => await ViewModel.NextAsync();
    private void OnBack(object sender, RoutedEventArgs e) => ViewModel.Back();
    private Task<string?> RequestPassword() => new HomeInteractionService(() => XamlRoot).RequestEncryptionPasswordAsync(_lifetime.Token);
    private async void OnCreateBackup(object sender, RoutedEventArgs e) => await RunAsync(() => ViewModel.SubmitAsync(true, RequestPassword, _lifetime.Token));
    private async void OnCreateOnly(object sender, RoutedEventArgs e) => await RunAsync(() => ViewModel.SubmitAsync(false, RequestPassword, _lifetime.Token));
    private async void OnRetry(object sender, RoutedEventArgs e) => await RunAsync(ViewModel.RetryAsync);
    private async void OnLater(object sender, RoutedEventArgs e) => await RunAsync(ViewModel.SaveForLaterAsync);
    private async void OnResume(object sender, RoutedEventArgs e) => await RunAsync(() => { ViewModel.Resume(); return Task.CompletedTask; });
    private async void OnDiscard(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("Setup_DiscardDraftTitle"), I18n.GetString("Setup_DiscardDraftBody"), I18n.GetString("Common_Confirm"), XamlRoot)) return;
        BackupSetupSessionStore.Discard();
        ViewModel.RefreshSavedDraft();
        ViewModel.Message = I18n.GetString("Setup_DraftDiscarded");
    });
    private void OnCancel(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("Home");
    private void OnProject(object sender, RoutedEventArgs e) { if (ViewModel.CreatedConfigId is { } id) NavigationService.NavigateTo("Manager", ManagerNavigationParameter.ForConfig(id)); }
    private void OnViewCopyTasks(object sender, RoutedEventArgs e)
    {
        if (ViewModel.BackupResult?.RunId is { } operationId)
            NavigationService.NavigateTo("Tasks", new NotificationNavigationParameter(new(NotificationTargetKind.Tasks, OperationId: operationId)));
    }
    private void OnVersions(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CreatedConfigId is not { } id) return;
        try { ViewModel.RequireCreatedContextCurrent(); }
        catch (Exception ex) { ViewModel.Message = ex.Message; return; }
        var path = ViewModel.Draft.SourceFolders.Count == 1 ? ViewModel.Draft.SourceFolders.Single().Path : ResultSourcePicker.SelectedItem as string;
        if (path is null) { ViewModel.Message = I18n.GetString("Setup_SelectResultSource"); return; }
        NavigationService.NavigateTo("History", ManagerNavigationParameter.ForFolder(id, path));
    }
    private async void OnGameBackup(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!ViewModel.ShowMinecraftGameBackup || !CanOpenGameBackup(ViewModel.CanEdit, GameBackup.CanConfigure)) return;
        var project = ViewModel.Draft;
        GameBackup.RefreshConnection();
        if (GameBackup.IsConnected)
        {
            ViewModel.RequireCreatedContextCurrent();
            var selectedPath = ResultSourcePicker.SelectedItem as string;
            var source = project.SourceFolders.Count == 1 ? project.SourceFolders[0]
                : project.SourceFolders.FirstOrDefault(folder => folder.Path == selectedPath);
            NavigationService.NavigateTo("MinecraftIntegration", source is null
                ? ManagerNavigationParameter.ForConfig(project.Id)
                : ManagerNavigationParameter.ForFolder(project.Id, source.Path));
            return;
        }

        await GameBackup.ConfigureAsync(token => MinecraftGameBackupDialog.ConfirmAsync(XamlRoot, token), () =>
        {
            if (!ReferenceEquals(project, ViewModel.Draft))
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
            ViewModel.RequireCreatedContextCurrent();
        }, _lifetime.Token);
    });
    private void OnDiscovery(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("GameDiscovery",
        new GameDiscoveryNavigationParameter { ReturnDraftToSetup = true, SetupStorageMode = ViewModel.Draft.StorageMode });
    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var scenario = _entryScenario;
        _entryScenario = BackupSetupScenario.None;
        if (scenario == BackupSetupScenario.Minecraft) OnMinecraft(sender, e);
        else if (scenario == BackupSetupScenario.OtherGame) OnDiscovery(sender, e);
    }
    private void OnScenarioChosen(object? sender, BackupSetupScenario scenario)
    {
        ViewModel.SelectScenario(scenario);
        if (scenario == BackupSetupScenario.Minecraft) OnMinecraft(this, new RoutedEventArgs());
        else if (scenario == BackupSetupScenario.OtherGame) OnDiscovery(this, new RoutedEventArgs());
    }
    private async void OnMinecraft(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        const string pluginId = "com.folderrewind.minerewind";
        if (!FolderRewind.Services.Discovery.GameDiscoveryProviderFactory.GetPluginBatchAvailability(pluginId).IsAvailable)
        {
            if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("Setup_MinecraftTitle"), I18n.GetString("Setup_MinecraftConsent"), I18n.GetString("Common_Confirm"), XamlRoot)) return;
            await MinecraftOnboardingService.PrepareBasicPluginAsync();
            if (!_active) return;
        }
        if (!FolderRewind.Services.Discovery.GameDiscoveryProviderFactory.GetPluginBatchAvailability(pluginId).IsAvailable)
            throw new InvalidOperationException(I18n.GetString("Setup_PluginUnavailable"));
        if (_active) NavigationService.NavigateTo("GameDiscovery", GameDiscoveryNavigationParameter.ForPluginDiscovery(pluginId,
            returnDraftToSetup: true, setupStorageMode: ViewModel.Draft.StorageMode));
    });
}
