using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace FolderRewind.Controls;

public sealed partial class TextToolInput : UserControl
{
    private string _title = "";
    private TextToolFile? _snapshot;
    private int _revision;
    private CancellationToken _token;
    public event EventHandler? Changed;
    internal event Action<string>? Error;

    public TextToolInput() => InitializeComponent();

    internal void Configure(string title, string id, CancellationToken token)
    {
        _token = token;
        _title = Caption.Text = title;
        AutomationProperties.SetName(Editor, title);
        AutomationProperties.SetAutomationId(Editor, id);
        AutomationProperties.SetAutomationId(Open, id + "Open");
        AutomationProperties.SetAutomationId(Paste, id + "Paste");
        AutomationProperties.SetAutomationId(Clear, id + "Clear");
    }

    // TextBox exposes each paragraph break as CR. Only editor text gets the LF
    // default. File and clipboard snapshots retain their exact original terminators.
    internal TextToolFile Snapshot() => _snapshot ??
        StandaloneTextTools.Paste(Editor.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
    internal bool Empty => _snapshot is null && Editor.Text.Length == 0;
    internal void Set(TextToolFile? file, string text = "")
    {
        _revision++;
        var full = file is null ? text : StandaloneTextTools.Decode(file.Content);
        _snapshot = file;
        Caption.Text = file is null ? _title : _title + " · " + file.Name;
        ToolTipService.SetToolTip(Caption, Caption.Text);
        Editor.IsReadOnly = file is not null;
        Editor.Text = file is not null && full.Length > 4096
            ? full[..(char.IsHighSurrogate(full[4095]) ? 4095 : 4096)] + "…" : full;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void Swap(TextToolInput other)
    {
        var file = _snapshot;
        string text = Editor.Text;
        Set(other._snapshot, other.Editor.Text);
        other.Set(file, text);
    }

    private void OnChanged(object sender, TextChangedEventArgs args) => Changed?.Invoke(this, EventArgs.Empty);
    private void OnClear(object sender, RoutedEventArgs args) => Set(null);
    private async void OnOpen(object sender, RoutedEventArgs args)
    {
        try
        {
            var path = await MainWindowService.PickFilePathAsync("TextToolInput", ["*"]);
            if (path is not null) await LoadAsync(path);
        }
        catch (Exception ex) { Report(ex); }
    }
    private async Task LoadAsync(string path)
    {
        var revision = ++_revision;
        var file = await Task.Run(() => LocalToolFiles.ReadAsync(path, _token), _token);
        if (revision == _revision && !_token.IsCancellationRequested && IsEnabled) Set(file);
    }
    private async void OnPaste(object sender, RoutedEventArgs args)
    {
        try
        {
            var clipboard = Clipboard.GetContent();
            if (clipboard.Contains(StandardDataFormats.Text))
            {
                var text = await clipboard.GetTextAsync();
                if (!_token.IsCancellationRequested && IsEnabled) Set(StandaloneTextTools.Paste(text));
            }
            else Error?.Invoke(I18n.GetString("TextTools_NoClipboard"));
        }
        catch (Exception ex) { Report(ex); }
    }
    private void OnDragOver(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.Handled = true;
    }
    private async void OnDrop(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        args.Handled = true;
        try
        {
            var files = await args.DataView.GetStorageItemsAsync();
            if (files.Count != 1 || !files.First().IsOfType(Windows.Storage.StorageItemTypes.File))
                throw new InvalidDataException();
            await LoadAsync(files[0].Path);
        }
        catch (Exception ex) { Report(ex); }
    }
    private void Report(Exception ex)
    {
        if (!_token.IsCancellationRequested) Error?.Invoke(ex is InvalidDataException or ArgumentException
            ? I18n.GetString("TextTools_Unsupported") : ex.Message);
    }
}
