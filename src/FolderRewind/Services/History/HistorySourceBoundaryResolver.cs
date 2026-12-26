using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
using FolderRewind.Plugin.Runtime.Operations;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record HistorySourceBoundaryResolution(
    FilterSettings EffectiveFilters,
    BackupScopeSettings EffectiveScope,
    ManagedFolder EffectiveFolder,
    EffectiveSourceBoundarySnapshot Boundary,
    ConfigSnapshot ConfigSnapshot,
    FolderSnapshot FolderSnapshot,
    PluginId? ActivePluginId,
    IReadOnlyList<PluginDiagnostic> Diagnostics,
    bool IsBlocked)
{
    public EffectiveSourceBoundarySnapshot? CopyExclusions { get; init; }
}

/// <summary>Resolves the authoritative managed boundary shared by capture, restore, checkout and merge.</summary>
internal static class HistorySourceBoundaryResolver
{
    public static ValueTask<HistorySourceBoundaryResolution> ResolveAsync(
        BackupConfig originalConfig,
        ManagedFolder originalFolder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(originalConfig);
        ArgumentNullException.ThrowIfNull(originalFolder);
        cancellationToken.ThrowIfCancellationRequested();
        return new PluginV3BackupPolicySnapshot(originalConfig).ResolveBoundaryAsync(originalFolder, cancellationToken);
    }

    internal static async ValueTask<HistorySourceBoundaryResolution> ResolveFrozenAsync(
        BackupConfig project, ManagedFolder folder, ConfigSnapshot configSnapshot, FolderSnapshot folderSnapshot,
        CancellationToken cancellationToken)
    {
        var savedSelection = MinecraftRegionBackupPolicy.UsesSavedSelection(project, folder);
        var selectedScope = ConfigSnapshotMapper.Copy(BackupSourceScopePolicy.SelectPluginScope(project, folder)) ?? new();
        var filters = ConfigSnapshotMapper.Copy(project.Filters);
        var owner = configSnapshot.Kind.OwnerId;
        var isCore = string.Equals(owner.Value, "folderrewind.core", StringComparison.Ordinal);
        var pluginId = new PluginId(owner.Value);
        var runtime = PluginV3RuntimeService.Runtime;
        var runtimeState = isCore ? PluginRuntimeState.Active : runtime.GetSnapshot(pluginId).State;
        var activePluginId = isCore || runtimeState != PluginRuntimeState.Active ? null : (PluginId?)pluginId;
        var diagnostics = new List<PluginDiagnostic>();
        EffectiveSourceBoundarySnapshot? copyExclusions = null;
        HistorySourceBoundaryResolution ScopeFailure(string code, IReadOnlyDictionary<string, string>? arguments = null) =>
            Blocked(filters, selectedScope, folder, configSnapshot, folderSnapshot, activePluginId, diagnostics,
                savedSelection ? "backup.minecraft_region_selection_unavailable" : code, "BackupScope", owner.Value, arguments);

        if (!isCore && runtimeState == PluginRuntimeState.Active)
        {
            using var filePolicyLease = runtime.TryAcquire<IFilePolicyCapability>(
                pluginId,
                capability => capability.Kind == configSnapshot.Kind,
                cancellationToken);
            if (filePolicyLease is not null)
            {
                try
                {
                    using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
                    var policy = await filePolicyLease.Capability.ResolveAsync(
                        new FilePolicyRequest(configSnapshot, folderSnapshot),
                        filePolicyLease.Context).ConfigureAwait(false);
                    if (project.StorageMode == BackupStorageMode.FolderCopy)
                    {
                        // Mandatory exclusions remain active even when a user whitelist selects the same file.
                        var mandatory = new FilterSettings();
                        MergeFilePolicy(mandatory, policy);
                        copyExclusions = EffectiveSourceBoundaryFactory.Create(folder.Path, null, mandatory);
                    }
                    MergeFilePolicy(filters, policy);
                    diagnostics.AddRange(policy.Diagnostics);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return Blocked(filters, selectedScope, folder, configSnapshot, folderSnapshot, activePluginId,
                        diagnostics, "plugin.file_policy_failed", "FilePolicy", owner.Value,
                        new Dictionary<string, string> { ["error"] = ex.Message });
                }
            }
        }

        if (savedSelection)
        {
            var settings = selectedScope;
            if (!MinecraftRegionBackupPolicy.IsRegionScope(settings)
                || MinecraftRegionBackupPolicy.ReadSelection(settings) is not { } selection
                || activePluginId is null
                || !await CanResolveSelectionAsync(runtime, configSnapshot, folderSnapshot, selection, cancellationToken).ConfigureAwait(false))
                return ScopeFailure("plugin.backup_scope_parameters_invalid");
        }

        if (selectedScope.IsPluginScopeEnabled)
        {
            using var scopeLease = isCore
                ? null
                : runtime.TryAcquire<IBackupScopeCapability>(
                    pluginId,
                    capability => capability.Kind == configSnapshot.Kind,
                    cancellationToken);
            if (scopeLease is null)
                return ScopeFailure("plugin.backup_scope_mismatch");

            var backupScope = selectedScope;
            var descriptor = scopeLease.Capability.Scopes.SingleOrDefault(candidate =>
                string.Equals(candidate.Id.OwnerId.Value, backupScope.OwnerId, StringComparison.Ordinal)
                && string.Equals(candidate.Id.ScopeId, backupScope.ScopeId, StringComparison.Ordinal));
            if (descriptor is null
                || !TryBuildScopeParameters(
                    descriptor.FormSchema,
                    backupScope.Parameters ?? new Dictionary<string, string>(),
                    out var parameters))
                return ScopeFailure("plugin.backup_scope_parameters_invalid");
            try
            {
                using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
                var scope = await scopeLease.Capability.ResolveAsync(
                    new BackupScopeRequest(
                        configSnapshot,
                        folderSnapshot,
                        new BackupScopeId(new OwnerId(backupScope.OwnerId), backupScope.ScopeId),
                        parameters),
                    scopeLease.Context).ConfigureAwait(false);
                diagnostics.AddRange(scope.Diagnostics);
                if (scope.Readiness == OperationReadiness.Blocked)
                    return ScopeFailure("plugin.backup_scope_blocked");
                var effectivePatterns = folder.SourceScope.IsPartial
                    ? SourceScopeIntersection.Intersect(folder.SourceScope.IncludePatterns, scope.IncludePatterns, cancellationToken)
                    : BackupSourceScopePatternSet.NormalizeAndValidate(scope.IncludePatterns);
                folder.SourceScope = new BackupSourceScope
                {
                    Mode = BackupSourceScopeMode.Include,
                    IncludePatterns = new ObservableCollection<string>(
                        effectivePatterns)
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ScopeFailure("plugin.backup_scope_failed", new Dictionary<string, string> { ["error"] = ex.Message });
            }
        }

        return new(
            filters,
            selectedScope,
            folder,
            EffectiveSourceBoundaryFactory.Create(folder.Path, folder.SourceScope, filters),
            configSnapshot,
            folderSnapshot,
            activePluginId,
            diagnostics,
            IsBlocked: false) { CopyExclusions = copyExclusions };
    }

    private static async ValueTask<bool> CanResolveSelectionAsync(PluginRuntimeManager runtime, ConfigSnapshot config,
        FolderSnapshot folder, SpatialScopeSelectionMetadata selection, CancellationToken token)
    {
        var source = new SpatialPreviewSource(config, folder, Guid.NewGuid());
        var preview = new SpatialPreviewDispatcher(runtime);
        try
        {
            using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
            try
            {
                var description = await preview.DescribeAsync(source, token).ConfigureAwait(false);
                return MinecraftRegionBackupPolicy.MatchesWorld(selection, MinecraftRegionBackupPolicy.SelectionWorld(description));
            }
            finally { await preview.CloseAsync(source).ConfigureAwait(false); }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    private static HistorySourceBoundaryResolution Blocked(
        FilterSettings filters,
        BackupScopeSettings selectedScope,
        ManagedFolder folder,
        ConfigSnapshot configSnapshot,
        FolderSnapshot folderSnapshot,
        PluginId? activePluginId,
        List<PluginDiagnostic> diagnostics,
        string code,
        string capability,
        string owner,
        IReadOnlyDictionary<string, string>? arguments = null)
    {
        diagnostics.Add(new PluginDiagnostic(
            code,
            DiagnosticSeverity.Error,
            capability,
            owner,
            arguments ?? new Dictionary<string, string>()));
        return new(
            filters,
            selectedScope,
            folder,
            EffectiveSourceBoundaryFactory.Create(folder.Path, folder.SourceScope, filters),
            configSnapshot,
            folderSnapshot,
            activePluginId,
            diagnostics,
            IsBlocked: true);
    }

    private static bool TryBuildScopeParameters(
        JsonElement schema,
        IEnumerable<KeyValuePair<string, string>> values,
        out IReadOnlyDictionary<string, JsonElement> parameters)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var properties = schema.ValueKind == JsonValueKind.Object
                         && schema.TryGetProperty("properties", out var propertyElement)
                         && propertyElement.ValueKind == JsonValueKind.Object
            ? propertyElement
            : default;
        foreach (var pair in values)
        {
            var type = properties.ValueKind == JsonValueKind.Object
                       && properties.TryGetProperty(pair.Key, out var definition)
                       && definition.TryGetProperty("type", out var typeElement)
                ? typeElement.GetString()
                : "string";
            switch (type)
            {
                case "boolean" when bool.TryParse(pair.Value, out var boolean):
                    result[pair.Key] = JsonSerializer.SerializeToElement(boolean);
                    break;
                case "integer" when long.TryParse(pair.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer):
                    result[pair.Key] = JsonSerializer.SerializeToElement(integer);
                    break;
                case "boolean" or "integer":
                    parameters = new Dictionary<string, JsonElement>();
                    return false;
                default:
                    result[pair.Key] = JsonSerializer.SerializeToElement(pair.Value);
                    break;
            }
        }
        parameters = result;
        return true;
    }

    private static void MergeFilePolicy(FilterSettings filters, FilePolicyResult policy)
    {
        filters.Blacklist ??= new ObservableCollection<PathFilterRule>();
        filters.BackupWhitelist ??= new ObservableCollection<PathFilterRule>();
        foreach (var exclusion in policy.RequiredExclusions.Where(BackupSourceScopePatternSet.IsSafeRelativePattern))
            BackupFilterRulePolicy.AddDistinct(filters.Blacklist, exclusion);
        foreach (var exclusion in policy.TypedRequiredExclusions)
        {
            PathRuleMatcher.ValidateRules([exclusion]);
            if (BackupSourceScopePatternSet.IsSafeRelativePattern(exclusion.Pattern)) BackupFilterRulePolicy.AddDistinct(filters.Blacklist, exclusion);
        }
        if (filters.BackupFilterMode != BackupFilterMode.Whitelist) return;
        foreach (var inclusion in policy.RequiredInclusions.Where(BackupSourceScopePatternSet.IsSafeRelativePattern))
            BackupFilterRulePolicy.AddDistinct(filters.BackupWhitelist, inclusion);
        foreach (var inclusion in policy.TypedRequiredInclusions)
        {
            PathRuleMatcher.ValidateRules([inclusion]);
            if (BackupSourceScopePatternSet.IsSafeRelativePattern(inclusion.Pattern)) BackupFilterRulePolicy.AddDistinct(filters.BackupWhitelist, inclusion);
        }
    }
}
