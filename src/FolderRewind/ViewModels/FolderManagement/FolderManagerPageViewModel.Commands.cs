using CommunityToolkit.Mvvm.Input;
using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.Services.Discovery;
using FolderRewind.Services.Plugins;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BackupRequest = FolderRewind.Services.FolderManagerContext<FolderRewind.Models.BackupConfig, FolderRewind.Models.ManagedFolder>.BackupRequest;

namespace FolderRewind.ViewModels;

public sealed partial class FolderManagerPageViewModel
{
    private readonly IFolderManagerInteractionService _interaction;
    private readonly AsyncCommandLifetime _commands;
    private readonly List<IRelayCommand> _allCommands = new();
    public bool IsBusy => _commands.IsBusy;
    public bool CanExecuteActions => HasCurrentConfig && _commands.CanExecute;
    public bool CanBackupConfig => CanExecuteActions && HasFolders;
    public bool CanBackupSelected => CanExecuteActions && _selectedFolder is not null && _context.Contains(_selectedFolder);
    public bool IsFolderCopy => CurrentConfig?.StorageMode == BackupStorageMode.FolderCopy;
    public bool IsVersionHistory => CurrentConfig?.StorageMode == BackupStorageMode.VersionHistory;
    private readonly SemaphoreSlim _descriptionSave = new(1, 1);
    public IAsyncRelayCommand<ManagedFolder> RemoveFolderCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> ToggleFavoriteCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> PinFolderCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> OpenFolderCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> OpenMiniWindowCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> ShowDetailsCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> RelocateSourceCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> RenameFolderCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> EditSourceScopeCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> ClearMinecraftRegionSelectionCommand { get; }
    public IAsyncRelayCommand<ManagedFolder> ChangeIconCommand { get; }
    public IAsyncRelayCommand AddSingleFolderCommand { get; }
    public IAsyncRelayCommand AddSubFoldersCommand { get; }
    public IAsyncRelayCommand PluginDiscoverCommand { get; }
    public IAsyncRelayCommand BackupConfigCommand { get; }
    public IAsyncRelayCommand BackupSelectedCommand { get; }
    public IAsyncRelayCommand OpenSelectedCopyCommand { get; }
    public IAsyncRelayCommand VerifySelectedCopyCommand { get; }
    public IAsyncRelayCommand HotkeyBackupCommand { get; }
    public IAsyncRelayCommand ConfigSettingsCommand { get; }
    public IAsyncRelayCommand DeleteProjectCommand { get; }

    public FolderManagerPageViewModel() : this(new FolderManagerInteractionService(MainWindowService.GetXamlRoot)) { }

    internal FolderManagerPageViewModel(IFolderManagerInteractionService interaction)
    {
        _interaction = interaction;
        _commands = new(ex =>
        {
            LogService.LogError("Folder operation failed.", nameof(FolderManagerPageViewModel), ex);
            if (!NotificationService.WasExceptionReported(ex)) _interaction.Notify(ex.Message, error: true);
        });
        _commands.StateChanged += () =>
        {
            OnPropertyChanged(nameof(IsBusy));
            NotifyActionState();
        };
        RemoveFolderCommand = ItemCommand(RemoveFolderCoreAsync);
        ToggleFavoriteCommand = ItemCommand(ToggleFavoriteCoreAsync);
        PinFolderCommand = ItemCommand(PinFolderCoreAsync);
        OpenFolderCommand = ItemCommand(OpenFolderCoreAsync);
        OpenMiniWindowCommand = ItemCommand(OpenMiniWindowCoreAsync);
        ShowDetailsCommand = ItemCommand(ShowDetailsCoreAsync);
        RelocateSourceCommand = ItemCommand(async (folder, token) =>
        {
            var current = CurrentConfig!;
            var draft = new ConfigSettingsDraftService(current);
            var destination = await PickFolderAsync("Relocate", token);
            if (string.IsNullOrEmpty(destination) || !ReferenceEquals(current, CurrentConfig)) return;
            if (!await _interaction.ConfirmAsync(I18n.GetString("BackupReceipt_Relocate.Content"),
                folder.Path + Environment.NewLine + "→ " + destination, token)) return;
            draft.Draft.SourceFolders.Single(f => f.Id == folder.Id).Path = destination;
            var saved = await draft.CommitAsync(token);
            if (!saved.Success) _interaction.Notify(saved.ErrorMessage, error: true);
        });
        RenameFolderCommand = ItemCommand(RenameFolderCoreAsync);
        EditSourceScopeCommand = ItemCommand(EditSourceScopeCoreAsync);
        ClearMinecraftRegionSelectionCommand = ItemCommand(ClearMinecraftRegionSelectionAsync);
        ChangeIconCommand = ItemCommand(ChangeIconCoreAsync);
        AddSingleFolderCommand = PageCommand(AddSingleFolderCoreAsync);
        AddSubFoldersCommand = PageCommand(AddSubFoldersCoreAsync);
        PluginDiscoverCommand = PageCommand(PluginDiscoverCoreAsync);
        BackupConfigCommand = new AsyncRelayCommand(token => RunBackupAsync(_context.CaptureBackup(null, BackupComment), token), () => CanBackupConfig);
        _allCommands.Add(BackupConfigCommand);
        BackupSelectedCommand = new AsyncRelayCommand(token => RunBackupAsync(
            _selectedFolder is { } folder ? _context.CaptureBackup(folder, BackupComment) : null, token), () => CanBackupSelected);
        _allCommands.Add(BackupSelectedCommand);
        OpenSelectedCopyCommand = new AsyncRelayCommand(token => _commands.RunAsync(inner =>
            CurrentConfig is { StorageMode: BackupStorageMode.FolderCopy } project && _selectedFolder is { } folder
                ? FolderCopyPresentation.OpenAsync(project, folder, inner) : Task.CompletedTask, token), () => IsFolderCopy && CanBackupSelected);
        _allCommands.Add(OpenSelectedCopyCommand);
        VerifySelectedCopyCommand = new AsyncRelayCommand(async token =>
        {
            if (!IsFolderCopy || CurrentConfig is not { } project || _selectedFolder is not { } folder) return;
            try { await BackupService.VerifyFolderCopyAsync(project, folder, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (NotificationService.WasExceptionReported(error)) { }
            catch (Exception error) { _interaction.Notify(error.Message, error: true); }
        }, () => IsFolderCopy && CanBackupSelected);
        _allCommands.Add(VerifySelectedCopyCommand);
        HotkeyBackupCommand = PageCommand(HotkeyBackupCoreAsync);
        ConfigSettingsCommand = PageCommand(ConfigSettingsCoreAsync);
        DeleteProjectCommand = PageCommand(DeleteProjectCoreAsync);
    }

    internal async Task SaveFolderDescriptionAsync(BackupConfig? project, ManagedFolder folder, string text)
    {
        // Serialize successive edits without disabling the command the user clicked to leave the editor.
        await _descriptionSave.WaitAsync();
        try
        {
            if (project is null || !Configs.Contains(project) || !project.SourceFolders.Contains(folder) || folder.Description == text) return;
            var before = folder.Description;
            var wasInitialized = folder.HasInitializedDescription;
            await ConfigEditTransaction.ApplyAsync(() =>
            {
                folder.Description = text;
                if (IsBedrockProject(project)) folder.HasInitializedDescription = true;
            }, () =>
            {
                folder.Description = before;
                folder.HasInitializedDescription = wasInitialized;
            },
                () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"));
        }
        catch (Exception error)
        {
            if (!NotificationService.WasExceptionReported(error)) _interaction.Notify(error.Message, error: true);
        }
        finally { _descriptionSave.Release(); }
    }

    private IAsyncRelayCommand<ManagedFolder> ItemCommand(Func<ManagedFolder, CancellationToken, Task> action)
    {
        var command = new AsyncRelayCommand<ManagedFolder>((folder, token) =>
            _commands.RunAsync(inner =>
            {
                if (folder is null || !_context.Contains(folder)) return Task.CompletedTask;
                SetSelectedFolder(folder, true);
                return action(folder, inner);
            }, token), folder => folder is not null && _context.Contains(folder) && CanExecuteActions);
        _allCommands.Add(command);
        return command;
    }

    private IAsyncRelayCommand PageCommand(Func<CancellationToken, Task> action)
    {
        var command = new AsyncRelayCommand(token => _commands.RunAsync(inner =>
            CurrentConfig is not null ? action(inner) : Task.CompletedTask, token), () => CanExecuteActions);
        _allCommands.Add(command);
        return command;
    }

    private Task EditFoldersAsync(Action edit, CancellationToken token)
    {
        var config = CurrentConfig ?? throw new InvalidOperationException(I18n.GetString("FolderManager_InvalidContext"));
        var before = config.SourceFolders.ToArray();
        var selected = _selectedFolder;
        var current = ConfigService.CurrentConfig;
        var tracking = current.DiscoveryTracking;
        return ConfigEditTransaction.ApplyAsync(() =>
        {
            edit();
            foreach (var removed in before.Except(config.SourceFolders))
                current.DiscoveryTracking = DiscoveryTrackingService.ForRemoval(current.DiscoveryTracking, removed.Path);
        }, () =>
        {
            current.DiscoveryTracking = tracking;
            config.SourceFolders.Clear();
            foreach (var folder in before) config.SourceFolders.Add(folder);
            if (ReferenceEquals(CurrentConfig, config)) SetSelectedFolder(selected, false);
        }, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
    }

    private Task RemoveFolderCoreAsync(ManagedFolder folder, CancellationToken token)
        => EditFoldersAsync(() => RemoveFolder(folder), token);

    private Task ToggleFavoriteCoreAsync(ManagedFolder folder, CancellationToken token)
    {
        var previous = folder.IsFavorite;
        return ConfigEditTransaction.ApplyAsync(() => folder.IsFavorite = !previous, () => folder.IsFavorite = previous,
            () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
    }

    private Task PinFolderCoreAsync(ManagedFolder folder, CancellationToken token)
        => EditFoldersAsync(() => PinFolderToTop(folder), token);

    private Task OpenFolderCoreAsync(ManagedFolder folder, CancellationToken token)
    {
        if (!TryOpenFolder(folder)) throw new IOException(I18n.GetString("Common_Failed"));
        return Task.CompletedTask;
    }

    private Task OpenMiniWindowCoreAsync(ManagedFolder folder, CancellationToken token)
    {
        TryOpenMiniWindow(folder);
        return Task.CompletedTask;
    }

    private Task ShowDetailsCoreAsync(ManagedFolder folder, CancellationToken token)
        => _interaction.ShowDetailsAsync(CurrentConfig!, folder, token);

    private async Task DeleteProjectCoreAsync(CancellationToken token)
    {
        var project = CurrentConfig!;
        if (!await _interaction.ConfirmAsync(I18n.GetString("ConfigSettingsDialog_DeleteConfirmTitle"),
                I18n.Format(IsFolderCopy ? "FolderCopy_DeleteProjectConfirmation" : "ProjectMenu_DeleteConfirmation", project.Name), token, destructive: true)) return;
        if (!ReferenceEquals(CurrentConfig, project)) return;
        await BackupProjectDeletionService.DeleteAsync(project, token);
    }

    private Task ConfigSettingsCoreAsync(CancellationToken token)
        => _interaction.ShowConfigSettingsAsync(CurrentConfig!, token);

    private async Task RenameFolderCoreAsync(ManagedFolder folder, CancellationToken token)
    {
        var name = await _interaction.RequestRenameAsync(folder, token);
        token.ThrowIfCancellationRequested();
        if (name is null) return;
        var preview = FolderRenameService.PreviewRename(folder, name);
        if (!preview.IsValid) throw new InvalidOperationException(preview.Message);
        var result = await FolderRenameService.RenameAsync(folder, name, token);
        if (!result.Success) throw new IOException(result.Message);
        token.ThrowIfCancellationRequested();
        SetSelectedFolder(null, false);
        RefreshCurrentFoldersView();
        SetPendingFolderPath(result.NewPath);
        PendingFolderSelectionRequested?.Invoke();
        _interaction.Notify(result.Message);
    }

    private async Task EditSourceScopeCoreAsync(ManagedFolder folder, CancellationToken token)
    {
        var before = folder.SourceScope;
        var scope = await _interaction.EditScopeAsync(CurrentConfig!, folder, token);
        token.ThrowIfCancellationRequested();
        if (scope is null) return;
        await FolderScopeEditController.ApplyAsync(before, scope, BackupSourceRootSafetyPolicy.IsBroadRoot(folder.Path),
            (broad, ct) => ConfirmAsync(broad ? "SourceScopeEditor_BroadRootTitle" : "SourceScopeEditor_ExpandTitle",
                broad ? "SourceScopeEditor_BroadRootContent" : "SourceScopeEditor_ExpandContent", ct, true),
            value => folder.SourceScope = value, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
    }

    private async Task ClearMinecraftRegionSelectionAsync(ManagedFolder folder, CancellationToken token)
    {
        if (CurrentConfig is not { } project || !MinecraftRegionBackupPolicy.AppliesTo(project)
            || folder.MinecraftRegionSelection is null) return;
        var draft = new ConfigSettingsDraftService(project);
        if (!await ConfirmAsync("MinecraftRegionBackup_ClearTitle", "MinecraftRegionBackup_ClearMessage", token, destructive: true)) return;
        draft.Draft.SourceFolders.Single(source => source.Id == folder.Id).MinecraftRegionSelection = null;
        var result = await draft.CommitAsync(token);
        if (!result.Success) _interaction.Notify(result.ErrorMessage, error: true);
    }

    private async Task ChangeIconCoreAsync(ManagedFolder folder, CancellationToken token)
    {
        var source = await _interaction.PickIconAsync(token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(source)) return;
        var destination = Path.Combine(folder.Path, "icon.png");
        var bytes = await File.ReadAllBytesAsync(source, token);
        var original = File.Exists(destination) ? await File.ReadAllBytesAsync(destination, token) : null;
        if (original is not null && !await _interaction.ConfirmAsync(
            I18n.GetString("FolderManager_ReplaceCover_Title"),
            I18n.Format("FolderManager_ReplaceCover_Content", destination), token, destructive: true,
            primaryButtonText: I18n.GetString("FolderManager_ReplaceCover_Button")))
        {
            return;
        }

        var previousPath = folder.CoverImagePath;
        token.ThrowIfCancellationRequested();
        try
        {
            await AtomicFileService.WriteAsync(destination, (stream, ct) => stream.WriteAsync(bytes.AsMemory(), ct).AsTask(), token);
            await ConfigEditTransaction.ApplyAsync(() =>
            {
                folder.CoverImagePath = string.Empty;
                folder.CoverImagePath = destination;
            }, () => folder.CoverImagePath = previousPath, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"));
        }
        catch
        {
            if (original is not null) await AtomicFileService.WriteAsync(destination, (stream, ct) => stream.WriteAsync(original.AsMemory(), ct).AsTask());
            else if (File.Exists(destination)) File.Delete(destination);
            throw;
        }
    }

    private async Task AddSingleFolderCoreAsync(CancellationToken token)
    {
        var config = CurrentConfig!;
        var signature = NativeHistoryConfigLease.Signature(config);
        var path = await PickFolderAsync("AddSingle", token);
        if (string.IsNullOrWhiteSpace(path)) return;
        var candidates = BuildPluginDiscoverCandidates([new ManagedFolder { Path = path, DisplayName = FolderNameConflictService.ResolveDisplayName(null, path) }]);
        await ImportCandidatesAsync(candidates, token, config, signature);
    }

    private async Task AddSubFoldersCoreAsync(CancellationToken token)
    {
        var config = CurrentConfig!;
        var signature = NativeHistoryConfigLease.Signature(config);
        var path = await PickFolderAsync("AddSubFolders", token);
        if (string.IsNullOrWhiteSpace(path)) return;
        // Directory enumeration can block on removable/network volumes.
        var paths = await Task.Run(() => Directory.GetDirectories(path), token);
        token.ThrowIfCancellationRequested();
        var candidates = BuildPluginDiscoverCandidates(paths.Select(p => new ManagedFolder { Path = p, DisplayName = Path.GetFileName(p) }));
        await ImportCandidatesAsync(candidates, token, config, signature);
    }

    private async Task PluginDiscoverCoreAsync(CancellationToken token)
    {
        var config = CurrentConfig!;
        if (RecipeTrackingService.Owns(config))
        {
            await MessageAsync("FolderManager_PluginDiscover_ConfirmTitle", "Discovery_Tracking_Managed", token);
            return;
        }
        var signature = NativeHistoryConfigLease.Signature(config);
        PluginService.Initialize();
        var path = await PickFolderAsync("PluginDiscover", token);
        if (string.IsNullOrWhiteSpace(path)) return;
        var choices = await FolderRewind.Services.Plugins.V3.PluginV3DiscoveryService.DiscoverFoldersAsync(config, path, token);
        token.ThrowIfCancellationRequested();
        var available = choices.Where(item => !RecipeTrackingService.Manages(config.Kind.OwnerId, item.CandidateId)).ToArray();
        if (choices.Count != available.Length)
        {
            await MessageAsync("FolderManager_PluginDiscover_ConfirmTitle", "Discovery_Tracking_Managed", token);
            if (available.Length == 0) return;
        }
        var discovered = available.Select(item => item.Folder).ToArray();
        if (discovered.Length == 0)
        {
            await MessageAsync("FolderManager_PluginDiscover_NoResultTitle", "FolderManager_PluginDiscover_NoResultContent", token);
            return;
        }
        var candidates = BuildPluginDiscoverCandidates(discovered, distinguishNames: true);
        var origin = config.DiscoveryOrigin == null ? null : ConfigSnapshotMapper.Copy(config.DiscoveryOrigin);
        if (candidates.ToAdd.Count > 0)
        {
            var existing = discovered.Where(item => config.SourceFolders.Any(source => string.Equals(source.Path, item.Path, StringComparison.OrdinalIgnoreCase))).ToArray();
            var warnings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var tracking = ConfigService.CurrentConfig.DiscoveryTracking;
            foreach (var candidate in candidates.ToAdd)
            {
                var matches = available.Where(item => DiscoveryPathPolicy.Equals(item.Folder.Path, candidate.Path)).ToArray();
                var sameSet = origin != null && matches.Any(item => item.CandidateId == origin.Identity.SetId);
                var reviewed = sameSet && origin!.ReviewedBaseline.Sources.Any(source =>
                    DiscoveryPathPolicy.Equals(candidate.Path, source.NormalizedRootPath));
                if (tracking.WasExcluded(candidate.Path) || reviewed
                    || matches.Any(item => tracking.WasPluginDeleted(config.Kind.OwnerId, item.CandidateId)))
                    warnings[candidate.Path] = I18n.GetString("Discovery_Tracking_Excluded");
                else if (matches.Length != 1 || ConfigService.CurrentConfig.BackupConfigs.Any(p =>
                    p.SourceFolders.Any(folder => DiscoveryPathPolicy.Equals(folder.Path, candidate.Path))))
                    warnings[candidate.Path] = I18n.GetString("Discovery_Tracking_Existing");
                else if (matches[0].IsAuxiliary)
                    warnings[candidate.Path] = I18n.GetString("WorldTools_Auxiliary");
                if (sameSet && !reviewed)
                    origin!.ReviewedBaseline.Sources.Add(new() { NormalizedRootPath = candidate.Path });
            }
            var selected = await _interaction.ChooseDiscoveredAsync(candidates.ToAdd, existing, warnings, token);
            if (selected is null) return;
            candidates.ToAdd.RemoveAll(item => !selected.Contains(item));
        }
        token.ThrowIfCancellationRequested();
        if (candidates.ToAdd.Count == 0 && candidates.UnsafePaths.Count == 0 && candidates.DuplicateDisplayNames.Count == 0)
            await MessageAsync("FolderManager_PluginDiscover_NoNewTitle", "FolderManager_PluginDiscover_NoNewContent", token);
        await ImportCandidatesAsync(candidates, token, config, signature, origin);
    }

    private async Task ImportCandidatesAsync(PluginDiscoverCandidatesResult candidates, CancellationToken token,
        BackupConfig config, string signature, DiscoveryOrigin? reviewed = null)
    {
        if (candidates.ToAdd.Count > 0)
        {
            if (config.StorageMode == BackupStorageMode.FolderCopy &&
                !await ChooseCopySlotsAsync(config, candidates.ToAdd, token)) return;
            await BackupSetupCoordinator.AddSourcesAsync(config, signature, candidates.ToAdd, token, reviewedOrigin: reviewed);
        }
        token.ThrowIfCancellationRequested();
        await SuggestPluginAsync(candidates.ToAdd, token);
        if (candidates.DuplicateDisplayNames.Count > 0)
            await _interaction.MessageAsync(I18n.GetString("FolderManager_DuplicateDisplayName_Title"),
                I18n.Format("FolderManager_DuplicateDisplayName_BatchContent", CurrentConfig?.Name ?? string.Empty,
                    string.Join(Environment.NewLine, candidates.DuplicateDisplayNames.Distinct().Order().Select(n => $"- {n}"))), token);
        await ShowUnsafeAsync(candidates.UnsafePaths, token);
    }

    private async Task<bool> ChooseCopySlotsAsync(BackupConfig project, IReadOnlyList<ManagedFolder> candidates, CancellationToken token)
    {
        var usedSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in project.SourceFolders)
            if (BackupSetupCoordinator.TryGetCopySlot(source, out var existing)) usedSlots.Add(existing);
        foreach (var source in candidates)
        {
            var valid = BackupSetupCoordinator.TryGetCopySlot(source, out var slot);
            var occupied = valid && await Task.Run(() => SlotHasFiles(Path.Combine(project.DestinationPath, slot)), token);
            while (!valid || occupied || usedSlots.Contains(slot))
            {
                var choice = await _interaction.RequestCopySlotNameAsync(source, project.DestinationPath, slot, token);
                if (choice is null) return false;
                source.CopyFolderName = choice;
                valid = BackupSetupCoordinator.TryGetCopySlot(source, out slot);
                occupied = valid && await Task.Run(() => SlotHasFiles(Path.Combine(project.DestinationPath, slot)), token);
            }
            source.CopyFolderName = slot;
            usedSlots.Add(slot);
        }
        return true;

        static bool SlotHasFiles(string path) => File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
    }

    private async Task SuggestPluginAsync(IEnumerable<ManagedFolder> folders, CancellationToken token)
    {
        if (!TryMarkNeedMineRewindSuggestion(folders)) return;
        if (await ConfirmAsync("FolderManager_MineRewindHint_Title", "FolderManager_MineRewindHint_Content", token))
            NavigationService.NavigateTo("Settings", NavigationService.SettingsMinecraftPresetTarget);
    }

    private Task ShowUnsafeAsync(IEnumerable<string> paths, CancellationToken token)
        => paths.Any() ? _interaction.MessageAsync(I18n.GetString("Common_Failed"),
            I18n.Format("FolderManager_SourceDestinationOverlap_Content", string.Join(Environment.NewLine, paths.Distinct().Select(p => $"- {p}"))), token)
            : Task.CompletedTask;

    private async Task<string?> PickFolderAsync(string key, CancellationToken token)
    {
        var path = await _interaction.PickFolderAsync("FolderRewind.FolderManager." + key, token);
        token.ThrowIfCancellationRequested();
        return path;
    }

    private Task MessageAsync(string title, string message, CancellationToken token)
        => _interaction.MessageAsync(I18n.GetString(title), I18n.GetString(message), token);
    private Task<bool> ConfirmAsync(string title, string message, CancellationToken token, bool destructive = false)
        => _interaction.ConfirmAsync(I18n.GetString(title), I18n.GetString(message), token, destructive);

    private void NotifyActionState()
    {
        OnPropertyChanged(nameof(IsFolderCopy));
        OnPropertyChanged(nameof(IsVersionHistory));
        OnPropertyChanged(nameof(CanExecuteActions));
        OnPropertyChanged(nameof(CanBackupConfig));
        OnPropertyChanged(nameof(CanBackupSelected));
        foreach (var command in _allCommands) command.NotifyCanExecuteChanged();
    }

    private Task RunBackupAsync(BackupRequest? request, CancellationToken token) =>
        _commands.RunAsync(async inner =>
        {
            await ExecuteBackupAsync(request, inner);
            if (!inner.IsCancellationRequested && request is not null && ReferenceEquals(CurrentConfig, request.Project)
                && BackupComment.Trim() == request.Comment) BackupComment = string.Empty;
        }, token);

    private async Task ExecuteBackupAsync(BackupRequest? request, CancellationToken token, BackupInvocationOptions? options = null)
    {
        token.ThrowIfCancellationRequested();
        if (request is null || !_context.IsCurrent(request)) return;
        options ??= BackupInvocationOptions.ForManual(request.Comment);
        if (request.Folder is { } folder)
            await BackupService.BackupFolderAsync(request.Project, folder, options);
        else
            await BackupService.BackupConfigAsync(request.Project, options);
    }

    private async Task HotkeyBackupCoreAsync(CancellationToken token)
    {
        if (_selectedFolder is not { } folder) return;
        var request = _context.CaptureBackup(folder, BackupComment);
        await ExecuteBackupAsync(request, token, BackupInvocationOptions.ForPluginHotkey().WithComment(BuildHotkeyBackupComment()));
        if (!token.IsCancellationRequested && request is not null && ReferenceEquals(CurrentConfig, request.Project)
            && BackupComment.Trim() == request.Comment) BackupComment = string.Empty;
    }
}
