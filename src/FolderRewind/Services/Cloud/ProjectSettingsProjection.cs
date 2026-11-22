using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace FolderRewind.Services;

internal sealed record ProjectSettingsProjectionResult(ProjectSettingsContent? Content, ProjectSettingsFields Skipped);

internal static class ProjectSettingsProjection
{
    internal static ProjectSettingsProjectionResult Read(BackupConfig config, ProjectSettingsFields fields)
    {
        var skipped = ProjectSettingsFields.None;
        string? name = null;
        ProjectSettingsKind? kind = null;
        ProjectSettingsFilterGroup? rules = null;
        if (fields.HasFlag(ProjectSettingsFields.ProjectName))
        {
            if (ProjectSettingsSnapshotCodec.IsDisplayName(config.Name)) name = config.Name;
            else skipped |= ProjectSettingsFields.ProjectName;
        }
        if (fields.HasFlag(ProjectSettingsFields.Kind))
        {
            if (ProjectSettingsSnapshotCodec.IsKindId(config.Kind.OwnerId) && ProjectSettingsSnapshotCodec.IsKindId(config.Kind.KindId))
                kind = new(config.Kind.OwnerId, config.Kind.KindId);
            else skipped |= ProjectSettingsFields.Kind;
        }
        if (fields.HasFlag(ProjectSettingsFields.BackupFilters))
        {
            var include = config.Filters.BackupFilterMode == BackupFilterMode.Whitelist;
            var configured = include ? config.Filters.BackupWhitelist : config.Filters.Blacklist;
            var validated = configured.Select(rule => (Rule: rule, Portable: ProjectSettingsSnapshotCodec.PortablePattern(rule.Pattern))).ToArray();
            if (!Enum.IsDefined(config.Filters.BackupFilterMode) || config.Filters.UseRegex || validated.Length > 128
                || validated.Any(pair => pair.Rule.SemanticsVersion != 2 || !Enum.IsDefined(pair.Rule.Target) || pair.Portable is null))
                skipped |= ProjectSettingsFields.BackupFilters;
            else rules = new(include, [.. validated.Select(pair => new ProjectSettingsFilter(pair.Portable!, pair.Rule.Target))]);
        }
        var sources = ImmutableArray.CreateBuilder<ProjectSettingsSource>();
        var scopeFields = fields & (ProjectSettingsFields.SourceNames | ProjectSettingsFields.SourceScopes);
        if (scopeFields != ProjectSettingsFields.None)
        {
            var bound = config.SourceFolders.Where(source => Guid.TryParse(source.Id, out var id) && id != Guid.Empty)
                .GroupBy(source => Guid.Parse(source.Id)).OrderBy(group => group.Key).ToArray();
            if (bound.Length > 128 || bound.Length != config.SourceFolders.Count) skipped |= scopeFields;
            foreach (var item in bound.Take(128).Where(group => group.Count() == 1))
            {
                var source = item.Single();
                string? sourceName = null;
                ProjectSettingsScope? scope = null;
                if (fields.HasFlag(ProjectSettingsFields.SourceNames))
                {
                    if (ProjectSettingsSnapshotCodec.IsDisplayName(source.DisplayName)) sourceName = source.DisplayName;
                    else skipped |= ProjectSettingsFields.SourceNames;
                }
                if (fields.HasFlag(ProjectSettingsFields.SourceScopes))
                {
                    var sourceScope = source.SourceScope;
                    var patterns = sourceScope.IncludePatterns.Select(ProjectSettingsSnapshotCodec.PortablePattern).ToArray();
                    if (sourceScope.Mode == BackupSourceScopeMode.All) scope = new(false, []);
                    else if (sourceScope.Mode == BackupSourceScopeMode.Include && patterns.Length is > 0 and <= 128 && patterns.All(pattern => pattern is not null))
                        scope = new(true, [.. patterns.Select(pattern => pattern!)]);
                    else skipped |= ProjectSettingsFields.SourceScopes;
                }
                if (sourceName is not null || scope is not null) sources.Add(new(new SourceId(item.Key), sourceName, scope));
            }
        }
        return new(name is null && kind is null && rules is null && sources.Count == 0 ? null : new(name, kind, rules, sources.ToImmutable()), skipped);
    }

    internal static void Apply(BackupConfig draft, ProjectSettingsContent content, ProjectSettingsFields fields)
    {
        if (fields.HasFlag(ProjectSettingsFields.ProjectName) && content.ProjectName is { } name) draft.Name = name;
        if (fields.HasFlag(ProjectSettingsFields.Kind) && content.Kind is { } kind
            && (draft.Kind.OwnerId != kind.OwnerId || draft.Kind.KindId != kind.KindId))
        {
            var selected = PluginService.GetAllSupportedConfigKinds(includeEncrypted: true).FirstOrDefault(option =>
                option.Kind.OwnerId == kind.OwnerId && option.Kind.KindId == kind.KindId);
            if (selected is null || !string.IsNullOrEmpty(selected.RequiredPluginId)
                && !PluginV3RuntimeService.IsActive(new PluginId(selected.RequiredPluginId)))
                throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_NotAvailable"));
            PluginService.ApplyConfigKind(draft, selected, applyEncryption: false);
        }
        if (fields.HasFlag(ProjectSettingsFields.BackupFilters) && content.BackupFilters is { } filters)
        {
            if (draft.Filters.UseRegex) throw new InvalidOperationException(I18n.GetString("CloudProjectSettings_NotAvailable"));
            var rules = new System.Collections.ObjectModel.ObservableCollection<PathFilterRule>(
                filters.Rules.Select(rule => new PathFilterRule(rule.Pattern, rule.Target)));
            draft.Filters.BackupFilterMode = filters.Include ? BackupFilterMode.Whitelist : BackupFilterMode.Blacklist;
            if (filters.Include) draft.Filters.BackupWhitelist = rules;
            else draft.Filters.Blacklist = rules;
        }
        if ((fields & (ProjectSettingsFields.SourceNames | ProjectSettingsFields.SourceScopes)) == ProjectSettingsFields.None) return;
        var bound = draft.SourceFolders.ToDictionary(source => new SourceId(Guid.Parse(source.Id)));
        foreach (var source in content.Sources)
        {
            if (!bound.TryGetValue(source.Id, out var destination)) continue;
            if (fields.HasFlag(ProjectSettingsFields.SourceNames) && source.Name is { } selectedName) destination.DisplayName = selectedName;
            if (fields.HasFlag(ProjectSettingsFields.SourceScopes) && source.Scope is { } scope)
            {
                destination.SourceScope = new()
                {
                    Mode = scope.Include ? BackupSourceScopeMode.Include : BackupSourceScopeMode.All,
                    IncludePatterns = new(scope.Patterns)
                };
            }
        }
    }
}
