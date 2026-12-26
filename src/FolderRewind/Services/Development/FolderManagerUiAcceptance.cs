#if FOLDER_MANAGER_UI_ACCEPTANCE
using FolderRewind.Models;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using FolderRewind.ViewModels;
using FolderRewind.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

// Separate from the ten-minute workload; runs only with its own explicit opt-in.
internal static class FolderManagerUiAcceptance
{
    private static string? _root;
    internal static void Prepare()
    {
        if (Environment.GetEnvironmentVariable("FOLDERREWIND_MANAGER_UI") != "1") return;
        var data = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_DATA_ROOT");
        if (!AppRuntimeInfo.IsMsiDistribution || string.IsNullOrWhiteSpace(data) || !Path.IsPathFullyQualified(data))
            throw new InvalidOperationException("Manager acceptance requires an isolated MSI data root.");
        var full = Path.GetFullPath(data);
        var root = Directory.GetParent(full)?.FullName;
        var pluginScenario = Environment.GetEnvironmentVariable("FOLDERREWIND_PLUGIN_UI") == "1";
        if (root is null || !File.Exists(Path.Combine(root, "acceptance-owner")) ||
            !string.Equals(Path.GetFileName(full), "appdata", StringComparison.OrdinalIgnoreCase) ||
            pluginScenario && !File.Exists(Path.Combine(root, "plugin-fixture")) ||
            !pluginScenario && ConfigService.CurrentConfig.BackupConfigs.Count != 0)
            throw new InvalidOperationException("Manager acceptance requires a fresh marked root.");
        _root = root;
        ConfigService.CurrentConfig.GlobalSettings.EnableNotifications = false;
        ConfigService.CurrentConfig.GlobalSettings.EnableNotices = false;
        ConfigService.CurrentConfig.GlobalSettings.EnableUpdateReminder = false;
        ConfigService.CurrentConfig.GlobalSettings.MsiShellIdentityNoticeShown = true;
        ConfigService.CurrentConfig.GlobalSettings.Language = "zh-CN";
        ConfigService.CurrentConfig.GlobalSettings.Plugins.AutoCheckUpdates = false;
        // The plugin scenario may restart the same marked fixture to verify its durable lock.
        if (pluginScenario && ConfigService.CurrentConfig.BackupConfigs.Count != 0) return;
        for (var c = 0; c < 2; c++)
        {
            var config = new BackupConfig { Id = new Guid(c + 200, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0).ToString(),
                Name = $"Manager fixture {c}", DestinationPath = Path.Combine(root, "repository", c.ToString()) };
            for (var i = 0; i < 500; i++)
                config.SourceFolders.Add(new ManagedFolder { Id = new Guid(c + 10, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(i >> 8), (byte)i).ToString(),
                    Path = Path.Combine(root, "source", c.ToString(), i.ToString()), DisplayName = $"Source {i:D4}" });
            ConfigService.CurrentConfig.BackupConfigs.Add(config);
        }
    }
    internal static void Start(Window window)
    {
        if (_root is null) return;
        if (Environment.GetEnvironmentVariable("FOLDERREWIND_PLUGIN_UI") == "1")
        {
            _ = window.DispatcherQueue.TryEnqueue(() => TaskObserver.Observe(RunPluginUiAsync(window), nameof(FolderManagerUiAcceptance)));
            return;
        }
        _ = window.DispatcherQueue.TryEnqueue(() => TaskObserver.Observe(RunAsync(window), nameof(FolderManagerUiAcceptance)));
    }
    private static async Task RunPluginUiAsync(Window window)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!PluginService.InstalledPlugins.Any(item => item.Id == "com.example.package") && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            if (!PluginService.InstalledPlugins.Any(item => item.Id == "com.example.package"))
                throw new InvalidOperationException("The isolated plugin fixture was not loaded.");
            // The list page always fetches an official catalog. Direct navigation keeps this
            // isolated scenario offline while exercising the real plugin detail controls.
            if (!NavigationService.NavigateTo("PluginCenter", new PluginCenterNavigation { DetailId = "com.example.package" }))
                throw new InvalidOperationException("Could not open the isolated plugin details.");
            while (!Find<PluginStorePage>(window.Content).Any() && DateTime.UtcNow < deadline) await Task.Delay(100);
            if (!Find<PluginStorePage>(window.Content).Any()) throw new InvalidOperationException("Plugin details did not load.");
            await File.WriteAllTextAsync(Path.Combine(_root!, "plugin-ui-ready.json"), "{\"status\":\"READY\"}");
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(_root!, "plugin-ui-ready.json"), JsonSerializer.Serialize(new { status = "FAIL", error = error.ToString() }));
        }
    }
    private static async Task RunAsync(Window window)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(_root!, "ready.txt"), "Use winapp to open Manager, scroll, and select a visible folder; then write reset.request.");
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (!File.Exists(Path.Combine(_root!, "reset.request")) && DateTime.UtcNow < deadline) await Task.Delay(100);
            if (!File.Exists(Path.Combine(_root!, "reset.request"))) throw new InvalidOperationException("No reset request.");
            var page = Find<FolderManagerPage>(window.Content).FirstOrDefault() ?? throw new InvalidOperationException("Manager page missing.");
            var list = Find<ListView>(page).FirstOrDefault(x => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(x) == "FolderManagerFolderList")
                ?? throw new InvalidOperationException("Folder list missing.");
            var scroll = Find<ScrollViewer>(list).FirstOrDefault() ?? throw new InvalidOperationException("Scroll viewer missing.");
            var panel = list.ItemsPanelRoot as ItemsStackPanel ?? throw new InvalidOperationException("Unexpected list panel.");
            var first = panel.FirstVisibleIndex;
            var anchor = page.ViewModel.CurrentFoldersView[first] as ManagedFolder ?? throw new InvalidOperationException("Visible folder missing.");
            var container = list.ContainerFromIndex(first) as FrameworkElement ?? throw new InvalidOperationException("Visible container missing.");
            var beforeTop = container.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
            var selected = page.ViewModel.SelectedFolderItem ?? throw new InvalidOperationException("Select a folder before the reset.");
            if (scroll.VerticalOffset <= 0) throw new InvalidOperationException("Scroll before the reset.");
            var config = page.ViewModel.CurrentConfig ?? throw new InvalidOperationException("No current project.");
            var resets = 0;
            void Changed(object? _, NotifyCollectionChangedEventArgs e) { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; }
            page.ViewModel.CurrentFoldersView.CollectionChanged += Changed;
            try
            {
                config.SourceFolders.Move(0, config.SourceFolders.Count - 1);
                page.ViewModel.RefreshCurrentFoldersView();
                await Task.Delay(1200);
            }
            finally { page.ViewModel.CurrentFoldersView.CollectionChanged -= Changed; }
            var afterFirst = panel.FirstVisibleIndex;
            var afterAnchor = page.ViewModel.CurrentFoldersView.Cast<ManagedFolder>().SingleOrDefault(folder => folder.Id == anchor.Id);
            var afterAnchorIndex = afterAnchor is null ? -1 : page.ViewModel.CurrentFoldersView.IndexOf(afterAnchor);
            var afterContainer = afterAnchorIndex < 0 ? null : list.ContainerFromIndex(afterAnchorIndex) as FrameworkElement;
            var afterTop = afterContainer?.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
            var selectedId = page.ViewModel.SelectedFolderItem?.Id;
            var uiSelectedId = (list.SelectedItem as ManagedFolder)?.Id;
            var resetPreserved = resets >= 1 && afterAnchor?.Id == anchor.Id && afterTop is not null &&
                Math.Abs(afterTop.Value - beforeTop) <= 3 && selectedId == selected.Id && uiSelectedId == selected.Id;
            if (!resetPreserved && Environment.GetEnvironmentVariable("FOLDERREWIND_MANAGER_OBSERVE_RESET_FAILURE") != "1")
                throw new InvalidOperationException($"Reset did not preserve viewport or selection: resets={resets}, anchor={anchor.Id}/{afterAnchor?.Id}, top={beforeTop:F2}/{afterTop:F2}, selection={selected.Id}/{selectedId}/{uiSelectedId}.");
            await File.WriteAllTextAsync(Path.Combine(_root!, "reset-result.json"), JsonSerializer.Serialize(new
            { status = resetPreserved ? "PASS" : "FAIL", resets, beforeTop, afterTop, firstVisibleBefore = first, firstVisibleAfter = afterFirst,
                anchorId = anchor.Id, selectedId, uiSelectedId }));
            var replaceDeadline = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(Path.Combine(_root!, "replace.request")) &&
                !File.Exists(Path.Combine(_root!, "batch.request")) && DateTime.UtcNow < replaceDeadline) await Task.Delay(100);
            if (File.Exists(Path.Combine(_root!, "batch.request")))
            {
                var batchFirst = panel.FirstVisibleIndex;
                var batchAnchor = (ManagedFolder)page.ViewModel.CurrentFoldersView[batchFirst];
                var batchContainer = list.ContainerFromIndex(batchFirst) as FrameworkElement
                    ?? throw new InvalidOperationException("Batch anchor container missing.");
                var batchBeforeTop = batchContainer.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
                var batchSelected = page.ViewModel.SelectedFolderItem ?? throw new InvalidOperationException("Selection lost before batch.");
                var refreshes = 0;
                void Refreshing() => refreshes++;
                page.ViewModel.CurrentFoldersViewRefreshing += Refreshing;
                try
                {
                    // All additions happen on the same UI dispatch, as with discovery and subfolder imports.
                    for (var i = 0; i < 500; i++)
                        config.SourceFolders.Add(new ManagedFolder
                        {
                            Id = new Guid(20, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(i >> 8), (byte)i).ToString(),
                            Path = Path.Combine(_root!, "batch-source", i.ToString()),
                            DisplayName = $"Batch source {i:D4}"
                        });
                    await Task.Delay(1200);
                }
                finally { page.ViewModel.CurrentFoldersViewRefreshing -= Refreshing; }
                var batchAfterFirst = panel.FirstVisibleIndex;
                var batchAfterAnchor = page.ViewModel.CurrentFoldersView.Cast<ManagedFolder>().SingleOrDefault(folder => folder.Id == batchAnchor.Id);
                var batchAfterAnchorIndex = batchAfterAnchor is null ? -1 : page.ViewModel.CurrentFoldersView.IndexOf(batchAfterAnchor);
                var batchAfterContainer = batchAfterAnchorIndex < 0 ? null : list.ContainerFromIndex(batchAfterAnchorIndex) as FrameworkElement;
                var batchAfterTop = batchAfterContainer?.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
                if (batchAfterAnchor?.Id != batchAnchor.Id || batchAfterTop is null ||
                    Math.Abs(batchAfterTop.Value - batchBeforeTop) > 3 ||
                    !ReferenceEquals(page.ViewModel.SelectedFolderItem, batchSelected) ||
                    !ReferenceEquals(list.SelectedItem, batchSelected) ||
                    page.ViewModel.CurrentFoldersView.Count != 1000 ||
                    !page.ViewModel.CurrentFoldersView.SequenceEqual(config.SourceFolders.Cast<object>()))
                    throw new InvalidOperationException($"Batch lost the projection, viewport, or selection: refreshes={refreshes}, anchor={batchAnchor.Id}/{batchAfterAnchor?.Id}, top={batchBeforeTop}/{batchAfterTop}.");
                await File.WriteAllTextAsync(Path.Combine(_root!, "batch-result.json"), JsonSerializer.Serialize(new
                {
                    status = "OBSERVED", additions = 500, refreshes, count = page.ViewModel.CurrentFoldersView.Count,
                    batchBeforeTop, batchAfterTop, firstVisibleBefore = batchFirst, firstVisibleAfter = batchAfterFirst,
                    anchorId = batchAnchor.Id, selectedId = batchSelected.Id,
                    selectionPreserved = true, orderMatchesSource = true
                }, new JsonSerializerOptions { WriteIndented = true }));
                replaceDeadline = DateTime.UtcNow.AddSeconds(30);
                while (!File.Exists(Path.Combine(_root!, "replace.request")) && DateTime.UtcNow < replaceDeadline) await Task.Delay(100);
            }
            if (!File.Exists(Path.Combine(_root!, "replace.request"))) throw new InvalidOperationException("No model replacement request.");
            var replacementFirst = panel.FirstVisibleIndex;
            var replacementAnchor = (ManagedFolder)page.ViewModel.CurrentFoldersView[replacementFirst];
            var replacementContainer = list.ContainerFromIndex(replacementFirst) as FrameworkElement
                ?? throw new InvalidOperationException("Replacement anchor container missing.");
            var replacementBeforeTop = replacementContainer.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
            var previousSelected = page.ViewModel.SelectedFolderItem ?? throw new InvalidOperationException("Selection lost before model replacement.");
            var replacements = ConfigSnapshotMapper.Copy(config).SourceFolders;
            var replacementSelected = replacements.Single(folder => folder.Id == previousSelected.Id);
            replacementSelected.Path += "-model-replacement";
            var replacementResets = 0;
            void Replaced(object? _, NotifyCollectionChangedEventArgs e) { if (e.Action == NotifyCollectionChangedAction.Reset) replacementResets++; }
            page.ViewModel.CurrentFoldersView.CollectionChanged += Replaced;
            try { config.SourceFolders = replacements; await Task.Delay(1200); }
            finally { page.ViewModel.CurrentFoldersView.CollectionChanged -= Replaced; }
            var replacementAfterFirst = panel.FirstVisibleIndex;
            var replacementAfterAnchor = page.ViewModel.CurrentFoldersView.Cast<ManagedFolder>().SingleOrDefault(folder => folder.Id == replacementAnchor.Id);
            var replacementAfterAnchorIndex = replacementAfterAnchor is null ? -1 : page.ViewModel.CurrentFoldersView.IndexOf(replacementAfterAnchor);
            var replacementAfterContainer = replacementAfterAnchorIndex < 0 ? null : list.ContainerFromIndex(replacementAfterAnchorIndex) as FrameworkElement;
            var replacementAfterTop = replacementAfterContainer?.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
            var vmReplacement = page.ViewModel.SelectedFolderItem;
            var uiReplacement = list.SelectedItem as ManagedFolder;
            if (replacementResets != 1 || replacementAfterAnchor?.Id != replacementAnchor.Id || replacementAfterTop is null ||
                Math.Abs(replacementAfterTop.Value - replacementBeforeTop) > 3 ||
                ReferenceEquals(previousSelected, replacementSelected) ||
                !ReferenceEquals(vmReplacement, replacementSelected) || !ReferenceEquals(uiReplacement, replacementSelected) ||
                vmReplacement?.Path == previousSelected.Path || page.ViewModel.CurrentFoldersView.Count != replacements.Count ||
                !page.ViewModel.CurrentFoldersView.SequenceEqual(replacements.Cast<object>()))
                throw new InvalidOperationException($"Model replacement failed: resets={replacementResets}, anchor={replacementAnchor.Id}/{replacementAfterAnchor?.Id}, top={replacementBeforeTop}/{replacementAfterTop}, VM/UI={vmReplacement?.Id}/{uiReplacement?.Id}.");
            await File.WriteAllTextAsync(Path.Combine(_root!, "replacement-result.json"), JsonSerializer.Serialize(new
            { status = "PASS", replacementResets, replacementBeforeTop, replacementAfterTop,
                firstVisibleBefore = replacementFirst, firstVisibleAfter = replacementAfterFirst, anchorId = replacementAnchor.Id,
                selectedId = replacementSelected.Id, oldPath = previousSelected.Path, newPath = replacementSelected.Path,
                vmAndUiSelectedNewInstance = true, allModelsReplaced = replacements.All(folder => page.ViewModel.CurrentFoldersView.Contains(folder)) }, new JsonSerializerOptions { WriteIndented = true }));
            var switchDeadline = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(Path.Combine(_root!, "switch.request")) && DateTime.UtcNow < switchDeadline) await Task.Delay(100);
            if (!File.Exists(Path.Combine(_root!, "switch.request"))) throw new InvalidOperationException("No switch request.");
            // Queue another folder update and reset restore, then switch before their callbacks can run.
            config.SourceFolders.Add(new ManagedFolder { Id = Guid.NewGuid().ToString(), Path = Path.Combine(_root!, "switch-source") });
            config.SourceFolders.Move(0, config.SourceFolders.Count - 1);
            page.ViewModel.RefreshCurrentFoldersView();
            var next = ConfigService.CurrentConfig.BackupConfigs[1];
            var rapidSwitchUi = Environment.GetEnvironmentVariable("FOLDERREWIND_MANAGER_SWITCH_UI") == "1";
            object allocation;
            if (rapidSwitchUi)
                allocation = await VerifyRapidSwitchesAsync(window, page, list, config, next);
            else
            {
                page.ViewModel.CurrentConfig = next;
                page.ViewModel.CurrentConfig = config;
                page.ViewModel.CurrentConfig = next;
                await Task.Delay(300);
                if (!ReferenceEquals(page.ViewModel.CurrentConfig, next) || page.ViewModel.SelectedFolderItem is not null ||
                    page.ViewModel.CurrentFoldersView.Count != 500 ||
                    !page.ViewModel.CurrentFoldersView.SequenceEqual(next.SourceFolders.Cast<object>()))
                    throw new InvalidOperationException("Cross-project switch retained an old selection or wrong projection.");
                allocation = VerifyPreviewAllocations(next);
            }
            await File.WriteAllTextAsync(Path.Combine(_root!, "manager-results.json"), JsonSerializer.Serialize(new
            { status = "PASS", resets, beforeTop, afterTop, anchorId = anchor.Id, selectedId, uiSelectedId, replacementResets,
                replacementBeforeTop, replacementAfterTop, modelReplacementPassed = true,
                crossProjectSelectionCleared = true, rapidSwitchUi, previewAllocations = allocation }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(_root!, "manager-results.json"), JsonSerializer.Serialize(new
            { status = "FAIL", error = error.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
    private static async Task<object> VerifyRapidSwitchesAsync(Window window, FolderManagerPage page, ListView list,
        BackupConfig first, BackupConfig second)
    {
        var viewModel = page.ViewModel;
        var projection = viewModel.CurrentFoldersView;
        var resetCount = 0;
        void CountResets(object? _, NotifyCollectionChangedEventArgs args)
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) resetCount++;
        }
        await VerifyRememberedProjectAsync(first);
        int saves = 0;
        void CountSaves() => saves++;
        ConfigService.Saved += CountSaves;
        projection.CollectionChanged += CountResets;
        try
        {
            // Each sequence is executed without yielding the UI dispatcher between assignments.
            viewModel.CurrentConfig = second;
            viewModel.CurrentConfig = first;
            await Task.Delay(1200);
            await VerifyRememberedProjectAsync(first);
            var returnSaves = saves;
            if (returnSaves != 0) throw new InvalidOperationException($"Round trip saved configuration {returnSaves} times.");
            var returnResets = resetCount;
            if (returnResets != 0 || !ReferenceEquals(viewModel.CurrentConfig, first) ||
                !projection.SequenceEqual(first.SourceFolders.Cast<object>()) ||
                viewModel.SelectedFolderItem is not null || list.SelectedItem is not null)
                throw new InvalidOperationException($"A to B to A did not retain A without a reset: resets={returnResets}.");

            resetCount = 0;
            var visibleIndex = (list.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex ?? -1;
            if (visibleIndex < 0 || visibleIndex >= projection.Count || list.ContainerFromIndex(visibleIndex) is not ListViewItem)
                throw new InvalidOperationException("No realized old A row is visible for the stale selection attempt.");
            var staleRow = (ManagedFolder)projection[visibleIndex];
            viewModel.CurrentConfig = second;
            if (!projection.Contains(staleRow) || list.SelectedItem is not null)
                throw new InvalidOperationException("The stale-row selection precondition was not observed.");
            viewModel.SetPendingFolderPath(second.SourceFolders[0].Path);
            var pendingB = viewModel.PendingSelection ?? throw new InvalidOperationException("The B selection request was not created.");
            var staleSelectionObserved = false;
            void SelectionChanged(object _, SelectionChangedEventArgs args)
            {
                if (args.AddedItems.Contains(staleRow)) staleSelectionObserved = true;
            }
            list.SelectionChanged += SelectionChanged;
            try { list.SelectedItem = staleRow; }
            finally { list.SelectionChanged -= SelectionChanged; }
            if (!staleSelectionObserved || viewModel.SelectedFolderItem is not null ||
                !ReferenceEquals(viewModel.PendingSelection, pendingB))
                throw new InvalidOperationException("The old A row was not rejected without disturbing B's pending selection.");
            viewModel.CurrentConfig = first;
            if (viewModel.PendingSelection is not null)
                throw new InvalidOperationException("The old B selection request survived the switch back to A.");
            viewModel.CurrentConfig = second;
            await Task.Delay(1200);
            await VerifyRememberedProjectAsync(second);
            var finalBSaves = saves;
            if (finalBSaves != 1) throw new InvalidOperationException($"Switching to B saved configuration {finalBSaves} times.");
            var finalBResets = resetCount;
            if (finalBResets != 1 || !ReferenceEquals(viewModel.CurrentConfig, second) ||
                !projection.SequenceEqual(second.SourceFolders.Cast<object>()) ||
                viewModel.SelectedFolderItem is not null || list.SelectedItem is not null)
                throw new InvalidOperationException($"A to B to A to B did not produce B with one reset: resets={finalBResets}.");

            var allocation = VerifyPreviewAllocations(second);
            await File.WriteAllTextAsync(Path.Combine(_root!, "rapid-switch-result.json"), JsonSerializer.Serialize(new
            {
                status = "PASS", returnResets, returnSaves, finalBResets, finalBSaves, staleSelectionObserved, staleVisibleIndex = visibleIndex,
                staleSelectionRejected = true, pendingBPreserved = true, pendingBInvalidatedAfterSwitch = true, finalProjectId = second.Id,
                finalCount = projection.Count, finalProjectionMatches = true, selectionCleared = true
            }, new JsonSerializerOptions { WriteIndented = true }));

            await WaitForManagerRequestAsync("single-switch.request");
            resetCount = 0;
            viewModel.CurrentConfig = first;
            await Task.Delay(1200);
            var singleToAResets = resetCount;
            if (singleToAResets != 1 || !projection.SequenceEqual(first.SourceFolders.Cast<object>()) ||
                !ReferenceEquals(viewModel.CurrentConfig, first))
                throw new InvalidOperationException($"The separate switch to A failed: resets={singleToAResets}.");
            resetCount = 0;
            viewModel.CurrentConfig = second;
            await Task.Delay(1200);
            var singleToBResets = resetCount;
            if (singleToBResets != 1 || !projection.SequenceEqual(second.SourceFolders.Cast<object>()) ||
                !ReferenceEquals(viewModel.CurrentConfig, second))
                throw new InvalidOperationException($"The separate switch to B failed: resets={singleToBResets}.");
            await File.WriteAllTextAsync(Path.Combine(_root!, "single-switch-ready.json"), JsonSerializer.Serialize(new
            {
                status = "READY", projectId = second.Id, count = projection.Count, singleToAResets, singleToBResets
            }, new JsonSerializerOptions { WriteIndented = true }));

            await WaitForManagerRequestAsync("single-select.request");
            var selectedId = (await File.ReadAllTextAsync(Path.Combine(_root!, "single-select.request"))).Trim();
            var selected = viewModel.SelectedFolderItem;
            if (string.IsNullOrWhiteSpace(selectedId) || selected is null || selected.Id != selectedId ||
                !second.SourceFolders.Contains(selected) || !ReferenceEquals(list.SelectedItem, selected))
                throw new InvalidOperationException("The visible B row was not selected in both the UI and current project.");
            await File.WriteAllTextAsync(Path.Combine(_root!, "single-switch-result.json"), JsonSerializer.Serialize(new
            {
                status = "PASS", projectId = second.Id, selectedId, selectedPath = selected.Path,
                selectedInCurrentProject = true, uiAndViewModelMatch = true
            }, new JsonSerializerOptions { WriteIndented = true }));

            await WaitForManagerRequestAsync("leave.request");
            var beforeLeave = projection.ToArray();
            resetCount = 0;
            viewModel.CurrentConfig = first; // This posts a refresh that must be invalidated by navigation.
            if (!NavigationService.NavigateTo("Home")) throw new InvalidOperationException("Could not leave Manager.");
            await Task.Delay(1200);
            await VerifyRememberedProjectAsync(first);
            var leaveResets = resetCount;
            if (!Find<HomePage>(window.Content).Any() || leaveResets != 0 ||
                !ReferenceEquals(viewModel.CurrentConfig, first) || !projection.SequenceEqual(beforeLeave))
                throw new InvalidOperationException($"A queued refresh changed the projection after leaving Manager: resets={leaveResets}.");
            await File.WriteAllTextAsync(Path.Combine(_root!, "leave-result.json"), JsonSerializer.Serialize(new
            {
                status = "PASS", leaveResets, finalSelectionSaved = true, requestedProjectId = first.Id,
                retainedProjectionProjectId = second.Id, projectionUnchanged = true, homeVisible = true
            }, new JsonSerializerOptions { WriteIndented = true }));
            return allocation;
        }
        finally
        {
            projection.CollectionChanged -= CountResets;
            ConfigService.Saved -= CountSaves;
        }
    }

    private static async Task VerifyRememberedProjectAsync(BackupConfig expected)
    {
        await ConfigService.FlushAsync();
        using var config = JsonDocument.Parse(await File.ReadAllTextAsync(ConfigService.ConfigFilePath));
        var settings = config.RootElement.GetProperty(nameof(AppConfig.GlobalSettings));
        if (settings.GetProperty(nameof(GlobalSettings.LastManagerConfigId)).GetString() != expected.Id)
            throw new InvalidOperationException("The last project was not persisted.");
    }

    private static async Task WaitForManagerRequestAsync(string name)
    {
        var path = Path.Combine(_root!, name);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(path) && DateTime.UtcNow < deadline) await Task.Delay(100);
        if (!File.Exists(path)) throw new InvalidOperationException("No manager request: " + name);
    }
    private static object VerifyPreviewAllocations(BackupConfig config)
    {
        long Measure(int payloadBytes)
        {
            var payload = JsonSerializer.SerializeToElement(new { data = new string('x', payloadBytes) });
            foreach (var folder in config.SourceFolders)
                folder.ProviderStates["folderrewind.performance"] = new ProviderStatePayload { SchemaVersion = 1, Data = payload };
            var origin = PluginV3ModelMapper.ToSnapshot(config);
            var id = Guid.Parse(config.SourceFolders[0].Id);
            for (var i = 0; i < 10; i++)
                if (!PluginV3SpatialPreview.IsCurrent(origin, id)) throw new InvalidOperationException("Warmup source changed.");
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                if (!PluginV3SpatialPreview.IsCurrent(origin, id)) throw new InvalidOperationException("Preview source changed.");
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
        var small = Measure(64);
        var large = Measure(16 * 1024);
        if (small > 1024 * 1024 || large > 1024 * 1024 || large > small + 64 * 1024)
            throw new InvalidOperationException($"Preview currentness allocated too much: small={small}, large={large}.");
        return new { iterations = 1000, sources = config.SourceFolders.Count, smallPayloadBytes = 64,
            largePayloadBytes = 16 * 1024, smallAllocatedBytes = small, largeAllocatedBytes = large };
    }
    private static IEnumerable<T> Find<T>(object? root) where T : DependencyObject
    {
        if (root is not DependencyObject node) yield break;
        if (node is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(node, i))) yield return child;
    }
}
#endif
