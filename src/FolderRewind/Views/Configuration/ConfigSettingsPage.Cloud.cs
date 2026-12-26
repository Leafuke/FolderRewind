using FolderRewind.Controls;
using FolderRewind.History.Application;
using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class ConfigSettingsPage
{
    private TaskCompletionSource<bool>? _endLocationEditor;
    private async void OnCloudSetup(object sender, RoutedEventArgs e)
    {
        if (_showingChild) return;
        _showingChild = true;
        try
        {
            var profiles = ConfigService.CurrentConfig.CloudConnections.Where(p => p.Scope == CloudConnectionScope.Shared || p.OwnerProjectId == Config.Id).ToArray();
            if (profiles.Length > 0)
            {
                var choices = new ComboBox { ItemsSource = profiles, DisplayMemberPath = nameof(CloudConnectionProfile.DisplayName),
                    HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = Math.Max(0, Array.FindIndex(profiles, p => p.Id == Config.Cloud.ConnectionProfileId)) };
                AutomationProperties.SetAutomationId(choices, "ProjectCloudSavedConnection");
                var path = new TextBlock { TextWrapping = TextWrapping.Wrap };
                string Root(CloudConnectionProfile p) => p.Id == Config.Cloud.ConnectionProfileId ? ViewModel.CloudRemoteBasePathText :
                    p.VerificationEvidence.Split('|', 2).LastOrDefault(v => v.StartsWith(p.RemoteName + ":", StringComparison.Ordinal)) ?? p.RemoteName + ":";
                void Update() => path.Text = choices.SelectedItem is CloudConnectionProfile p ? Root(p) : "";
                choices.SelectionChanged += (_, _) => Update(); Update();
                var panel = new StackPanel { Spacing = 12 }; panel.Children.Add(choices); panel.Children.Add(path);
                var dialog = new ContentDialog { Title = I18n.GetString("ProjectCloud_LocationDialog"), Content = panel,
                    PrimaryButtonText = I18n.GetString("ProjectCloud_Use"), SecondaryButtonText = I18n.GetString("ProjectCloud_MoreConnections"), CloseButtonText = I18n.GetString("Common_Cancel") };
                var result = await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot);
                if (result == ContentDialogResult.None) return;
                if (result == ContentDialogResult.Primary && choices.SelectedItem is CloudConnectionProfile profile)
                {
                    var root = Root(profile);
                    var read = CloudConnectionResolver.VerifiedAccessEvidence(profile, root, false);
                    var write = CloudConnectionResolver.VerifiedAccessEvidence(profile, root, true);
                    if (profile.Id == Config.Cloud.ConnectionProfileId && root == ViewModel.CloudRemoteBasePathText)
                    { if (read.Length == 0) read = Config.Cloud.ReadableEvidence; if (write.Length == 0) write = Config.Cloud.WritableEvidence; }
                    if (read.Length != 0 || write.Length != 0)
                    {
                        var request = new CloudSetupSaveRequest(profile, Config.Id, root, read, write, Config.ConfigRevision);
                        var saved = await new CloudSetupPersistence(projectDraft: Config.Cloud).BindProjectAsync(request, default);
                        if (!saved.Success) throw saved.Error ?? new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
                        return;
                    }
                }
            }
            await ShowConnectionEditorAsync();
        }
        catch (Exception error) { NotificationService.ShowError(CloudCommandSecurity.Redact(error.Message)); }
        finally { _showingChild = false; ViewModel.RefreshCloudUi(); ViewModel.RefreshDraftState(true); Bindings.Update(); }
    }

    private async Task ShowConnectionEditorAsync()
    {
        using var model = new CloudSetupViewModel(Config.Cloud);
        var result = await model.InitializeWithResultAsync(Config.Id);
        if (result is CloudSetupInitializationState.TargetUnavailable or CloudSetupInitializationState.Canceled) throw new InvalidOperationException(model.Message);
        if (!IsLoaded) return;
        var editor = new CloudConnectionEditor();
        model.ActivateEnvironment();
        var readOnly = new CheckBox { Content = I18n.GetString("ProjectCloud_ReadOnly") };
        model.PropertyChanged += (_, _) => readOnly.IsEnabled = model.WizardStep == 0;
        readOnly.Checked += (_, _) => { model.RecoveryMode = true; editor.Refresh(); };
        readOnly.Unchecked += (_, _) => { model.RecoveryMode = false; editor.Refresh(); };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(CloudProjectSettingsDialogs.SettingsText(I18n.GetString("ProjectCloud_CredentialHint")));
        panel.Children.Add(readOnly); panel.Children.Add(editor);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _endLocationEditor = completion;
        var back = new Button { Content = I18n.GetString("Common_Cancel") };
        AutomationProperties.SetAutomationId(back, "ProjectCloudCancelLocation");
        back.Click += (_, _) => { model.CancelCheck(); completion.TrySetResult(false); };
        panel.Children.Add(back);
        editor.Attach(model);
        editor.Confirmed += async (_, _) =>
        {
            if (model.IsBusy) return;
            await model.RunCheckAsync(model.SaveAsync);
            if (model.LastSaveResult?.Success == true) completion.TrySetResult(true);
        };
        CloudLocationEditorHost.Content = panel;
        CloudSettingsSections.Visibility = Visibility.Collapsed;
        CloudLocationEditorHost.Visibility = Visibility.Visible;
        try { await completion.Task; }
        finally
        {
            _endLocationEditor = null;
            CloudLocationEditorHost.Content = null;
            CloudLocationEditorHost.Visibility = Visibility.Collapsed;
            CloudSettingsSections.Visibility = Visibility.Visible;
        }
    }

    private async void OnChoosePortable(object sender, RoutedEventArgs e)
    {
        try
        {
            var options = ViewModel.GetPortableFields();
            var panel = new StackPanel { Spacing = 6 };
            var fields = Enum.GetValues<ProjectSettingsFields>().Where(f => f != ProjectSettingsFields.None)
                .Select(f => (Field: f, Box: new CheckBox { Content = ProjectSettingsReviewService.Label(f), IsChecked = options.Fields.HasFlag(f) })).ToArray();
            foreach (var row in fields) { panel.Children.Add(row.Box); AutomationProperties.SetAutomationId(row.Box, "CloudProjectSettingsConsent_" + row.Field); }
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(details);
            ProjectSettingsFields Selected() => fields.Where(x => x.Box.IsChecked == true).Aggregate(ProjectSettingsFields.None, (a, b) => a | b.Field);
            void Preview() => details.Text = ProjectSettingsProjection.Read(Config, Selected()).Content is { } content
                ? string.Join("\n", ProjectSettingsReviewService.Describe(content).Select(row => row.Value)) : "";
            foreach (var row in fields) { row.Box.Checked += (_, _) => Preview(); row.Box.Unchecked += (_, _) => Preview(); }
            Preview();
            var dialog = new ContentDialog { Title = I18n.GetString("CloudProjectSettings_Title"), Content = new ScrollViewer { Content = panel, MaxHeight = 440 },
                PrimaryButtonText = I18n.GetString("Common_Confirm"), CloseButtonText = I18n.GetString("Common_Cancel") };
            if (await AppDialogService.Default.ShowCustomAsync(dialog, XamlRoot) == ContentDialogResult.Primary)
                ViewModel.StagePortable(options.Key, Selected());
        }
        catch (Exception error) { NotificationService.ShowError(CloudCommandSecurity.Redact(error.Message)); }
    }

    private async void OnBrowsePortable(object sender, RoutedEventArgs e)
    {
        try
        {
            using var connection = CloudSetupViewModel.SettingsConnection(Config, out var profile);
            var target = CloudRepositoryDiscoveryTarget.FromConnection(connection, profile.Id, profile.ProfileRevision);
            using var access = await OpenListRuntimeService.AcquireForConnectionAsync(profile.DependsOnLocalOpenList, default);
            var observed = await ProjectSettingsReviewService.BrowseAsync(new(Config.Id), target, connection, default);
            if (await CloudProjectSettingsDialogs.ChooseAsync(observed, XamlRoot) is not { } selection) return;
            var review = ProjectSettingsReviewService.Review(Config, observed, selection.SnapshotId);
            var choices = await CloudProjectSettingsDialogs.ChooseChangesAsync(review, XamlRoot);
            if (choices.Length == 0) return;
            await ProjectSettingsReviewService.ApplyAsync(review, choices, connection, default, Config);
            ViewModel.Rebind(Config); ViewModel.RefreshDraftState(true); Bindings.Update();
        }
        catch (Exception error) { NotificationService.ShowError(CloudCommandSecurity.Redact(error.Message)); }
    }

    private async void OnCloudAdvancedExpanded(object sender, object args)
    {
        if (MissingJournalRepair is null || !ViewModel.IsVersionHistory) return;
        var id = Config.Id;
        var path = System.IO.Path.Combine(FolderRewind.History.Storage.HistoryRepositoryPaths.ForConfigDirectory(ConfigService.ConfigDirectory, new(id)).LocalStateRoot, "cloud-jobs.json");
        var missing = await Task.Run(() => !System.IO.File.Exists(path) && System.IO.File.Exists(path + ".required"));
        if (IsLoaded && id == Config.Id) MissingJournalRepair.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void OnRepairCloudTasks(object sender, RoutedEventArgs e)
    {
        try
        {
            var current = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == Config.Id);
            var target = CloudSyncService.RequirePublicationTarget(current);
            if (ViewModel.HasUnsavedChanges) throw new InvalidOperationException(I18n.GetString("ProjectCloud_SaveBeforeRepair"));
            if (!await AppDialogService.Default.ConfirmAsync(I18n.GetString("CloudJob_InitializeMissingTitle"),
                I18n.GetString("CloudJob_InitializeMissingDescription"), I18n.GetString("Common_Confirm"), XamlRoot)) return;
            await using var gate = await NativeHistoryConfigurationOperationGate.EnterAsync(current.Id, default);
            if (!ReferenceEquals(current, ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == current.Id)) || CloudSyncService.RequirePublicationTarget(current) != target)
                throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
            await CloudSyncService.InitializeMissingCloudAdmissionAsync(current, default);
            MissingJournalRepair.Visibility = Visibility.Collapsed;
        }
        catch (Exception error) { NotificationService.ShowError(CloudCommandSecurity.Redact(error.Message)); }
    }

    private async void OnRetryPortable(object sender, RoutedEventArgs e)
    {
        try
        {
            var current = ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == Config.Id);
            if (current.Cloud.ConnectionProfileId != Config.Cloud.ConnectionProfileId || current.Cloud.RemotePathSuffix != Config.Cloud.RemotePathSuffix)
                throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(current, default);
            await ProjectSettingsPublicationService.ResumeAsync(runtime, current, default);
        }
        catch (Exception error) { NotificationService.ShowError(CloudCommandSecurity.Redact(error.Message)); }
    }
}
