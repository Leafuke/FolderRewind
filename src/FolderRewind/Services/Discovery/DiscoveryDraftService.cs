using FolderRewind.Models;
using FolderRewind.History.Storage;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Discovery;

public static class DiscoveryDraftService
{
    public static BackupConfigDraft CreateDraft(
        DiscoveredGameCandidate game,
        BackupSetCandidate backupSet,
        IEnumerable<BackupConfig>? existingConfigs,
        string manifestRevision,
        IReadOnlySet<string>? selectedResourceIds = null)
        => CreateDraftCore(game, backupSet, existingConfigs, manifestRevision, selectedResourceIds, null);

    internal static BackupConfigDraft CreateTrackingDraft(DiscoveredGameCandidate game, BackupSetCandidate set,
        IReadOnlyCollection<BackupConfig> owners)
        => CreateDraftCore(game, set, null, set.DiscoveryRevision, null, owners);

    private static BackupConfigDraft CreateDraftCore(DiscoveredGameCandidate game, BackupSetCandidate backupSet,
        IEnumerable<BackupConfig>? existingConfigs, string manifestRevision, IReadOnlySet<string>? selectedResourceIds,
        IReadOnlyCollection<BackupConfig>? owners)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(backupSet);

        var issues = new List<BackupConfigDraftIssue>();
        var blocked = DiscoveryTrackingService.ManualBlockReason(backupSet, owners);
        if (blocked.Length != 0) issues.Add(new() { Code = "managed-set", IsBlocking = true, Message = blocked });
        var existing = owners is null ? FindExistingConfiguration(backupSet, existingConfigs)
            : owners.Count == 1 ? owners.Single() : null;
        var plugin = backupSet.PluginDraftContext;
        if (existing == null && plugin != null && !PluginService.GetPluginEnabled(plugin.PluginId))
            issues.Add(new BackupConfigDraftIssue
            {
                Code = "missing-required-plugins",
                Message = I18n.Format("GameDiscovery_Draft_PluginsUnavailable", plugin.PluginId),
                IsBlocking = true
            });

        BackupConfig config;
        if (existing != null)
        {
            // Existing configurations are user-owned. A discovery review never reapplies a preset,
            // changes the display name, or changes the destination directory.
            config = new BackupConfig
            {
                Name = existing.Name,
                DestinationPath = existing.DestinationPath,
                StorageMode = existing.StorageMode,
                Kind = new ConfigKindReference
                {
                    OwnerId = existing.Kind.OwnerId,
                    KindId = existing.Kind.KindId
                },
                RequiredPluginId = existing.RequiredPluginId,
                IsEncrypted = existing.IsEncrypted,
                ProviderStates = CloneProviderStates(existing.ProviderStates),
                HostOrigin = new HostConfigOrigin
                {
                    TemplateId = existing.HostOrigin.TemplateId,
                    TemplateName = existing.HostOrigin.TemplateName,
                    DiscoveryProviderId = existing.HostOrigin.DiscoveryProviderId,
                    DiscoveryCandidateId = existing.HostOrigin.DiscoveryCandidateId
                }
            };
        }
        else
        {
            config = new BackupConfig
            {
                Name = backupSet.DisplayName,
                DestinationPath = ConfigService.BuildDefaultDestinationPath(backupSet.DisplayName),
                Kind = plugin == null ? new ConfigKindReference() : new ConfigKindReference
                {
                    OwnerId = plugin.Kind.OwnerId, KindId = plugin.Kind.KindId
                },
                RequiredPluginId = plugin?.PluginId ?? string.Empty
            };
        }

        var plans = DiscoveryResourcePlanner.CreatePlans(backupSet.Resources, selectedResourceIds);
        var selectedResources = backupSet.Resources
            .Where(resource => plans.Any(plan => plan.ResourceIds.Contains(resource.ResourceId, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        ApplyPluginDraftContext(config, existing, backupSet, issues, selectedResources.Any(r => !r.IsAuxiliary));
        if (existing == null && plans.Count == 0)
        {
            issues.Add(new BackupConfigDraftIssue
            {
                Code = "no-supported-resources",
                Message = I18n.GetString("GameDiscovery_Draft_NoResources"),
                IsBlocking = true
            });
        }

        foreach (var folder in CreateManagedFolders(plans, backupSet.PluginDraftContext))
        {
            config.SourceFolders.Add(folder);
        }
        var discoveredBaseline = BuildReviewedBaseline(backupSet.Resources);
        config.DiscoveryOrigin = new DiscoveryOrigin
        {
            Identity = CloneIdentity(backupSet.Identity),
            ReviewedBaseline = discoveredBaseline,
            PresetShareId = existing?.DiscoveryOrigin?.PresetShareId ?? string.Empty,
            PresetVersion = existing?.DiscoveryOrigin?.PresetVersion ?? string.Empty,
            ManifestRevision = string.IsNullOrWhiteSpace(backupSet.DiscoveryRevision)
                ? manifestRevision ?? string.Empty
                : backupSet.DiscoveryRevision
        };

        if (existing == null && config.IsEncrypted && !EncryptionService.HasStoredPassword(config.Id))
        {
            issues.Add(new BackupConfigDraftIssue
            {
                Code = "encryption-password-required",
                Message = I18n.GetString("GameDiscovery_Draft_PasswordRequired"),
                IsBlocking = true
            });
        }

        IReadOnlyList<DiscoverySourceChange> discoveryChanges = Array.Empty<DiscoverySourceChange>();
        var reconciliation = BackupConfigDraftReconciliation.NewConfiguration;
        if (existing != null)
        {
            discoveryChanges = DiscoveryThreeWayReviewService.ReviewSelection(
                existing.DiscoveryOrigin?.ReviewedBaseline,
                BuildCurrentSources(existing),
                discoveredBaseline,
                plans,
                selectedResourceIds == null ? [] : selectedResources);
            reconciliation = discoveryChanges.Count == 0
                ? BackupConfigDraftReconciliation.UpToDate
                : BackupConfigDraftReconciliation.NewResources;
        }

        return new BackupConfigDraft
        {
            Game = game,
            BackupSet = backupSet,
            ProposedConfig = config,
            ExistingConfig = existing,
            ExistingSignature = existing == null ? "" : NativeHistoryConfigLease.Signature(existing),
            Reconciliation = reconciliation,
            SelectedResources = selectedResources,
            DiscoveryChanges = discoveryChanges,
            Issues = issues
        };
    }

    public static async Task<BackupConfigDraftCommitResult> CommitAsync(IEnumerable<BackupConfigDraft> drafts)
    {
        var selected = (drafts ?? Array.Empty<BackupConfigDraft>())
            .Where(draft => draft.IsSelected)
            .ToList();
        var blocking = selected.SelectMany(draft => draft.Issues).FirstOrDefault(issue => issue.IsBlocking);
        if (blocking != null)
        {
            return new BackupConfigDraftCommitResult { ErrorMessage = blocking.Message };
        }
        if (!selected.Any(draft => draft.IsCommittable))
        {
            return new BackupConfigDraftCommitResult { Success = true };
        }

        var newConfigs = selected
            .Where(draft => draft.Reconciliation == BackupConfigDraftReconciliation.NewConfiguration)
            .Select(draft => draft.ProposedConfig)
            .ToList();
        var validationError = BackupSetupCoordinator.ValidateNewProjects(newConfigs);
        if (string.IsNullOrWhiteSpace(validationError)) validationError = ValidateCommit(selected, newConfigs);
        if (!string.IsNullOrWhiteSpace(validationError))
        {
            return new BackupConfigDraftCommitResult { ErrorMessage = validationError };
        }

        var roots = new List<(BackupConfig Config, string Parent, ProjectBackupRootReservation Reservation)>();
        var keep = false;
        try
        {
            validationError = await ValidateBoundariesAsync(selected, newConfigs);
            if (validationError.Length > 0) return new() { ErrorMessage = validationError };
            var directory = ConfigService.ConfigDirectory;
            foreach (var config in newConfigs)
            {
                if (config.StorageMode == BackupStorageMode.FolderCopy)
                {
                    foreach (var folder in config.SourceFolders)
                        if (BackupSetupCoordinator.TryGetCopySlot(folder, out var slot)) folder.CopyFolderName = slot;
                    continue;
                }
                var parent = config.DestinationPath;
                var reservation = await Task.Run(() => ProjectBackupRootReservation.Reserve(parent, new(config.Id)));
                roots.Add((config, parent, reservation));
                using var storage = await ProjectArchiveStorage.Ownership.PinAsync(new(config.Id), [reservation.Root], CancellationToken.None);
                await Task.Run(() => reservation.Record(directory));
                config.DestinationPath = reservation.Root;
            }
            validationError = BackupSetupCoordinator.ValidateNewProjects(newConfigs);
            if (validationError.Length == 0) validationError = ValidateCommit(selected, newConfigs);
            if (validationError.Length > 0) return new() { ErrorMessage = validationError };
            var committed = CommitSelected(selected);
            keep = committed.Success;
            if (!keep && roots.Count > 0 && !(await ConfigService.SaveAsync(publishSavedEvent: false)).Success)
            {
                // A queued snapshot may contain the failed edit. Preserve each claimed root
                // when the compensated configuration cannot be confirmed on disk.
                keep = true;
                return new() { ErrorMessage = I18n.GetString("Setup_SaveUncertain") };
            }
            return committed;
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        { return new() { ErrorMessage = I18n.GetString("BackupStorage_OwnershipUnavailable") }; }
        finally
        {
            foreach (var item in roots)
            {
                if (keep) item.Reservation.Keep();
                else item.Config.DestinationPath = item.Parent;
                item.Reservation.Dispose();
            }
        }
    }

    private static BackupConfigDraftCommitResult CommitSelected(IReadOnlyList<BackupConfigDraft> selected)
    {
        var addedConfigs = new List<BackupConfig>();
        var addedFolders = new List<(BackupConfig Config, ManagedFolder Folder)>();
        var removedFolders = new List<(BackupConfig Config, ManagedFolder Folder, int Index)>();
        var updateSnapshots = new List<(ManagedFolder Folder, BackupSourceScope SourceScope)>();
        var originSnapshots = new List<(BackupConfig Config, DiscoveryOrigin? Origin)>();
        var app = ConfigService.CurrentConfig;
        var priorTracking = app.DiscoveryTracking;
        var transaction = DiscoveryDraftTransaction.Execute(
            apply: () =>
            {
                foreach (var draft in selected.Where(draft => draft.IsCommittable))
                {
                    if (draft.Reconciliation == BackupConfigDraftReconciliation.NewConfiguration)
                    {
                        CompleteProposedOriginReview(draft.ProposedConfig, draft.ProposedConfig.DiscoveryOrigin, Array.Empty<string>());
                        ConfigService.CurrentConfig.BackupConfigs.Add(draft.ProposedConfig);
                        addedConfigs.Add(draft.ProposedConfig);
                        continue;
                    }
                    if (draft.ExistingConfig == null)
                    {
                        continue;
                    }

                    originSnapshots.Add((draft.ExistingConfig, CloneOrigin(draft.ExistingConfig.DiscoveryOrigin)));
                    ApplyDiscoveryChanges(draft, addedFolders, removedFolders, updateSnapshots);
                    var trackedRoots = draft.ExistingConfig.DiscoveryOrigin?.ReviewedBaseline.Sources
                        .Select(source => source.NormalizedRootPath)
                        .Concat(draft.ExistingConfig.DiscoveryOrigin.ReviewedBaseline.UserOverrides
                            .Select(item => item.NormalizedRootPath))
                        .ToList() ?? new List<string>();
                    CompleteProposedOriginReview(
                        draft.ExistingConfig,
                        draft.ProposedConfig.DiscoveryOrigin,
                        trackedRoots);
                }
                // Preserve explicit exclusions even if the resource disappears during this scan.
                // Otherwise it could be classified as an entirely new root when it returns.
                var missing = originSnapshots.SelectMany(snapshot =>
                    (snapshot.Origin?.ReviewedBaseline.Sources ?? []).Where(source =>
                        !snapshot.Config.SourceFolders.Any(folder => PathsEqual(folder.Path, source.NormalizedRootPath)))
                    .Select(source => source.NormalizedRootPath)).Concat(removedFolders.Select(item => item.Folder.Path))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (missing.Length > 0)
                {
                    var next = priorTracking.Copy();
                    foreach (var path in missing) next.Exclude(path);
                    app.DiscoveryTracking = next;
                }
            },
            rollback: () =>
            {
                app.DiscoveryTracking = priorTracking;
                Rollback(addedConfigs, addedFolders, removedFolders, updateSnapshots, originSnapshots);
            },
            save: () =>
            {
                var result = ConfigService.SaveWithResult(publishSavedEvent: false);
                return new DiscoveryDraftTransactionResult(result.Success, result.ErrorMessage);
            });
        if (!transaction.Success)
        {
            return new BackupConfigDraftCommitResult { ErrorMessage = transaction.ErrorMessage };
        }

        ConfigService.PublishSaved();
        return new BackupConfigDraftCommitResult
        {
            Success = true,
            AddedConfigurationCount = addedConfigs.Count,
            AddedSourceCount = addedFolders.Count + addedConfigs.Sum(config => config.SourceFolders.Count),
            AddedConfigurationIds = addedConfigs.Select(config => config.Id).ToArray()
        };
    }

    public static BackupConfig PrepareNewSetupDraft(BackupConfigDraft draft)
    {
        var error = ValidateOwnership(draft);
        if (error.Length > 0) throw new InvalidOperationException(error);
        if (draft.Reconciliation != BackupConfigDraftReconciliation.NewConfiguration || draft.Issues.Any(i => i.IsBlocking && i.Code != "encryption-password-required"))
            throw new InvalidOperationException(I18n.GetString("Setup_DraftInvalid"));
        CompleteProposedOriginReview(draft.ProposedConfig, draft.ProposedConfig.DiscoveryOrigin, Array.Empty<string>());
        return draft.ProposedConfig;
    }

    private static IReadOnlyList<ManagedFolder> CreateManagedFolders(
        IReadOnlyList<DiscoveredSourcePlan> plans,
        PluginDiscoveryDraftContext? pluginContext)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ManagedFolder>();
        foreach (var plan in plans)
        {
            var baseName = FolderNameConflictService.ResolveDisplayName(plan.DisplayName, plan.FixedRoot);
            var name = string.IsNullOrWhiteSpace(baseName) ? I18n.GetString("GameDiscovery_DefaultResourceName") : baseName;
            var suffix = 2;
            while (!names.Add(name))
            {
                name = $"{baseName} ({suffix++})";
            }
            var folder = new ManagedFolder
            {
                Path = plan.FixedRoot,
                DisplayName = name,
                CoverImagePath = ResolveDefaultCoverImagePath(plan.FixedRoot),
                SourceScope = new BackupSourceScope
                {
                    Mode = plan.ScopeMode,
                    IncludePatterns = new ObservableCollection<string>(plan.IncludePatterns)
                }
            };
            folder.ProviderStates = MergeFolderProviderStates(pluginContext, plan.ResourceIds);
            result.Add(folder);
        }
        return result;
    }

    private static string ResolveDefaultCoverImagePath(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return string.Empty;
        }
        try
        {
            var iconPath = System.IO.Path.Combine(folderPath, "icon.png");
            return System.IO.File.Exists(iconPath) ? iconPath : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static BackupConfig? FindExistingConfiguration(
        BackupSetCandidate backupSet,
        IEnumerable<BackupConfig>? configs)
    {
        var owners = DiscoveryTrackingService.Owners(backupSet, configs ?? []);
        return owners.Count == 1 ? owners[0] : null;
    }

    private static string ValidateCommit(
        IReadOnlyList<BackupConfigDraft> selectedDrafts,
        IReadOnlyList<BackupConfig> newConfigs)
    {
        if (newConfigs.Any(config => string.IsNullOrWhiteSpace(config.Name)))
        {
            return I18n.GetString("GameDiscovery_Draft_NameRequired");
        }
        if (newConfigs.Any(config => string.IsNullOrWhiteSpace(config.DestinationPath)))
        {
            return I18n.GetString("GameDiscovery_Draft_DestinationRequired");
        }
        if (newConfigs.Any(config => config.SourceFolders.Count == 0))
        {
            return I18n.GetString("GameDiscovery_Draft_SourceRequired");
        }

        var existingNames = ConfigService.CurrentConfig.BackupConfigs
            .Select(config => config.Name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (newConfigs.GroupBy(config => config.Name.Trim(), StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)
            || newConfigs.Any(config => existingNames.Contains(config.Name.Trim())))
        {
            return I18n.GetString("GameDiscovery_Draft_DuplicateName");
        }
        var existingDestinations = ConfigService.CurrentConfig.BackupConfigs
            .Select(config => FolderNameConflictService.NormalizeDestinationPath(config.DestinationPath))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newDestinations = newConfigs
            .Select(config => ProjectBackupRootReservation.NormalizeRoot(config.DestinationPath))
            .ToList();
        if (newDestinations.GroupBy(path => path, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)
            || newDestinations.Any(existingDestinations.Contains))
        {
            return I18n.GetString("GameDiscovery_Draft_DuplicateDestination");
        }

        foreach (var draft in selectedDrafts.Where(draft => draft.IsCommittable))
        {
            var ownershipError = ValidateOwnership(draft);
            if (ownershipError.Length != 0) return ownershipError;
            var config = draft.Reconciliation == BackupConfigDraftReconciliation.NewConfiguration
                ? draft.ProposedConfig
                : draft.ExistingConfig;
            if (config == null || config.StorageMode == BackupStorageMode.FolderCopy)
            {
                continue;
            }

            var folders = draft.Reconciliation == BackupConfigDraftReconciliation.NewConfiguration
                ? draft.ProposedConfig.SourceFolders.AsEnumerable()
                : draft.DiscoveryChanges
                    .Where(change => change.IsSelected && change.IsActionable && change.Discovered != null)
                    .Select(change => CreateManagedFolder(
                        change.Discovered!,
                        draft.ProposedConfig.SourceFolders.FirstOrDefault(folder => PathsEqual(folder.Path, change.NormalizedRootPath))?.DisplayName))
                    .ToList();
            foreach (var folder in folders)
            {
                var destination = config.DestinationPath;
                if (!BackupStoragePathService.TryResolveBackupStoragePaths(
                        destination,
                        folder.DisplayName,
                        folder.Path,
                        out _,
                        out var backupSubDir,
                        out var metadataDir))
                {
                    return string.Format(I18n.GetString("GameDiscovery_Draft_StoragePathInvalid"), folder.DisplayName);
                }

                var overlap = BackupPathOverlapPolicy.Validate(folder.Path, backupSubDir, metadataDir);
                if (!overlap.IsSafe)
                {
                    return string.Format(I18n.GetString("GameDiscovery_Draft_StoragePathOverlap"), folder.DisplayName, overlap.SourcePath, overlap.TargetPath);
                }
            }
        }
        return string.Empty;
    }

    private static string ValidateOwnership(BackupConfigDraft draft)
    {
        var reason = DiscoveryTrackingService.ManualBlockReason(draft.BackupSet);
        if (reason.Length > 0) return reason;
        var existing = FindExistingConfiguration(draft.BackupSet, ConfigService.CurrentConfig.BackupConfigs);
        if (!ReferenceEquals(existing, draft.ExistingConfig)
            || existing != null && NativeHistoryConfigLease.Signature(existing) != draft.ExistingSignature
            || draft.SelectedResources.Any(resource => !resource.WasExcluded
                && DiscoveryTrackingService.IsExcluded(draft.BackupSet, resource)
                && (existing == null || !existing.SourceFolders.Any(folder => PathsEqual(folder.Path, resource.FixedRoot)))))
            return I18n.GetString("SettingsProject_Stale");
        return "";
    }

    private static async Task<string> ValidateBoundariesAsync(IReadOnlyList<BackupConfigDraft> selected,
        IReadOnlyList<BackupConfig> newConfigs)
    {
        foreach (var draft in selected)
        {
            var config = draft.ProposedConfig;
            IEnumerable<ManagedFolder> affected = config.SourceFolders;
            if (draft.ExistingConfig != null)
            {
                config = ConfigSnapshotMapper.Copy(draft.ExistingConfig);
                ApplyDiscoveryChanges(draft, [], [], [], config);
                var changed = draft.DiscoveryChanges.Where(c => c.IsSelected && c.IsActionable && c.Discovered != null)
                    .Select(c => c.NormalizedRootPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var updates = config.SourceFolders.Where(f => changed.Contains(DiscoveryResourcePlanner.NormalizePath(f.Path))).ToList();
                var error = BackupSetupCoordinator.ValidateSources(config, updates, config.SourceFolders.Except(updates));
                if (error.Length != 0) return error;
                var all = ConfigService.CurrentConfig.BackupConfigs.Concat(newConfigs);
                if (!FolderCopyProjectLayout.SourcesOutsideOtherCopies(config.Id, updates, all))
                    return I18n.GetString("Setup_PathOverlap");
                if (config.StorageMode == BackupStorageMode.FolderCopy)
                {
                    error = FolderCopyProjectLayout.Validate(config, all);
                    var additions = updates.Where(update => !draft.ExistingConfig.SourceFolders.Any(
                        old => PathsEqual(old.Path, update.Path))).ToArray();
                    if (error.Length == 0)
                        error = await Task.Run(() => BackupSetupCoordinator.ValidateFreshCopySlots(config, additions));
                    if (error.Length != 0) return error;
                }
                affected = updates;
            }
            foreach (var folder in affected)
            {
                var result = await PluginV3BackupSourceResolver.ResolveAsync(config, folder);
                if (result.IsBoundaryBlocked)
                    return result.Diagnostics.Count > 0 ? string.Join(", ", result.Diagnostics.Select(d => d.Code))
                        : I18n.GetString("Setup_DraftInvalid");
            }
        }
        return "";
    }

    private static void ApplyDiscoveryChanges(
        BackupConfigDraft draft,
        ICollection<(BackupConfig Config, ManagedFolder Folder)> addedFolders,
        ICollection<(BackupConfig Config, ManagedFolder Folder, int Index)> removedFolders,
        ICollection<(ManagedFolder Folder, BackupSourceScope SourceScope)> updateSnapshots,
        BackupConfig? preview = null)
    {
        var config = preview ?? draft.ExistingConfig!;
        foreach (var change in draft.DiscoveryChanges.Where(change => change.IsActionable && change.IsSelected))
        {
            var existingFolder = config.SourceFolders.FirstOrDefault(folder => PathsEqual(folder.Path, change.NormalizedRootPath));
            if (change.Discovered == null)
            {
                if (existingFolder != null)
                {
                    var index = config.SourceFolders.IndexOf(existingFolder);
                    config.SourceFolders.Remove(existingFolder);
                    removedFolders.Add((config, existingFolder, index));
                }
                continue;
            }

            if (existingFolder == null)
            {
                var proposed = draft.ProposedConfig.SourceFolders
                    .FirstOrDefault(folder => PathsEqual(folder.Path, change.NormalizedRootPath));
                var proposedName = proposed?.DisplayName;
                var folder = CreateManagedFolder(change.Discovered, proposedName);
                if (proposed != null)
                {
                    folder.ProviderStates = CloneProviderStates(proposed.ProviderStates);
                }
                folder.DisplayName = UniqueFolderName(config, folder.DisplayName);
                if (config.StorageMode == BackupStorageMode.FolderCopy && BackupSetupCoordinator.TryGetCopySlot(folder, out var slot))
                    folder.CopyFolderName = slot;
                config.SourceFolders.Add(folder);
                addedFolders.Add((config, folder));
                continue;
            }

            updateSnapshots.Add((existingFolder, CloneSourceScope(existingFolder.SourceScope)));
            existingFolder.SourceScope = ScopeFrom(change.Discovered);
        }
    }

    private static void CompleteProposedOriginReview(
        BackupConfig config,
        DiscoveryOrigin? proposedOrigin,
        IEnumerable<string> previouslyTrackedRoots)
    {
        if (proposedOrigin == null)
        {
            return;
        }
        var completed = CloneOrigin(proposedOrigin)!;
        completed.ReviewedBaseline = DiscoveryThreeWayReviewService.CompleteReview(
            completed.ReviewedBaseline,
            BuildCurrentSources(config),
            previouslyTrackedRoots);
        config.DiscoveryOrigin = completed;
    }

    private static IReadOnlyList<ReviewedDiscoverySource> BuildCurrentSources(BackupConfig config) =>
        config.SourceFolders.Where(folder => DiscoveryPathPolicy.IsValidOrReport(folder.Path)).Select(folder => new ReviewedDiscoverySource
        {
            NormalizedRootPath = DiscoveryResourcePlanner.NormalizePath(folder.Path),
            Mode = folder.SourceScope?.Mode ?? BackupSourceScopeMode.All,
            IncludePatterns = new ObservableCollection<string>(folder.SourceScope?.IncludePatterns
                ?? new ObservableCollection<string>())
        }).ToList();

    private static ManagedFolder CreateManagedFolder(ReviewedDiscoverySource source, string? displayName = null) => new()
    {
        Path = source.NormalizedRootPath,
        DisplayName = string.IsNullOrWhiteSpace(displayName)
            ? FolderNameConflictService.ResolveDisplayName(string.Empty, source.NormalizedRootPath)
            : displayName,
        CoverImagePath = ResolveDefaultCoverImagePath(source.NormalizedRootPath),
        SourceScope = ScopeFrom(source)
    };

    private static BackupSourceScope ScopeFrom(ReviewedDiscoverySource source) => new()
    {
        Mode = source.Mode,
        IncludePatterns = new ObservableCollection<string>(source.IncludePatterns)
    };

    private static string UniqueFolderName(BackupConfig config, string requested)
    {
        var baseName = string.IsNullOrWhiteSpace(requested) ? I18n.GetString("GameDiscovery_DefaultResourceName") : requested;
        var candidate = baseName;
        var suffix = 2;
        while (config.SourceFolders.Any(folder =>
                   string.Equals(folder.DisplayName, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{baseName} ({suffix++})";
        }
        return candidate;
    }

    private static bool PathsEqual(string left, string right) => DiscoveryPathPolicy.Equals(left, right);

    private static BackupSourceScope CloneSourceScope(BackupSourceScope source) => new()
    {
        Mode = source?.Mode ?? BackupSourceScopeMode.All,
        IncludePatterns = new ObservableCollection<string>(source?.IncludePatterns ?? new ObservableCollection<string>())
    };

    private static void ApplyPluginDraftContext(
        BackupConfig config,
        BackupConfig? existing,
        BackupSetCandidate backupSet,
        ICollection<BackupConfigDraftIssue> issues,
        bool hasPrimary)
    {
        var context = backupSet.PluginDraftContext;
        if (context == null)
        {
            return;
        }
        var targetKind = existing?.Kind ?? config.Kind;
        if (!string.Equals(targetKind.OwnerId, context.Kind.OwnerId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(targetKind.KindId, context.Kind.KindId, StringComparison.Ordinal))
        {
            issues.Add(new BackupConfigDraftIssue
            {
                Code = "plugin-config-kind-mismatch",
                Message = string.Format(I18n.GetString("GameDiscovery_Draft_KindMismatch"), targetKind.OwnerId, targetKind.KindId, context.Kind.OwnerId, context.Kind.KindId),
                IsBlocking = true
            });
            return;
        }

        if (hasPrimary)
            foreach (var pair in context.ConfigProviderStates)
                config.ProviderStates[pair.Key] = CloneProviderState(pair.Value);
        config.HostOrigin.DiscoveryProviderId = context.ProviderId;
        config.HostOrigin.DiscoveryCandidateId = context.CandidateId;
        if (existing == null)
        {
            config.RequiredPluginId = context.PluginId;
        }
    }

    private static Dictionary<string, ProviderStatePayload> MergeFolderProviderStates(
        PluginDiscoveryDraftContext? context,
        IEnumerable<string> resourceIds)
    {
        var states = new Dictionary<string, ProviderStatePayload>(StringComparer.OrdinalIgnoreCase);
        if (context == null)
        {
            return states;
        }
        foreach (var resourceId in resourceIds)
        {
            if (!context.FolderProviderStatesByResourceId.TryGetValue(resourceId, out var resourceStates))
            {
                continue;
            }
            foreach (var pair in resourceStates)
            {
                states.TryAdd(pair.Key, CloneProviderState(pair.Value));
            }
        }
        return states;
    }

    private static Dictionary<string, ProviderStatePayload> CloneProviderStates(
        IEnumerable<KeyValuePair<string, ProviderStatePayload>>? states)
    {
        return (states ?? new Dictionary<string, ProviderStatePayload>()).ToDictionary(
            pair => pair.Key,
            pair => CloneProviderState(pair.Value),
            StringComparer.OrdinalIgnoreCase);
    }

    private static ProviderStatePayload CloneProviderState(ProviderStatePayload state) => new()
    {
        SchemaVersion = state.SchemaVersion,
        Data = state.Data.Clone()
    };

    private static DiscoverySetIdentity CloneIdentity(DiscoverySetIdentity source) => new()
    {
        ProviderId = source?.ProviderId ?? string.Empty,
        DefinitionId = source?.DefinitionId ?? string.Empty,
        SetId = source?.SetId ?? string.Empty,
        ExternalIds = new Dictionary<string, string>(
            source?.ExternalIds ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase)
    };

    private static ReviewedDiscoveryBaseline BuildReviewedBaseline(
        IEnumerable<BackupResourceCandidate> resources)
    {
        var materialized = (resources ?? Array.Empty<BackupResourceCandidate>()).ToList();
        var allResourceIds = materialized
            .Where(DiscoveryPresentationService.CanSelect)
            .Where(resource => resource.FixedRootExists)
            .Select(resource => resource.ResourceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new ReviewedDiscoveryBaseline
        {
            Sources = new ObservableCollection<ReviewedDiscoverySource>(
                DiscoveryResourcePlanner.CreatePlans(materialized, allResourceIds).Select(plan =>
                    new ReviewedDiscoverySource
                    {
                        NormalizedRootPath = plan.FixedRoot,
                        Mode = plan.ScopeMode,
                        IncludePatterns = new ObservableCollection<string>(plan.IncludePatterns),
                        ResourceIds = new ObservableCollection<string>(plan.ResourceIds)
                    }))
        };
    }

    private static ReviewedDiscoveryBaseline CloneBaseline(ReviewedDiscoveryBaseline source) =>
        DiscoveryThreeWayReviewService.Clone(source);

    private static DiscoveryOrigin? CloneOrigin(DiscoveryOrigin? source)
    {
        if (source == null)
        {
            return null;
        }
        return new DiscoveryOrigin
        {
            Identity = CloneIdentity(source.Identity),
            ReviewedBaseline = CloneBaseline(source.ReviewedBaseline),
            PresetShareId = source.PresetShareId,
            PresetVersion = source.PresetVersion,
            ManifestRevision = source.ManifestRevision
        };
    }

    private static void Rollback(
        IEnumerable<BackupConfig> addedConfigs,
        IEnumerable<(BackupConfig Config, ManagedFolder Folder)> addedFolders,
        IEnumerable<(BackupConfig Config, ManagedFolder Folder, int Index)> removedFolders,
        IEnumerable<(ManagedFolder Folder, BackupSourceScope SourceScope)> updateSnapshots,
        IEnumerable<(BackupConfig Config, DiscoveryOrigin? Origin)> originSnapshots)
    {
        foreach (var snapshot in originSnapshots.Reverse())
        {
            snapshot.Config.DiscoveryOrigin = snapshot.Origin;
        }
        foreach (var snapshot in updateSnapshots.Reverse())
        {
            snapshot.Folder.SourceScope = snapshot.SourceScope;
        }
        foreach (var removed in removedFolders.Reverse())
        {
            removed.Config.SourceFolders.Insert(removed.Index, removed.Folder);
        }
        foreach (var added in addedFolders.Reverse())
        {
            added.Config.SourceFolders.Remove(added.Folder);
        }
        foreach (var config in addedConfigs.Reverse())
        {
            ConfigService.CurrentConfig.BackupConfigs.Remove(config);
        }
    }
}
