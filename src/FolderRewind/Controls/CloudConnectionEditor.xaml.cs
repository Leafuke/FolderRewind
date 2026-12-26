using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Controls;

public sealed partial class CloudConnectionEditor : UserControl
{
    public CloudSetupViewModel ViewModel { get; private set; } = null!;
    public string UrlLabel => I18n.GetString("CloudSetup_Url.Header");
    public string UserLabel => I18n.GetString("CloudSetup_User.Header");
    public string PasswordLabel => I18n.GetString("CloudSetup_Password.Header");
    public string ConfigLabel => I18n.GetString("CloudSetup_ConfigPath.Header");
    public string RemoteLabel => I18n.GetString("CloudSetup_Remote.Header");
    public string LocationLabel => I18n.GetString("CloudSetup_RemoteRoot.Header");
    public string OpenListExecutableLabel => I18n.GetString("OpenList_Executable.Header");
    public string OpenListServiceLabel => I18n.GetString("OpenList_ServiceUri.Header");
    public string OpenListWorkingLabel => I18n.GetString("OpenList_Working.Header");
    public string OpenListDataLabel => I18n.GetString("OpenList_Data.Header");
    public string OpenListConfigLabel => I18n.GetString("OpenList_Config.Header");
    public event EventHandler? Confirmed;
    private CancellationTokenSource? _directoryListing;
    private string _shownFailure = "";
    private Models.OpenListEnvironmentChoice _shownEnvironment;
    public CloudConnectionEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => { if (ViewModel is not null) { ViewModel.PropertyChanged -= OnChanged; ViewModel.PropertyChanged += OnChanged; Refresh(); } };
        Unloaded += (_, _) => { _directoryListing?.Cancel(); Password.Password = ""; InitialPassword.Password = ""; if (ViewModel is not null) ViewModel.PropertyChanged -= OnChanged; };
    }
    public void Attach(CloudSetupViewModel viewModel)
    { if (ViewModel is not null) ViewModel.PropertyChanged -= OnChanged; ViewModel = viewModel; ViewModel.PropertyChanged += OnChanged; Refresh(); }
    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CloudSetupViewModel.RemoteRoot) or nameof(CloudSetupViewModel.WizardStep) || ViewModel.IsBusy)
            _directoryListing?.Cancel();
        Refresh();
    }
    private void OnCredentialDraftChanged(object sender, RoutedEventArgs e)
    { if (ViewModel?.CanEditConnection == true) ViewModel.CredentialDraftChanged(); }
    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public void Refresh()
    {
        if (ViewModel is null) return;
        if (_shownEnvironment != ViewModel.EnvironmentChoice)
        { Password.Password = ""; InitialPassword.Password = ""; _shownEnvironment = ViewModel.EnvironmentChoice; }
        var step = ViewModel.WizardStep; var method = ViewModel.ConnectionMethod;
        StepTitle.Text = I18n.GetString("CloudWizard_Step" + step);
        ChoicePanel.Visibility = Show(step == 0); SavedChoice.Visibility = Show(ViewModel.HasProfiles && !ViewModel.IsReauthenticating);
        ReauthenticationPanel.Visibility = Show(ViewModel.IsReauthenticating && step < 5);
        EnvironmentPanel.Visibility = Show(step == 1 && (method != 3 || !File.Exists(ViewModel.Executable))); LocalOpenListPanel.Visibility = Show(method == 0);
        ExistingLocalPanel.Visibility = Show(ViewModel.EnvironmentChoice == Models.OpenListEnvironmentChoice.ExistingLocal);
        NewLocalPanel.Visibility = Show(ViewModel.EnvironmentChoice == Models.OpenListEnvironmentChoice.NewLocal);
        ExternalOpenListHelp.Visibility = Show(ViewModel.EnvironmentChoice == Models.OpenListEnvironmentChoice.External);
        LocalSummaryPanel.Visibility = Show(ViewModel.EnvironmentChoice is Models.OpenListEnvironmentChoice.ExistingLocal or Models.OpenListEnvironmentChoice.NewLocal);
        SavedPanel.Visibility = Show(step == 1 && method == 3);
        AccessPanel.Visibility = Show(step == 2); WebDavPanel.Visibility = Show(method < 2); RclonePanel.Visibility = Show(method == 2);
        CredentialImportHelp.Text = I18n.GetString(ViewModel.IsReauthenticating ? "CloudReauth_ImportHelp.Text" : "CloudWizard_ImportHelp.Text");
        CredentialImportButton.Content = I18n.GetString(ViewModel.IsReauthenticating ? "CloudReauth_Import.Content" : "CloudWizard_ImportNew.Content");
        OpenListAccountHelp.Visibility = ManagementButton.Visibility = Show(method == 0);
        OpenListAccountHelp.Text = I18n.GetString(ViewModel.RecoveryMode
            ? "CloudWizard_OpenListReadOnlyAccountHelp" : "CloudWizard_OpenListAccountHelp.Text");
        LocationPanel.Visibility = Show(step == 3); SuggestFolder.Visibility = Show(!ViewModel.RecoveryMode && !ViewModel.IsReauthenticating && method == 0);
        AdvancedPath.Visibility = AdvancedPathHelp.Visibility = Show(method == 2);
        RelativePath.Visibility = Show(method != 2);
        RelativePath.IsEnabled = ViewModel.CanEditConnection;
        ConfirmPanel.Visibility = Show(step == 4); ProfileFields.Visibility = Show((!ViewModel.RecoveryMode || ViewModel.IsPersistentConnection) && ViewModel.CanEditProfile);
        UploadChoices.Visibility = Show(!ViewModel.IsDraftLocationPicker && !ViewModel.RecoveryMode && ViewModel.IsProject);
        UploadVersion.Visibility = Show(ViewModel.RequestFirstUpload);
        NoVersions.Visibility = Show(ViewModel.RequestFirstUpload && !ViewModel.IsBusy && ViewModel.Versions.Count == 0);
        Advanced.Visibility = Show(step is 2 or 3 && method == 2);
        BackButton.Visibility = Show(step > 0 && step < 5); BackButton.IsEnabled = ViewModel.CanEditConnection;
        NextButton.Visibility = Show(step > 0 && step < 5); NextButton.IsEnabled = ViewModel.CanEdit;
        NextButton.Content = I18n.GetString(step == 3 ? "CloudWizard_VerifyNext" : step == 4
            ? ViewModel.RecoveryMode ? "CloudWizard_Confirm" : ViewModel.RequestFirstUpload ? "CloudLocation_SaveReview" : "CloudLocation_Save"
            : "CloudWizard_Next");
        VerificationHelp.Text = I18n.GetString(ViewModel.RecoveryMode ? "CloudWizard_ReadOnlyCheck" : "CloudWizard_WriteCheck");
        Status.Message = ViewModel.Message; Status.IsOpen = ViewModel.HasMessage;
        Status.Severity = (InfoBarSeverity)ViewModel.MessageSeverity;
        RepairButton.Visibility = Show(ViewModel.HasRepair && CloudFailurePresentation.OffersInlineRepair(ViewModel.FailureKind));
        RepairButton.Content = I18n.GetString(ViewModel.FailureKind == "Tool" ? "CloudSetup_PickExecutable.Content"
            : ViewModel.FailureKind == "Connection" ? ViewModel.HasEditableProfile ? "CloudReauth_Action.Content" : "CloudConnection_Rebuild.Content" : "CloudRepair_Action.Content");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RepairButton, (string)RepairButton.Content);
        Bindings.Update();
        if (ViewModel.IsBusy) _shownFailure = "";
        else if (ViewModel.HasRepair && Status.IsOpen && _shownFailure != ViewModel.Message)
        {
            _shownFailure = ViewModel.Message;
            DispatcherQueue.TryEnqueue(() => Status.StartBringIntoView());
        }
    }
    private async Task Run(Func<CancellationToken, Task> action, CloudCheckIntent intent = CloudCheckIntent.UseCurrentCredential)
    { await ViewModel.RunCheckAsync(action, intent); Refresh(); }
    private void OnChoose(object sender, RoutedEventArgs e) { ViewModel.StartMethod(int.Parse((string)((Button)sender).Tag)); Refresh(); }
    private void OnBack(object sender, RoutedEventArgs e) { ViewModel.GoBackWizard(); Refresh(); }
    private async void OnNext(object sender, RoutedEventArgs e)
    {
        if (ViewModel.WizardStep == 4) { Confirmed?.Invoke(this, EventArgs.Empty); return; }
        var previousStep = ViewModel.WizardStep;
        var intent = ViewModel.WizardStep is 1 or 2 && ViewModel.ConnectionMethod < 3
            ? CloudCheckIntent.PrepareReplacement : CloudCheckIntent.UseCurrentCredential;
        await Run(async token =>
        {
            switch (ViewModel.WizardStep)
            {
                case 1:
                    await ViewModel.RequireEnvironmentReadyAsync(token);
                    if (ViewModel.ConnectionMethod == 3)
                    {
                        if (ViewModel.SelectedProfileIndex < 0) throw new InvalidOperationException(I18n.GetString("CloudConnections_SelectFirst"));
                        ViewModel.RequireAccessConfiguration(); ViewModel.WizardStep = 3;
                    }
                    else ViewModel.WizardStep = 2;
                    break;
                case 2:
                    await ViewModel.VerifyRcloneAsync(token);
                    if (ViewModel.ConnectionMethod < 2)
                    {
                        await ViewModel.CreateWebDavAsync(ViewModel.WebDavUrl, ViewModel.WebDavUser, Password.Password, token, AllowInsecure.IsChecked == true);
                        Password.Password = "";
                    }
                    else ViewModel.RequireAccessConfiguration();
                    ViewModel.WizardStep = 3;
                    break;
                case 3:
                    await ViewModel.ValidateReauthenticationTargetAsync(token);
                    if (ViewModel.RecoveryMode)
                    {
                        if (await ViewModel.TryUseCachedRecoveryLocationAsync(token)) break;
                        await ViewModel.BrowseAsync(token);
                    }
                    else { await ViewModel.VerifyWriteAsync(token); if (!ViewModel.HasCurrentWriteEvidence) return; }
                    ViewModel.AcceptLocation();
                    if (ViewModel.IsProject && !ViewModel.RecoveryMode && ViewModel.RequestFirstUpload)
                        await ViewModel.LoadVersionsAsync(token);
                    break;
            }
        }, intent);
        if (ViewModel.WizardStep == 3 && ViewModel.ConnectionMethod != 2 && ViewModel.CanEdit && previousStep is 1 or 2)
            await ListDirectoryOnEntryAsync();
    }
    private async Task ListDirectoryOnEntryAsync()
    {
        _directoryListing?.Cancel();
        using var request = new CancellationTokenSource();
        _directoryListing = request;
        try { await ViewModel.BrowseAsync(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { if (!request.IsCancellationRequested) ViewModel.ReportConnectionFailure(error); }
        finally { if (ReferenceEquals(_directoryListing, request)) _directoryListing = null; }
    }
    private async void OnFirstUploadChecked(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.IsProject == true && ViewModel.WizardStep == 4 && ViewModel.CanEdit)
        {
            ViewModel.RequestFirstUpload = true;
            await Run(ViewModel.LoadVersionsAsync);
        }
    }
    private async void OnPrepareRclone(object s, RoutedEventArgs e) => await Run(t => ViewModel.PrepareToolsAsync(false, t), CloudCheckIntent.PrepareReplacement);
    private async void OnPrepareOpenList(object s, RoutedEventArgs e) => await Run(t => ViewModel.PrepareToolsAsync(true, t), CloudCheckIntent.PrepareReplacement);
    private void OnCreateSeparate(object s, RoutedEventArgs e) { ViewModel.CreateSeparateConnection(); Refresh(); }
    private async void OnRecognizeLocalConfig(object s, RoutedEventArgs e) => await Run(async token =>
    {
        var path = await MainWindowService.PickFilePathAsync("FolderRewind.CloudSetup.OpenListConfig", [".json"], MainWindowService.SuggestedPickerLocation.ComputerFolder);
        if (path is not null) await ViewModel.LocalEnvironment.InspectConfigurationAsync(path, token);
    }, CloudCheckIntent.PrepareReplacement);
    private Task<bool> ConfirmLocalAuthorization(Models.OpenListRuntimeSettings draft)
        => AppDialogService.Default.ConfirmAsync(I18n.GetString("OpenList_AuthorizationTitle"),
            I18n.Format("OpenList_AuthorizationDescription", draft.ExecutablePath, draft.WorkingDirectory, draft.DataDirectory, draft.ConfigFilePath, draft.ServiceBaseUri),
            I18n.GetString("Common_Confirm"), XamlRoot);
    private async void OnSaveLocalEnvironment(object s, RoutedEventArgs e) => await Run(t => ViewModel.LocalEnvironment.SaveAsync(ConfirmLocalAuthorization, t), CloudCheckIntent.PrepareReplacement);
    private async void OnCheckLocalEnvironment(object s, RoutedEventArgs e) => await Run(ViewModel.LocalEnvironment.CheckAsync, CloudCheckIntent.PrepareReplacement);
    private async void OnReloadLocalEnvironment(object s, RoutedEventArgs e)
    {
        if (!ViewModel.LocalEnvironment.HasEdits || await AppDialogService.Default.ConfirmAsync(I18n.GetString("OpenList_Reload.Content"),
            I18n.GetString("OpenList_ReloadConfirm"), I18n.GetString("Common_Confirm"), XamlRoot)) ViewModel.LocalEnvironment.Reload();
    }
    private async void OnInitialize(object s, RoutedEventArgs e)
    {
        var password = InitialPassword.Password;
        try { await Run(t => ViewModel.InitializeOpenListAsync(password, double.IsNaN(Port.Value) ? 0 : (int)Port.Value, t), CloudCheckIntent.PrepareReplacement); }
        finally { InitialPassword.Password = ""; }
    }
    private async void OnAuthorizeStart(object s, RoutedEventArgs e)
    {
        await Run(async token =>
        {
            var draft = ViewModel.LocalOpenListDraft;
            var expected = ConfigSnapshotMapper.Copy(ConfigService.CurrentConfig.GlobalSettings.OpenListRuntime);
            if (await ConfirmLocalAuthorization(draft)) await ViewModel.AuthorizeAndStartOpenListAsync(draft, expected, token);
        }, CloudCheckIntent.PrepareReplacement);
    }
    private void OnEnvironmentSettings(object s, RoutedEventArgs e) => NavigationService.NavigateTo("Settings", NavigationService.SettingsOpenListTarget);
    private async void OnPickExecutable(object s, RoutedEventArgs e) => await Run(async t =>
    { var path = await MainWindowService.PickFilePathAsync("FolderRewind.CloudSetup.Executable", [".exe"], MainWindowService.SuggestedPickerLocation.ComputerFolder); if (path is not null) ViewModel.Executable = path; }, CloudCheckIntent.PrepareReplacement);
    private async void OnPickConfig(object s, RoutedEventArgs e) => await Run(async t =>
    { var path = await MainWindowService.PickFilePathAsync("FolderRewind.CloudSetup.Config", [".conf", "*"], MainWindowService.SuggestedPickerLocation.ComputerFolder); if (path is not null) { ViewModel.ConfigPath = path; ViewModel.LoadRemotes(); } }, CloudCheckIntent.PrepareReplacement);
    private async void OnDetectConfig(object s, RoutedEventArgs e) => await Run(ViewModel.DetectConfigurationAsync, CloudCheckIntent.PrepareReplacement);
    private async void OnListRemotes(object s, RoutedEventArgs e) => await Run(t => { ViewModel.LoadRemotes(); return Task.CompletedTask; }, CloudCheckIntent.PrepareReplacement);
    private async void OnReuseCredentials(object s, RoutedEventArgs e) => await Run(t => { ViewModel.ReuseManagedCredentials(); return Task.CompletedTask; }, CloudCheckIntent.PrepareReplacement);
    private async void OnImportNew(object s, RoutedEventArgs e)
    {
        if (await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudSetup_DialogTitle"),
            I18n.GetString(ViewModel.IsReauthenticating ? "CloudReauth_ImportHelp.Text" : "CloudWizard_ImportHelp.Text"),
            I18n.GetString("Common_Confirm"), XamlRoot)) await Run(ViewModel.ImportManagedAsync, CloudCheckIntent.PrepareReplacement);
    }
    private async void OnBrowse(object s, RoutedEventArgs e) => await Run(ViewModel.BrowseAsync);
    private async void OnBrowseMore(object s, RoutedEventArgs e) => await Run(ViewModel.BrowseMoreAsync);
    private async void OnParent(object s, RoutedEventArgs e) { if (!ViewModel.CanEdit) return; ViewModel.RemoteRoot = CloudRemotePath.Parent(ViewModel.RemoteRoot); await Run(ViewModel.BrowseAsync); }
    private async void OnDirectory(object s, ItemClickEventArgs e) { if (!ViewModel.CanEdit) return; ViewModel.EnterDirectory((string)e.ClickedItem); await Run(ViewModel.BrowseAsync); }
    private void OnSuggestFolder(object s, RoutedEventArgs e) { ViewModel.RemoteRoot = CloudRemotePath.Append(ViewModel.RemoteRoot, "FolderRewind"); Refresh(); }
    private void OnManagement(object s, RoutedEventArgs e)
    {
        try
        {
            var uri = RcloneConnectionService.ValidateWebDavUrl(ViewModel.WebDavUrl, AllowInsecure.IsChecked == true);
            var builder = new UriBuilder(uri); if (builder.Path.TrimEnd('/').EndsWith("/dav", StringComparison.OrdinalIgnoreCase)) builder.Path = builder.Path.TrimEnd('/')[..^4] + "/";
            ShellPathService.TryOpenPath(builder.Uri.AbsoluteUri, out _);
        }
        catch (Exception ex) { ViewModel.Message = CloudCommandSecurity.Redact(ex.Message); Refresh(); }
    }
    private void OnRepair(object s, RoutedEventArgs e)
    {
        if (!ViewModel.CanEdit || !CloudFailurePresentation.OffersInlineRepair(ViewModel.FailureKind)) return;
        if (ViewModel.FailureKind == "Connection" && ViewModel.HasEditableProfile)
        { ViewModel.BeginReauthentication(); Refresh(); return; }
        if (ViewModel.FailureKind == "Tool") { ViewModel.WizardStep = 1; Refresh(); OnPickExecutable(s, e); }
        else if (ViewModel.FailureKind == "Offline" && ViewModel.DependsOnOpenList) OnEnvironmentSettings(s, e);
        else { ViewModel.WizardStep = ViewModel.ConnectionMethod == 3 ? 1 : 2; Refresh(); }
    }
    private void OnCancelCheck(object s, RoutedEventArgs e) => ViewModel.SuspendChecks();
}
