using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

// Kept in the Frame history, without retaining a page or its event subscriptions.
internal sealed class PluginCenterNavigation
{
    public int Tab { get; set; }
    public string Search { get; set; } = "";
    public double Offset { get; set; }
    public string? DetailId { get; init; }
    public PluginStoreService.PluginStoreLoadResult? Catalog { get; set; }
}

public sealed class PluginStorePageViewModel : ViewModelBase
{
    private readonly PluginStoreOperationController _operations;
    private CancellationTokenSource? _session;
    private bool _loading;
    private string _loadError = "";
    private string _message = "";
    private PluginCenterNavigation _state = new();
    public PluginStorePageViewModel()
    {
        _operations = new(Report);
        _operations.StateChanged += Notify;
    }

    public IReadOnlyList<PluginCenterItem> Items { get; private set; } = [];
    public string InstalledLabel { get; private set; } = "";
    public string UpdatesLabel { get; private set; } = "";
    public bool IsList => _state.DetailId == null;
    public bool IsLoading => _loading;
    public bool Busy => _operations.IsBusy;
    public bool Available => _operations.CanExecute && PluginService.IsPluginSystemEnabled();
    public bool CanRefresh => !_loading && Available;
    public bool AutoCheck => ConfigService.CurrentConfig.GlobalSettings.Plugins.AutoCheckUpdates;
    public string Message => _message;
    public bool HasMessage => _message.Length > 0;
    public string CatalogNotice => !PluginService.IsPluginSystemEnabled() ? I18n.GetString("Center_SafeMode")
        : _loadError.Length > 0 ? _loadError : _state.Catalog?.FromCache == true ? I18n.GetString("Center_Cached") : "";
    public bool HasNotice => CatalogNotice.Length > 0;
    public bool Empty => Items.Count == 0 && !_loading && (_state.Tab == 1 || !HasNotice || _state.Catalog != null);
    public string EmptyLabel => I18n.GetString(!IsList ? "Plugins_NotInstalled" : _state.Search.Trim().Length > 0
        ? "Center_NoMatches" : _state.Tab switch { 1 => "Center_NoneInstalled", 2 => "Center_NoUpdates", _ => "PluginStorePage_NoAssets.Text" });

    internal async Task ActivateAsync(PluginCenterNavigation state)
    {
        _state = state;
        _session = new();
        _operations.Activate();
        Rebuild();
        if (state.Catalog == null && IsList) await RefreshAsync();
    }

    internal void Deactivate()
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
        _operations.Deactivate();
    }

    public async Task RefreshAsync()
    {
        if (!CanRefresh || _session == null) return;
        var token = _session.Token;
        _loading = true;
        _message = _loadError = "";
        Notify();
        try
        {
            await PluginService.Initialization.WaitAsync(token);
            await PluginService.RefreshInstalledListAsync(token);
            token.ThrowIfCancellationRequested();
            if (!Busy) Rebuild();
            var catalog = await PluginStoreService.GetOfficialCatalogAsync(token);
            token.ThrowIfCancellationRequested();
            if (catalog.ErrorMessage is { Length: > 0 } error) _loadError = error;
            else _state.Catalog = catalog;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) _loadError = I18n.Format("PluginStore_CatalogUnavailable", ex.Message); }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _loading = false;
                if (!Busy) Rebuild();
                else Notify();
            }
        }
    }

    public void Filter(int tab, string query)
    {
        _state.Tab = tab;
        _state.Search = query;
        Rebuild();
    }

    private void Rebuild()
    {
        var locals = PluginService.InstalledPlugins.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var rows = new List<PluginCenterItem>();
        foreach (var asset in _state.Catalog?.Items ?? [])
        {
            locals.Remove(asset.PluginId, out var local);
            rows.Add(new(asset, local, _state.Tab, !IsList));
        }
        rows.AddRange(locals.Values.Select(p => new PluginCenterItem(null, p, _state.Tab, !IsList)));
        InstalledLabel = I18n.Format("Center_Installed", rows.Count(p => p.Installed));
        UpdatesLabel = I18n.Format("Center_Updates", rows.Count(p => p.HasUpdate));
        var query = _state.Search.Trim();
        Items = rows.Where(p => !IsList ? p.Id == _state.DetailId : p.Matches(query) && (_state.Tab switch
        {
            1 => p.Installed,
            2 => p.HasUpdate,
            _ => p.Catalog != null
        })).ToArray();
        OnPropertyChanged(nameof(Items));
        OnPropertyChanged(nameof(InstalledLabel));
        OnPropertyChanged(nameof(UpdatesLabel));
        Notify();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(IsList));
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(Available));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(AutoCheck));
        OnPropertyChanged(nameof(CatalogNotice));
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(Empty));
        OnPropertyChanged(nameof(EmptyLabel));
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(HasMessage));
    }

    internal Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (!Available) return Task.CompletedTask;
        return _operations.RunAsync(async (ct, current) =>
        {
            _message = "";
            Notify();
            try { await action(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { if (current()) Report(ex); }
            finally { if (current()) Rebuild(); }
        });
    }

    internal Task SetEnabledAsync(PluginCenterItem item, bool value) => RunAsync(async ct =>
    {
        if (!item.CanToggle || item.Enabled == value) return;
        var result = await PluginV3PackageService.SetEnabledAsync(new PluginId(item.Id), value, ct);
        await PluginService.RefreshInstalledListAsync();
        ct.ThrowIfCancellationRequested();
        if (!result.Success) _message = PluginV3PackageService.FormatRuntimeDiagnostics(result.Diagnostics);
        else if (result.RequiresRestart) _message = I18n.GetString("Plugins_RuntimeRequiresRestart");
    });

    internal async Task RecoverAsync(PluginCenterItem item, bool unlock, CancellationToken ct)
    {
        if (item.Local is null || !Items.Contains(item)) return;
        try
        {
            if (unlock && item.Locked)
            {
                await PluginV3PackageService.UnlockVersionAsync(item.Local, ct);
                _message = I18n.GetString("PluginRecovery_Unlocked");
            }
            else if (!unlock && item.CanRollback)
                _message = await PluginV3PackageService.RollbackAsync(item.Local, ct);
        }
        finally { await PluginService.RefreshInstalledListAsync(); }
    }

    internal async Task RepairAsync(PluginCenterItem item, CancellationToken ct)
    {
        if (!item.CanRepair || item.Local is not { } local) return;
        var path = await MainWindowService.PickFilePathAsync("FolderRewind.PluginV3.Repair", [".frplugin"]);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var result = await PluginV3PackageService.InstallAsync(path, local.Provenance, local.PackageSha256, ct, local);
            _message = result.Success ? I18n.GetString("PluginRecovery_Repaired")
                : PluginV3PackageService.FormatRuntimeDiagnostics(result.Diagnostics);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogService.LogWarning($"Plugin repair failed for '{item.Id}': {ex.Message}", "PluginV3");
            _message = I18n.GetString("PluginRecovery_RepairFailed");
        }
        finally { await PluginService.RefreshInstalledListAsync(); }
    }

    internal async Task InstallAsync(PluginCenterItem? item, CancellationToken ct, Func<PluginStoreInstallResult, Task<bool>>? offerEnable = null)
    {
        PluginStoreInstallResult result;
        if (item == null)
        {
            var path = await MainWindowService.PickFilePathAsync("FolderRewind.PluginV3.ManualInstall", [".frplugin"]);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) return;
            result = await PluginStoreService.InstallManualAsync(path, ct);
        }
        else
        {
            if (item.Catalog == null || item.Manual || item.Restart ||
                (item.Installed && !item.HasUpdate && !item.CanReinstall)) return;
            _message = I18n.GetString("PluginStorePage_StatusDownloading");
            Notify();
            result = await PluginStoreService.DownloadAndInstallAsync(item.Catalog, ct);
        }
        await PluginService.RefreshInstalledListAsync();
        ct.ThrowIfCancellationRequested();
        _message = result.Message;
        if (item != null) return;
        if (result.Success)
        {
            _state.Tab = 1;
            _state.Search = "";
        }
        if (offerEnable != null && await offerEnable(result) && result.CanEnableNow && result.Operation != null)
        {
            ct.ThrowIfCancellationRequested();
            var enabled = await PluginV3PackageService.SetEnabledAsync(result.Operation.RuntimeAfterOperation.PluginId, true, ct);
            await PluginService.RefreshInstalledListAsync();
            ct.ThrowIfCancellationRequested();
            _message = !enabled.Success ? PluginV3PackageService.FormatRuntimeDiagnostics(enabled.Diagnostics)
                : I18n.GetString(enabled.RequiresRestart ? "Plugins_RuntimeRequiresRestart" : "Plugins_EnableSucceeded");
        }
    }

    public async Task SetAutoCheckAsync(bool value)
    {
        if (value == AutoCheck) return;
        var settings = ConfigService.CurrentConfig.GlobalSettings.Plugins;
        var previous = settings.AutoCheckUpdates;
        settings.AutoCheckUpdates = value;
        try { await TaskObserver.SaveConfigAsync(); }
        catch (Exception ex)
        {
            if (settings.AutoCheckUpdates == value) settings.AutoCheckUpdates = previous;
            NotificationService.ShowError(ex.Message);
        }
        OnPropertyChanged(nameof(AutoCheck));
    }

    private void Report(Exception ex)
    {
        LogService.LogError("Plugin center operation failed.", nameof(PluginStorePageViewModel), ex);
        _message = ex.Message;
        Notify();
    }
}
