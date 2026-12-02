using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record ProjectSettingsCatalogObservation(CloudRepositoryDiscoveryTarget Target, HistoryConfigId ConfigId,
    ProjectSettingsCatalog Catalog, bool IsCurrent);
internal sealed record ProjectSettingsChoice(ProjectSettingsFields Field, SourceId? Source = null);
internal sealed record ProjectSettingsDifference(ProjectSettingsChoice Choice, string DisplayName, string LocalValue, string CloudValue, bool CanApply);
internal sealed record ProjectSettingsReview(CloudRepositoryDiscoveryTarget Target, ProjectSettingsSnapshot Snapshot, string ProjectRevision,
    ImmutableArray<ProjectSettingsDifference> Differences, int UnboundSources);

internal static class ProjectSettingsReviewService
{
    internal static async Task<ProjectSettingsCatalogObservation> BrowseAsync(HistoryConfigId id, CloudRepositoryDiscoveryTarget target,
        RcloneExecutionContext connection, CancellationToken token)
    {
        RequireTarget(target, connection);
        var cache = ProjectSettingsPublicationService.Store(id, target.Key);
        try
        {
            var catalog = await new ProjectSettingsRemote(connection, id).ReadCatalogAsync(token).ConfigureAwait(false);
            RequireTarget(target, connection);
            cache.SaveCatalog(catalog);
            return new(target, id, catalog, true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or System.Text.Json.JsonException)
        {
            LogService.LogWarning(CloudCommandSecurity.Redact(error.Message), nameof(ProjectSettingsReviewService));
            return new(target, id, cache.LoadCatalog() ?? new([], []), false);
        }
    }

    internal static ProjectSettingsReview Review(BackupConfig config, ProjectSettingsCatalogObservation observation, string id)
    {
        if (!observation.ConfigId.Matches(config.Id)) throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
        var snapshot = observation.Catalog.Candidates.Single(candidate => candidate.SnapshotId == id);
        var content = snapshot.Content;
        var differences = ImmutableArray.CreateBuilder<ProjectSettingsDifference>();
        void Add(ProjectSettingsFields field, string? local, string? remote, bool supported = true, SourceId? source = null, string? name = null)
        {
            if (remote is null || local == remote) return;
            var label = Label(field);
            if (name is not null) label += " · " + name;
            differences.Add(new(new(field, source), label, local ?? "", remote, observation.IsCurrent && supported));
        }
        Add(ProjectSettingsFields.ProjectName, config.Name, content.ProjectName);
        if (content.Kind is { } kind)
        {
            var options = PluginService.GetAllSupportedConfigKinds(includeEncrypted: true);
            var selected = options.FirstOrDefault(option => option.Kind.OwnerId == kind.OwnerId && option.Kind.KindId == kind.KindId);
            var supported = selected is not null && (string.IsNullOrEmpty(selected.RequiredPluginId)
                || PluginV3RuntimeService.IsActive(new PluginId(selected.RequiredPluginId)));
            Add(ProjectSettingsFields.Kind, DescribeKind(new(config.Kind.OwnerId, config.Kind.KindId)), DescribeKind(kind), supported);
        }
        if (content.BackupFilters is { } filters)
        {
            var include = config.Filters.BackupFilterMode == BackupFilterMode.Whitelist;
            var configured = include ? config.Filters.BackupWhitelist : config.Filters.Blacklist;
            var local = new ProjectSettingsFilterGroup(include, [.. configured.Select(rule => new ProjectSettingsFilter(rule.Pattern, rule.Target))]);
            Add(ProjectSettingsFields.BackupFilters, DescribeFilters(local), DescribeFilters(filters), !config.Filters.UseRegex);
        }
        var bound = config.SourceFolders.ToDictionary(source => new SourceId(Guid.Parse(source.Id)));
        var missing = 0;
        foreach (var source in content.Sources)
        {
            if (!bound.TryGetValue(source.Id, out var local)) { missing++; continue; }
            Add(ProjectSettingsFields.SourceNames, local.DisplayName, source.Name, source: source.Id, name: local.DisplayName);
            if (source.Scope is { } scope)
                Add(ProjectSettingsFields.SourceScopes, DescribeScope(new(local.SourceScope.Mode == BackupSourceScopeMode.Include,
                    [.. local.SourceScope.IncludePatterns])), DescribeScope(scope), source: source.Id, name: local.DisplayName);
        }
        return new(observation.Target, snapshot, config.ConfigRevision, differences.ToImmutable(), missing);
    }

    internal static async Task ApplyAsync(ProjectSettingsReview review, IReadOnlyCollection<ProjectSettingsChoice> choices,
        RcloneExecutionContext connection, CancellationToken token, BackupConfig? destinationDraft = null)
    {
        if (choices.Count == 0 || choices.Distinct().Count() != choices.Count
            || choices.Any(choice => !review.Differences.Any(diff => diff.CanApply && diff.Choice == choice)))
            throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
        RequireTarget(review.Target, connection);
        var id = review.Snapshot.ConfigId;
        var catalog = await new ProjectSettingsRemote(connection, id).ReadCatalogAsync(token).ConfigureAwait(false);
        var cloud = catalog.Candidates.SingleOrDefault(candidate => candidate.SnapshotId == review.Snapshot.SnapshotId);
        if (cloud is null || !ProjectSettingsSnapshotCodec.Encode(cloud).AsSpan().SequenceEqual(ProjectSettingsSnapshotCodec.Encode(review.Snapshot)))
            throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
        var selected = choices.ToHashSet();
        var fields = selected.Aggregate(ProjectSettingsFields.None, (flags, choice) => flags | choice.Field);
        var sources = cloud.Content.Sources.Select(source => source with
        {
            Name = selected.Contains(new(ProjectSettingsFields.SourceNames, source.Id)) ? source.Name : null,
            Scope = selected.Contains(new(ProjectSettingsFields.SourceScopes, source.Id)) ? source.Scope : null
        }).Where(source => source.Name is not null || source.Scope is not null).ToImmutableArray();
        var content = cloud.Content with { Sources = sources };
        await UiDispatcherService.RunOnUiAsync(async () =>
        {
            var current = ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(config => id.Matches(config.Id));
            if (current is null || current.ConfigRevision != review.ProjectRevision)
                throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
            void RequireCurrent()
            {
                token.ThrowIfCancellationRequested();
                RequireTarget(review.Target, connection);
                if (current.Cloud.ConnectionProfileId != review.Target.ProfileId
                    || CloudConnectionCatalog.RemoteRoot(ConfigService.CurrentConfig, current) != review.Target.RemoteRoot
                    || !ReferenceEquals(current, ConfigService.CurrentConfig.BackupConfigs.SingleOrDefault(config => id.Matches(config.Id))))
                    throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
            }
            if (destinationDraft is not null)
            {
                RequireTarget(review.Target, connection);
                if (destinationDraft.Id != current.Id || destinationDraft.Cloud.ConnectionProfileId != review.Target.ProfileId
                    || CloudConnectionCatalog.RemoteRoot(ConfigService.CurrentConfig, destinationDraft) != review.Target.RemoteRoot)
                    throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
                ProjectSettingsProjection.Apply(destinationDraft, content, fields);
                return;
            }
            RequireCurrent();
            var draft = new ConfigSettingsDraftService(current);
            ProjectSettingsProjection.Apply(draft.Draft, content, fields);
            var result = await draft.CommitAsync(token, RequireCurrent);
            if (!result.Success) throw new IOException(result.ErrorMessage, result.Exception);
        }).ConfigureAwait(false);
    }

    internal static IEnumerable<(ProjectSettingsFields Field, string Value)> Describe(ProjectSettingsContent content)
    {
        if (content.ProjectName is { } name) yield return (ProjectSettingsFields.ProjectName, name);
        if (content.Kind is { } kind) yield return (ProjectSettingsFields.Kind, DescribeKind(kind));
        if (content.BackupFilters is { } filters) yield return (ProjectSettingsFields.BackupFilters, DescribeFilters(filters));
        foreach (var source in content.Sources)
        {
            if (source.Name is { } displayName) yield return (ProjectSettingsFields.SourceNames, displayName + " · " + source.Id);
            if (source.Scope is { } scope) yield return (ProjectSettingsFields.SourceScopes, (source.Name ?? source.Id.ToString()) + " · " + DescribeScope(scope));
        }
    }

    internal static string Label(ProjectSettingsFields field) => I18n.GetString("CloudProjectSettings_" + field);
    private static string DescribeKind(ProjectSettingsKind kind) => kind.OwnerId + "/" + kind.KindId;
    private static string DescribeFilters(ProjectSettingsFilterGroup filters) =>
        I18n.GetString(filters.Include ? "CloudProjectSettings_Include" : "CloudProjectSettings_Exclude") + "\n"
        + string.Join("\n", filters.Rules.Select(rule => rule.Pattern + " · " + I18n.GetString("CloudProjectSettings_Filter" + rule.Target)));
    private static string DescribeScope(ProjectSettingsScope scope) => !scope.Include
        ? I18n.GetString("CloudProjectSettings_WholeSource")
        : I18n.GetString("CloudProjectSettings_Include") + "\n" + string.Join("\n", scope.Patterns);

    private static void RequireTarget(CloudRepositoryDiscoveryTarget target, RcloneExecutionContext connection)
    {
        connection.RequireUnchanged();
        if (CloudRepositoryDiscoveryTarget.FromConnection(connection, target.ProfileId, target.ProfileRevision) != target
            || target.ProfileId is { } profile && !ConfigService.CurrentConfig.CloudConnections.Any(item => item.Id == profile && item.ProfileRevision == target.ProfileRevision))
            throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_Stale"));
    }
}
