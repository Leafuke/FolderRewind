using FolderRewind.History.Cloud;
using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class CloudProjectPage : Page
{
    public CloudSetupViewModel ViewModel { get; } = new();
    private bool _refreshing, _active;
    private long _navigation;
    public InfoBarSeverity Severity(int value) => (InfoBarSeverity)value;
    public CloudProjectPage() => InitializeComponent();
    private void OnProjectColumnsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 840;
        ProjectColumns.ColumnSpacing = wide ? 24 : 0;
        StatusColumn.Width = wide ? new GridLength(0.65, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(StatusCard, wide ? 1 : 0);
        Grid.SetRow(StatusCard, wide ? 0 : 1);
        Grid.SetRowSpan(StatusCard, wide ? 2 : 1);
        Grid.SetRow(ProjectOperations, wide ? 1 : 2);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e); _active = true;
        var navigation = ++_navigation;
        try
        {
            var id = (e.Parameter as CloudSetupNavigationParameter)?.ConfigId ?? (e.Parameter as ConfigSettingsNavigationParameter)?.ConfigId ?? "";
            ViewModel.PropertyChanged += OnChanged;
            ConfigService.Saved += OnConfigSaved;
            ViewModel.RequestedJobId = (e.Parameter as CloudSetupNavigationParameter)?.JobId;
            var result = await ViewModel.InitializeWithResultAsync(id);
            if (_active && navigation == _navigation && result != CloudSetupInitializationState.Canceled)
            {
                Refresh();
                if (ViewModel.RequestedJobId is { } requested && !ViewModel.Jobs.Any(j => j.JobId == requested))
                {
                    ViewModel.SelectedJobIndex = -1;
                    NotificationNavigationService.Unavailable(new(NotificationTargetKind.CloudProject, requested, id, JobId: requested));
                }
            }
        }
        catch (Exception error)
        {
            RcloneCredentialDiagnosticReporter.Report(error, nameof(CloudProjectPage));
            if (_active && navigation == _navigation) ViewModel.ReportConnectionFailure(error);
        }
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    { _active = false; _navigation++; ConfigService.Saved -= OnConfigSaved; ViewModel.PropertyChanged -= OnChanged; ViewModel.Dispose(); base.OnNavigatedFrom(e); }
    private void OnConfigSaved() => UiDispatcherService.Enqueue(() => { if (_active) Refresh(); });
    private void OnChanged(object? s, PropertyChangedEventArgs e) { if (_active) Refresh(); }
    private void Refresh()
    {
        _refreshing = true;
        ProjectNameText.Text = ViewModel.ProjectName;
        var connection = I18n.Format("CloudStatus_ConnectionLine", ViewModel.CurrentConnectionSummary);
        ProjectSummary.Text = string.IsNullOrWhiteSpace(ViewModel.RemoteRoot)
            ? string.Join(Environment.NewLine, connection, ViewModel.AutomaticSummary)
            : string.Join(Environment.NewLine, connection, I18n.Format("CloudStatus_LocationLine", ViewModel.RemoteRoot), ViewModel.AutomaticSummary);
        Automatic.SelectedIndex = ViewModel.AutomaticPublicationMode;
        Automatic.IsEnabled = ViewModel.CanEdit; Bindings.Update(); _refreshing = false;
    }
    private async Task Run(Func<CancellationToken, Task> action) { await ViewModel.RunCheckAsync(action); if (_active) Refresh(); }
    private void OnConnect(object s, RoutedEventArgs e)
    {
        if (ViewModel.NeedsReauthentication) { OnReauthenticate(s, e); return; }
        NavigationService.NavigateTo("CloudSetup", new CloudSetupNavigationParameter(ViewModel.ProjectId));
    }
    private void OnReauthenticate(object s, RoutedEventArgs e)
    {
        var profile = ViewModel.BoundProfile();
        if (profile is not null) NavigationService.NavigateTo("CloudSetup",
            new CloudSetupNavigationParameter(ViewModel.ProjectId, ManageConnection: true, ProfileId: profile.Id, Reauthenticate: true));
        else ViewModel.ReportConnectionFailure(RcloneConnectionDiagnostics.CredentialFailure(CredentialFailureReason.MissingProfile, CredentialFailureStage.Initialize));
    }
    private async void OnUpdateHistory(object s, RoutedEventArgs e) => await Run(ViewModel.UpdateProjectHistoryAsync);
    private void OnHistory(object s, RoutedEventArgs e) => NavigationService.NavigateTo("History", ManagerNavigationParameter.ForConfig(ViewModel.ProjectId));
    private void OnEdit(object s, RoutedEventArgs e)
    {
        var profile = ViewModel.BoundProfile();
        if (profile is not null) NavigationService.NavigateTo("CloudSetup", new CloudSetupNavigationParameter(ViewModel.ProjectId, ManageConnection: true, ProfileId: profile.Id));
        else ViewModel.ReportConnectionFailure(RcloneConnectionDiagnostics.CredentialFailure(CredentialFailureReason.MissingProfile, CredentialFailureStage.Initialize));
    }
    private async void OnAutomatic(object s, SelectionChangedEventArgs e)
    {
        if (_refreshing || !_active || !ViewModel.CanEdit || Automatic.SelectedIndex < 0
            || Automatic.SelectedIndex == ViewModel.AutomaticPublicationMode) return;
        var mode = Automatic.SelectedIndex;
        var confirmed = mode == 0 || await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudSetup_DialogTitle"),
            I18n.GetString("CloudPublication_AutomaticConfirm"), I18n.GetString("Common_Confirm"), XamlRoot);
        if (!_active) return;
        if (confirmed)
        {
            var wasOff = ViewModel.AutomaticPublicationMode == 0;
            await Run(token => ViewModel.SetAutomaticPublicationAsync(mode, token));
            if (_active && wasOff && mode > 0 && ViewModel.AutomaticPublicationMode == mode)
                await ConfigureProjectSettingsAsync();
        }
        else Refresh();
    }
    private void OnCancelOperation(object s, RoutedEventArgs e) => ViewModel.CancelCheck();
    private async void OnLoadVersions(object s, RoutedEventArgs e) => await Run(ViewModel.LoadVersionsAsync);
    private async void OnRefresh(object s, RoutedEventArgs e) => await Run(ViewModel.RefreshJobsAsync);
    private async void OnRetry(object s, RoutedEventArgs e) => await Run(ViewModel.RetryJobsAsync);
    private async void OnCancelJob(object s, RoutedEventArgs e) => await Run(t => ViewModel.CancelSelectedJobAsync(false, t));
    private async void OnUpload(object s, RoutedEventArgs e) => await PreviewAndPublishAsync(allVersions: false);
    private async void OnBackfill(object s, RoutedEventArgs e) => await PreviewAndPublishAsync(allVersions: true);
    private async Task PreviewAndPublishAsync(bool allVersions)
    {
        CloudPublicationPlan? plan = null;
        await Run(async token => plan = await ViewModel.PreviewBackupPublicationAsync(allVersions, token));
        if (!_active || plan is null) return;
        var summary = CloudSetupViewModel.DescribeBackupPublication(plan);
        if (plan.Versions.Count == 0)
        {
            await AppDialogService.Default.ShowMessageAsync(I18n.GetString("CloudSetup_DialogTitle"), summary, XamlRoot);
            return;
        }
        if (await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudSetup_DialogTitle"), summary,
            I18n.GetString("Common_Confirm"), XamlRoot) && _active)
            await Run(token => ViewModel.QueueBackupPublicationAsync(plan, token));
    }
    private async void OnInitializeRepository(object s, RoutedEventArgs e)
        => await ConfirmTargetActionAsync("CloudPublication_InitializeConfirm", ViewModel.InitializePublicationAsync);
    private async void OnPublishCatalog(object s, RoutedEventArgs e)
        => await ConfirmTargetActionAsync("CloudPublication_CatalogConfirm", ViewModel.PublishCatalogAsync);
    private async Task ConfirmTargetActionAsync(string resource, Func<CloudJobTarget, CancellationToken, Task> action)
    {
        CloudJobTarget? target = null;
        await Run(_ => { target = ViewModel.FreezePublicationTarget(); return Task.CompletedTask; });
        if (target is null || !_active) return;
        if (await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudSetup_DialogTitle"), I18n.Format(resource, target.RemoteRoot),
            I18n.GetString("Common_Confirm"), XamlRoot) && _active) await Run(token => action(target, token));
    }
    private async void OnAbandon(object s, RoutedEventArgs e)
    {
        if (await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudJob_AbandonTitle"), I18n.GetString("CloudJob_AbandonDescription"), I18n.GetString("Common_Confirm"), XamlRoot)) await Run(t => ViewModel.CancelSelectedJobAsync(true, t));
    }
    private async void OnInitializeMissing(object s, RoutedEventArgs e)
    {
        if (await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudJob_AbandonTitle"), I18n.GetString("CloudJob_InitializeMissingDescription"), I18n.GetString("Common_Confirm"), XamlRoot)) await Run(ViewModel.InitializeMissingAdmissionAsync);
    }
    private void OnRecovery(object s, RoutedEventArgs e) => NavigationService.NavigateTo("CloudRecovery", new CloudSetupNavigationParameter(ViewModel.ProjectId, Intent: CloudSetupIntent.Recover));
}
