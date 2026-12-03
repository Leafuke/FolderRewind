using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Plugin.Runtime.Artifacts;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Capture;

/// <summary>Durable capture obligations. Directory statistics alone cannot satisfy a pending read.</summary>
internal sealed record CaptureRecaptureState(bool FullSource, ImmutableHashSet<string> Paths)
{
    internal const string SchemaId = "capture-recapture";
    internal const string PolicyField = "recapturePolicy";
    private const int Version = 1;
    private const int MaximumPaths = 1024;
    internal static CaptureRecaptureState Empty { get; } = new(false, ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase));
    internal static CaptureRecaptureState Full { get; } = Empty with { FullSource = true };
    internal bool HasPending => FullSource || !Paths.IsEmpty;

    internal static bool IsMetadata(string producer, string schema) => producer == BackupSizeMetadata.ProducerId && schema == SchemaId;
    internal static bool IsHostCaptureMetadata(string producer, string schema)
        => IsMetadata(producer, schema) || BackupSizeMetadata.IsCaptureStatistics(producer, schema);

    internal CaptureRecaptureState AfterCapture(bool full, IEnumerable<string> read,
        IEnumerable<string> deleted, IEnumerable<string> uncertain)
        => FullSource && !full ? Full : new(false,
            (full ? Empty.Paths : Paths.Except(read).Except(deleted)).Union(uncertain));

    internal VersionMetadataCandidate ToCandidate(string boundary)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            boundaryFingerprint = boundary,
            fullSource = FullSource,
            paths = Paths.Order(StringComparer.Ordinal).Take(MaximumPaths + 1).ToArray()
        });
        if (Paths.Count > MaximumPaths || Encoding.UTF8.GetByteCount(payload.GetRawText()) > VersionMetadataSnapshot.MaximumPayloadUtf8Bytes)
            payload = JsonSerializer.SerializeToElement(new { boundaryFingerprint = boundary, fullSource = true, paths = Array.Empty<string>() });
        return new(BackupSizeMetadata.ProducerId, SchemaId, Version, payload);
    }

    internal static async Task<CaptureRecaptureState> LoadAsync(HistoryRuntime history, VersionId version, string boundary, CancellationToken token)
        => Read(await history.Query.GetVersionMetadataSnapshotsAsync(version, token).ConfigureAwait(false), boundary);

    internal static CaptureRecaptureState Read(IReadOnlyList<VersionMetadataSnapshot> snapshots, string boundary)
    {
        var records = snapshots.Where(m => IsMetadata(m.ProducerPluginId, m.SchemaId)).ToArray();
        if (records.Length == 0)
        {
            return snapshots.Any(m => BackupSizeMetadata.IsCaptureStatistics(m.ProducerPluginId, m.SchemaId)
                && m.Payload.ValueKind == JsonValueKind.Object && m.Payload.TryGetProperty(PolicyField, out _)) ? Full : Empty;
        }
        var record = records[0];
        var payload = record.Payload;
        if (records.Length != 1 || record.SchemaVersion != Version || payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("boundaryFingerprint", out var fingerprint) || fingerprint.ValueKind != JsonValueKind.String
            || !StringComparer.Ordinal.Equals(boundary, fingerprint.GetString())
            || !payload.TryGetProperty("fullSource", out var full) || full.ValueKind != JsonValueKind.False
            || !payload.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Array
            || paths.GetArrayLength() > MaximumPaths)
            return Full;
        var builder = Empty.Paths.ToBuilder();
        foreach (var item in paths.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } path) return Full;
            try
            {
                if (ArtifactPathRules.NormalizeRelativePath(path) != path || !builder.Add(path)) return Full;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { return Full; }
        }
        return new(false, builder.ToImmutable());
    }
}
