using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class FolderTransferPage : Page
{
    private readonly FolderTransferViewModel _model = new();
    private CancellationTokenSource? _active;
    private sealed record Choice<T>(T Value, string Label) { public override string ToString() => Label; }

    public FolderTransferPage() => InitializeComponent();
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Connections.ItemsSource = _model.Profiles.ToArray();
        Connections.SelectedIndex = 0;
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e) { _active?.Cancel(); base.OnNavigatedFrom(e); }
    private void OnDirection(SelectorBar sender, SelectorBarSelectionChangedEventArgs e)
    {
        if (SendPanel is null || ReceivePanel is null) return;
        var send = sender.SelectedItem == sender.Items[0];
        SendPanel.Visibility = send ? Visibility.Visible : Visibility.Collapsed;
        ReceivePanel.Visibility = send ? Visibility.Collapsed : Visibility.Visible;
    }
    private void OnConnections(object sender, RoutedEventArgs e) => NavigationService.NavigateTo("CloudConnections");
    private void OnCancel(object sender, RoutedEventArgs e) => _active?.Cancel();
    private void OnConnection(object sender, SelectionChangedEventArgs e)
    {
        _model.Select(Connections.SelectedItem as CloudConnectionProfile);
        RootText.Text = _model.RemoteRoot;
        Deliveries.ItemsSource = null;
        Status.Text = "";
        RefreshPending();
    }
    private void RefreshPending()
    {
        var selected = _model.Send?.Id;
        var choices = _model.Pending.Select(job => new Choice<FolderTransferSend>(job, Path.GetFileName(job.Source) + " · " + job.Id.ToString("N")[..8])).ToArray();
        Pending.ItemsSource = choices;
        Pending.SelectedItem = choices.FirstOrDefault(c => c.Value.Id == selected);
    }
    private void OnPending(object sender, SelectionChangedEventArgs e)
    {
        _model.SelectPending((Pending.SelectedItem as Choice<FolderTransferSend>)?.Value);
        Publish.IsEnabled = _model.Send is not null;
    }
    private void OnPlainChanged(object sender, TextChangedEventArgs e) { if (Deliveries is not null) Deliveries.ItemsSource = null; }
    private void OnOffer(object sender, SelectionChangedEventArgs e)
    {
        _model.Offer = (Deliveries.SelectedItem as Choice<FolderTransferOffer>)?.Value;
        NewName.Text = _model.Offer?.Manifest.Name ?? "";
        Receive.IsEnabled = _model.Offer is not null;
    }
    private static string Describe(FolderTransferManifest m) => I18n.Format("FolderTransfer_Summary", m.Name, m.Entries.Count(e => !e.Directory), m.TotalBytes);
    private async void OnPrepare(object sender, RoutedEventArgs e)
    {
        var source = await MainWindowService.PickFolderPathAsync("FolderRewind.Transfer.Send");
        if (source is null) return;
        await RunAsync("FolderTransfer_Preparing", async token =>
        {
            var manifest = await _model.PrepareAsync(source, token);
            RefreshPending();
            return Describe(manifest);
        });
    }
    private async void OnPublish(object sender, RoutedEventArgs e) =>
        await RunAsync("FolderTransfer_Publishing", async token =>
        {
            await _model.PublishAsync(token);
            RefreshPending();
            return I18n.GetString("FolderTransfer_Published");
        });
    private async void OnBrowse(object sender, RoutedEventArgs e) =>
        await RunAsync("FolderTransfer_Browsing", async token =>
        {
            var offers = await _model.BrowseAsync(PlainFolder.Text.Trim(), token);
            Deliveries.ItemsSource = offers.Select(o => new Choice<FolderTransferOffer>(o, Describe(o.Manifest) + " · " + o.Manifest.TransferId.ToString("N")[..8])).ToArray();
            Deliveries.SelectedIndex = 0;
            return offers.Count == 0 ? I18n.GetString("FolderTransfer_NoOffers") : I18n.GetString(
                offers[0].OrdinaryRoot is null ? "FolderTransfer_ManifestVerified" : "FolderTransfer_NoSenderDigest");
        });
    private async void OnReceive(object sender, RoutedEventArgs e)
    {
        var parent = await MainWindowService.PickFolderPathAsync("FolderRewind.Transfer.Receive");
        if (parent is null) return;
        await RunAsync("FolderTransfer_Receiving", async token =>
        {
            FolderTransferManifest.RequireName(NewName.Text);
            var dest = Path.Combine(parent, NewName.Text);
            await _model.ReceiveAsync(dest, token);
            return I18n.Format("FolderTransfer_Received", dest);
        });
    }
    private async Task RunAsync(string label, Func<CancellationToken, Task<string>> action)
    {
        if (_active is not null) return;
        using var cancellation = new CancellationTokenSource();
        _active = cancellation;
        Inputs.IsEnabled = false;
        Cancel.IsEnabled = true;
        var task = new BackupTask { Kind = BackupTaskKind.Cloud, FolderName = I18n.GetString(label), IsIndeterminate = true };
        BackupService.ActiveTasks.Insert(0, task);
        Status.Text = task.Status = task.FolderName;
        try { Status.Text = task.Status = await action(cancellation.Token); task.IsSuccess = true; task.Progress = 100; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Status.Text = task.Status = I18n.GetString("FolderTransfer_Stopped"); }
        catch (Exception error) { Status.Text = task.Status = task.ErrorMessage = CloudCommandSecurity.Redact(error.Message); }
        finally
        {
            task.IsCompleted = true;
            task.IsIndeterminate = false;
            _active = null;
            Cancel.IsEnabled = false;
            Inputs.IsEnabled = true;
        }
    }
}
