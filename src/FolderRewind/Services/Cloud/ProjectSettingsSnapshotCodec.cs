using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderRewind.Services;

[Flags]
internal enum ProjectSettingsFields { None = 0, ProjectName = 1, Kind = 2, SourceNames = 4, BackupFilters = 8, SourceScopes = 16 }
internal sealed record ProjectSettingsKind(string OwnerId, string KindId);
internal sealed record ProjectSettingsFilter(string Pattern, PathFilterTarget Target);
internal sealed record ProjectSettingsFilterGroup(bool Include, ImmutableArray<ProjectSettingsFilter> Rules);
internal sealed record ProjectSettingsScope(bool Include, ImmutableArray<string> Patterns);
internal sealed record ProjectSettingsSource(SourceId Id, string? Name, ProjectSettingsScope? Scope);
internal sealed record ProjectSettingsContent(string? ProjectName, ProjectSettingsKind? Kind,
    ProjectSettingsFilterGroup? BackupFilters, ImmutableArray<ProjectSettingsSource> Sources);
internal sealed record ProjectSettingsSnapshot(int FormatVersion, HistoryConfigId ConfigId, string SnapshotId,
    DateTimeOffset PublishedAtUtc, ImmutableArray<string> Parents, string ContentSha256, ProjectSettingsContent Content);
internal sealed record ProjectSettingsCatalog(ImmutableArray<ProjectSettingsSnapshot> All, ImmutableArray<ProjectSettingsSnapshot> Candidates);

internal static class ProjectSettingsSnapshotCodec
{
    internal const int MaxSnapshotBytes = 192 * 1024;
    internal const int MaxSnapshots = 512;
    internal const ProjectSettingsFields AllFields = ProjectSettingsFields.ProjectName | ProjectSettingsFields.Kind
        | ProjectSettingsFields.SourceNames | ProjectSettingsFields.BackupFilters | ProjectSettingsFields.SourceScopes;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static ProjectSettingsSnapshot Create(HistoryConfigId id, string snapshotId, DateTimeOffset now,
        IEnumerable<string> parents, ProjectSettingsContent content)
        => new(1, id, snapshotId, now.ToUniversalTime(), [.. parents.Order(StringComparer.Ordinal)], Fingerprint(content), content);

    internal static string Fingerprint(ProjectSettingsContent content)
    {
        ValidateContent(content);
        return HistoryPackCodec.ComputeSha256(JsonSerializer.SerializeToUtf8Bytes(content, Json));
    }

    internal static byte[] Encode(ProjectSettingsSnapshot snapshot)
    {
        if (snapshot.FormatVersion != 1 || !IsId(snapshot.ConfigId.Value) || !IsId(snapshot.SnapshotId)
            || snapshot.PublishedAtUtc.Offset != TimeSpan.Zero || snapshot.PublishedAtUtc == default
            || snapshot.Parents.IsDefault || snapshot.Parents.Length >= MaxSnapshots
            || snapshot.Parents.Any(parent => !IsId(parent) || parent == snapshot.SnapshotId)
            || !snapshot.Parents.SequenceEqual(snapshot.Parents.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            || snapshot.ContentSha256 != Fingerprint(snapshot.Content))
            throw Invalid();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (bytes.Length > MaxSnapshotBytes) throw Invalid();
        return bytes;
    }

    internal static ProjectSettingsSnapshot Decode(byte[] bytes, HistoryConfigId id, string snapshotId)
    {
        if (bytes.Length is 0 or > MaxSnapshotBytes) throw Invalid();
        var snapshot = JsonSerializer.Deserialize<ProjectSettingsSnapshot>(bytes, Json) ?? throw Invalid();
        if (snapshot.ConfigId != id || snapshot.SnapshotId != snapshotId || !bytes.AsSpan().SequenceEqual(Encode(snapshot))) throw Invalid();
        return snapshot;
    }

    internal static ProjectSettingsCatalog Project(IEnumerable<ProjectSettingsSnapshot> snapshots)
    {
        var all = snapshots.ToImmutableArray();
        if (all.Length > MaxSnapshots || all.Select(item => item.ConfigId).Distinct().Count() > 1
            || all.Select(item => item.SnapshotId).Distinct(StringComparer.Ordinal).Count() != all.Length)
            throw Invalid();
        var waiting = all.ToDictionary(item => item.SnapshotId, item => item.Parents.Length, StringComparer.Ordinal);
        var children = all.SelectMany(item => item.Parents.Select(parent => (parent, child: item.SnapshotId))).ToLookup(pair => pair.parent);
        if (children.Any(group => !waiting.ContainsKey(group.Key))) throw Invalid();
        var ready = new Queue<string>(waiting.Where(item => item.Value == 0).Select(item => item.Key));
        int visited = 0;
        while (ready.TryDequeue(out var id))
        {
            visited++;
            foreach (var (_, child) in children[id])
                if (--waiting[child] == 0) ready.Enqueue(child);
        }
        if (visited != all.Length) throw Invalid();
        return new(all, [.. all.Where(item => !children.Contains(item.SnapshotId)).OrderByDescending(item => item.PublishedAtUtc)
            .ThenBy(item => item.SnapshotId, StringComparer.Ordinal)]);
    }

    internal static bool IsId(string? id) => Guid.TryParseExact(id, "N", out var parsed) && parsed != Guid.Empty
        && id == parsed.ToString("N");
    internal static bool IsDisplayName(string? name) => name is { Length: > 0 and <= 160 } && name == name.Trim()
        && !name.Any(c => char.IsControl(c) || c is '\\' or '/' or ':' or '%' or '$' or '~');
    internal static bool IsKindId(string? id) => id is { Length: > 0 and <= 128 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    internal static string? PortablePattern(string? value)
    {
        if (value is not { Length: > 0 and <= 512 } || value != value.Trim()
            || value.Any(c => char.IsControl(c) || c is ':' or '<' or '>' or '|' or '"' or '%' or '$' or '~')) return null;
        var pattern = value.Replace('\\', '/');
        var relative = pattern.StartsWith("./", StringComparison.Ordinal) ? pattern[2..] : pattern;
        return relative.Split('/').Any(part => part is "" or "." or ".." || part != part.Trim()) ? null : pattern;
    }

    private static void ValidateContent(ProjectSettingsContent content)
    {
        if (content is null || content.ProjectName is not null && !IsDisplayName(content.ProjectName)
            || content.Kind is { } kind && (!IsKindId(kind.OwnerId) || !IsKindId(kind.KindId))
            || content.BackupFilters is { } filters && (filters.Rules.IsDefault || filters.Rules.Length > 128
                || filters.Rules.Any(rule => rule is null || !Enum.IsDefined(rule.Target) || !CanonicalPattern(rule.Pattern)))
            || content.Sources.IsDefault || content.Sources.Length > 128
            || content.Sources.Any(source => source is null || source.Id.Value == Guid.Empty
                || source.Name is null && source.Scope is null || source.Name is not null && !IsDisplayName(source.Name)
                || source.Scope is { } scope && (scope.Patterns.IsDefault || scope.Patterns.Length > 128
                    || scope.Include != (scope.Patterns.Length > 0) || scope.Patterns.Any(pattern => !CanonicalPattern(pattern))))
            || !content.Sources.Select(source => source.Id.Value).SequenceEqual(content.Sources.Select(source => source.Id.Value).Distinct().Order())
            || content is { ProjectName: null, Kind: null, BackupFilters: null } && content.Sources.IsEmpty)
            throw Invalid();
    }

    private static bool CanonicalPattern(string? pattern) => pattern is not null && PortablePattern(pattern) == pattern;
    private static InvalidDataException Invalid() => new("The portable project settings snapshot is invalid.");
}
