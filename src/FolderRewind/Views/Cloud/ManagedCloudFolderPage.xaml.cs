using FolderRewind.Models;
using FolderRewind.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace FolderRewind.Views;

public sealed partial class ManagedCloudFolderPage : Page
{
    private ManagedCloudFolderRequest? _request;
    private ManagedFolderCloudTransfer? _transfer;
    private ManagedFolderDownload? _changes;
    private FolderTransferOffer? _offer;
    private string? _parent;
    private CancellationTokenSource? _previewCancellation;
    private ManagedFolderTransferRun? _run;
    private Guid? _retry;
    private bool _active;
    public ManagedCloudFolderPage() => InitializeComponent();
    private bool Upload => _request?.Upload == true;
    private bool InPlace => !Upload && Destination.SelectedIndex == 0;
    private string DestinationPath => Upload || InPlace ? _transfer!.Source.Path :
        _parent is null ? "" : Path.Combine(_parent, NewName.Text);
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _active = true;
        try
        {
            _request = (ManagedCloudFolderRequest)e.Parameter;
            _transfer = new(_request);
            var source = _transfer.Source;
            var active = ManagedFolderTransferRun.Find(_request);
            var job = active?.Job ?? (_request.Job is { } id ? ManagedFolderCloudTransfer.Find(id) : null);
            _retry = job?.Id;
            var mapping = job?.Location ?? _transfer.LastLocation;
            TitleText.Text = I18n.GetString(Upload ? "ManagedFolder_UploadTitle" : "ManagedFolder_DownloadTitle");
            SourceText.Text = _transfer.Project.Name + "  ·  " + source.DisplayName + "\n" + source.Path;
            Run.Content = I18n.GetString(Upload ? "ManagedFolder_Upload" : "ManagedFolder_Download");
            Cancel.Content = I18n.GetString("Common_Cancel");
            var targets = _transfer.Targets().ToArray();
            Target.ItemsSource = targets;
            Target.SelectedItem = targets.FirstOrDefault(t => t.Profile.Id == mapping?.ProfileId && t.Root == mapping.Root && t.Profile.ProfileRevision == mapping.Revision)
                ?? (job is null ? targets.FirstOrDefault(t => t.Profile.Id == _transfer.Project.Cloud.ConnectionProfileId) ?? targets.FirstOrDefault() : null);
            CloudDirectory.Text = mapping is not null && Target.SelectedItem is ManagedFolderTarget t && t.Location(mapping.Directory) == mapping
                ? mapping.Directory : _transfer.DefaultDirectory;
            NewName.Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(source.Path));
            if (job is not null && !Upload && job.Destination != job.Source)
            { Destination.SelectedIndex = 1; _parent = Path.GetDirectoryName(job.Destination); NewName.Text = Path.GetFileName(job.Destination); }
            Destination.Visibility = Preview.Visibility = Upload ? Visibility.Collapsed : Visibility.Visible;
            ChooseLocation.Visibility = targets.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Reset();
            if (active is not null) AttachRun(active);
        }
        catch (Exception error) { Status.Text = CloudCommandSecurity.Redact(error.Message); Run.IsEnabled = Preview.IsEnabled = false; }
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _active = false;
        _previewCancellation?.Cancel();
        DetachRun();
        base.OnNavigatedFrom(e);
    }
    private void OnSettings(object sender, RoutedEventArgs e)
    { if (_request is not null) NavigationService.NavigateTo("ConfigSettings", new ConfigSettingsNavigationParameter(_request.ProjectId, "Cloud")); }
    private void OnTargetChanged(object sender, SelectionChangedEventArgs e) => Reset();
    private void OnDirectoryChanged(object sender, TextChangedEventArgs e) => Reset();
    private void OnDestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PickNew is null) return;
        PickNew.Visibility = NewName.Visibility = !Upload && !InPlace ? Visibility.Visible : Visibility.Collapsed;
        Reset();
    }
    private async void OnPickParent(object sender, RoutedEventArgs e)
    {
        var path = await MainWindowService.PickFolderPathAsync("FolderRewind.CloudFolder.Download");
        if (path is not null) { _parent = path; Reset(); }
    }
    private void Reset()
    {
        if (Run is null || _transfer is null || _previewCancellation is not null || _run is not null) return;
        _offer = null; _changes = null;
        if (_request?.Job is null) _retry = null;
        var target = Target.SelectedItem as ManagedFolderTarget;
        string remote = "";
        try
        {
            if (target is not null) remote = FolderTransferService.OrdinaryPath(target.Root, CloudDirectory.Text);
            if (!Upload && !InPlace) FolderTransferManifest.RequireName(NewName.Text);
        }
        catch (InvalidDataException) { remote = ""; }
        Run.IsEnabled = Upload && remote.Length != 0;
        Preview.IsEnabled = !Upload && remote.Length != 0 && DestinationPath.Length != 0;
        Paths.Text = remote.Length == 0 ? "" : Upload ? I18n.Format("ManagedFolder_RemotePath", remote) :
            I18n.Format("ManagedFolder_PathPair", remote, DestinationPath);
        Status.Text = target is null ? I18n.GetString("ManagedFolder_NeedLocation") : Upload ? I18n.GetString("ManagedFolder_Overwrite") : "";
    }
    private async void OnPreview(object sender, RoutedEventArgs e)
    {
        if (_transfer is null || _previewCancellation is not null || _run is not null || Target.SelectedItem is not ManagedFolderTarget target) return;
        var directory = CloudDirectory.Text;
        using var preview = new CancellationTokenSource();
        _previewCancellation = preview;
        Inputs.IsEnabled = Run.IsEnabled = false;
        _changes = null;
        _offer = null;
        Cancel.Visibility = Visibility.Visible;
        Status.Text = I18n.GetString("ManagedFolder_Working");
        try
        {
            var result = await _transfer.PreviewAsync(target, directory, InPlace, preview.Token);
            if (!_active || preview.IsCancellationRequested) return;
            (_changes, _offer) = result;
            Status.Text = _changes is null ? I18n.Format("FolderTransfer_Summary", _offer.Manifest.Name, _offer.Manifest.Entries.Count(x => !x.Directory), _offer.Manifest.TotalBytes) :
                I18n.Format("ManagedFolder_Diff", _changes.Added, _changes.Replaced, _changes.Retained);
        }
        catch (OperationCanceledException) when (preview.IsCancellationRequested) { if (_active) Status.Text = I18n.GetString("Common_Canceled"); }
        catch (Exception error) { if (_active) Status.Text = CloudCommandSecurity.Redact(error.Message); }
        finally
        {
            _previewCancellation = null;
            if (_active)
            {
                Inputs.IsEnabled = true;
                Cancel.Visibility = Visibility.Collapsed;
                Run.IsEnabled = _offer is not null;
            }
        }
    }
    private async void OnRun(object sender, RoutedEventArgs e)
    {
        if (_run is not null || _previewCancellation is not null || _transfer is null || _request is null || Target.SelectedItem is not ManagedFolderTarget target) return;
        var directory = CloudDirectory.Text;
        var destination = DestinationPath;
        var project = _transfer.Project;
        var encrypted = project.IsEncrypted;
        var sourcePath = _transfer.Source.Path;
        var revision = project.ConfigRevision;
        var warning = Upload ? I18n.GetString("ManagedFolder_Overwrite") : Status.Text;
        if (encrypted) warning += "\n" + I18n.GetString("ManagedFolder_PlainFiles");
        if (!await AppDialogService.Default.ConfirmAsync(TitleText.Text, SourceText.Text + "\n" + Paths.Text + "\n\n" + warning, (string)Run.Content, XamlRoot) || !_active) return;
        if (encrypted)
        {
            var password = await new HistoryInteractionService(() => XamlRoot).RequestTextAsync(TitleText.Text, I18n.GetString("ManagedFolder_ExistingPassword"), isPassword: true);
            if (password is null) return;
            try
            {
                var valid = EncryptionService.RetrievePassword(project.Id) is not null
                    ? EncryptionService.VerifyPassword(project.Id, password)
                    : await BackupPasswordPreparationService.VerifyAndStoreAsync(ConfigSnapshotMapper.Copy(project), password);
                if (!valid) { Status.Text = I18n.GetString("ManagedFolder_Password"); return; }
            }
            catch (Exception error) { Status.Text = CloudCommandSecurity.Redact(error.Message); return; }
        }
        if (!_active) return;
        var job = new ManagedFolderJob(_retry ?? Guid.NewGuid(), _request with { Job = null }, target.Location(directory), sourcePath, destination, DateTimeOffset.UtcNow, "running", "")
            { ProjectRevision = revision, Encrypted = encrypted };
        if (_retry is { } id && ManagedFolderCloudTransfer.Find(id) is { } old &&
            (old.Location != job.Location || old.Source != job.Source || old.Destination != job.Destination))
        { Status.Text = I18n.GetString("CloudSetup_ConnectionChanged"); return; }
        try
        {
            AttachRun(ManagedFolderTransferRun.Start(job, target, _changes, _offer));
        }
        catch (Exception error) { Status.Text = CloudCommandSecurity.Redact(error.Message); }
    }

    private void AttachRun(ManagedFolderTransferRun run)
    {
        DetachRun();
        _run = run;
        run.Item.PropertyChanged += OnRunChanged;
        Inputs.IsEnabled = Run.IsEnabled = false;
        Cancel.Visibility = TransferProgress.Visibility = Visibility.Visible;
        ShowRun();
    }

    private void OnRunChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BackupTask.Status) or nameof(BackupTask.ProgressText) or nameof(BackupTask.IsCompleted)
            or nameof(BackupTask.CanCancelFolderTransfer)) ShowRun();
    }

    private void ShowRun()
    {
        if (_run is not { } run) return;
        var task = run.Item;
        if (task.IsCompleted)
        {
            DetachRun();
            Reset();
            _retry = task.IsSuccess ? null : run.Job.Id;
            Status.Text = task.ErrorMessage.Length > 0 ? task.ErrorMessage : task.Status;
            return;
        }
        Cancel.IsEnabled = task.CanCancelFolderTransfer;
        TransferProgress.IsIndeterminate = task.IsIndeterminate;
        TransferProgress.Value = task.Progress;
        Status.Text = task.Status;
    }

    private void DetachRun()
    {
        if (_run is null) return;
        _run.Item.PropertyChanged -= OnRunChanged;
        _run = null;
        Inputs.IsEnabled = Cancel.IsEnabled = true;
        Cancel.Visibility = TransferProgress.Visibility = Visibility.Collapsed;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _run?.Cancel();
        _previewCancellation?.Cancel();
    }
}
