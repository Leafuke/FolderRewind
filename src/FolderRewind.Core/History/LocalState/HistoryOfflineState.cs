using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Retention;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.LocalState;

internal enum HistoryOfflineStatus { Pending, FilesPresent, Ready, PluginRequired, PasswordRequired }

internal sealed record HistoryOfflinePin(VersionId VersionId, SourceId SourceId, RepresentationId RepresentationId,
    ImmutableArray<RepresentationId> Closure, bool Explicit, HistoryOfflineStatus Status);

internal sealed record HistoryOfflineSnapshot(int FormatVersion, HistoryConfigId ConfigId, long Revision,
    ImmutableArray<SourceId> Sources, ImmutableArray<HistoryOfflinePin> Pins);

/// <summary>Device preferences and preparation roots. All additions and durable changes share the History mutation gate.</summary>
internal sealed class HistoryOfflineState(HistoryRuntime history)
{
    private const int DocumentLimit = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _activeGate = new();
    private readonly Dictionary<RepresentationId, int> _active = [];
    internal string PathName => Path.Combine(history.Repository.Paths.LocalStateRoot, "offline.json");

    internal HistoryOfflineSnapshot Read()
    {
        try
        {
            using var file = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > DocumentLimit) throw new InvalidDataException("Device offline state exceeds its metadata budget.");
            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) throw new InvalidDataException("Device offline state changed during inspection.");
            var snapshot = JsonSerializer.Deserialize<HistoryOfflineSnapshot>(bytes, Json)
                ?? throw new InvalidDataException("Device offline state is missing.");
            Validate(snapshot);
            return snapshot;
        }
        catch (FileNotFoundException) when (!HasRequiredMarker())
        {
            return new(1, history.ConfigId, 0, [], []);
        }
        catch (DirectoryNotFoundException) when (!HasRequiredMarker())
        {
            return new(1, history.ConfigId, 0, [], []);
        }
    }

    internal async Task SetSourceAsync(SourceId sourceId, bool keep, CancellationToken token)
    {
        if (sourceId.Value == Guid.Empty) throw new ArgumentException("Source identity is required.", nameof(sourceId));
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        var prior = Read();
        if (prior.Sources.Contains(sourceId) == keep) return;
        Write(keep ? prior with { Sources = prior.Sources.Add(sourceId) } : prior with
        {
            Sources = prior.Sources.Remove(sourceId),
            Pins = prior.Pins.RemoveAll(pin => pin.SourceId == sourceId && !pin.Explicit)
        });
        history.ChangeFeed.Publish(history.ConfigId, HistoryChangeKind.SourceProtectionChanged, changedProtectionSources: [sourceId]);
    }

    internal async Task UnpinAsync(VersionId versionId, CancellationToken token)
    {
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        var prior = Read();
        if (prior.Pins.SingleOrDefault(pin => pin.VersionId == versionId) is not { Explicit: true } pin) return;
        Write(prior with { Pins = prior.Sources.Contains(pin.SourceId)
            ? prior.Pins.Replace(pin, pin with { Explicit = false }) : prior.Pins.Remove(pin) });
        history.ChangeFeed.Publish(history.ConfigId, HistoryChangeKind.SourceProtectionChanged, changedProtectionSources: [pin.SourceId]);
    }

    internal async Task<IDisposable> BeginPreparationAsync(SourceId sourceId, VersionId versionId, RepresentationId representationId,
        IReadOnlyList<RepresentationId> closure, bool? explicitPin, CancellationToken token)
    {
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        var version = await history.Query.GetVersionAsync(versionId, token).ConfigureAwait(false);
        var graph = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
        if (version?.SourceId != sourceId || !graph.TryGetValue(representationId, out var representation)
            || representation.VersionId != versionId
            || !HistoryRetentionGraph.DependencyFirst(graph, [representationId]).SequenceEqual(closure))
            throw new InvalidOperationException("The selected version or its representation closure changed.");

        if (explicitPin is { } manual)
        {
            var prior = Read();
            if (!manual && !prior.Sources.Contains(sourceId))
                throw new InvalidOperationException("The Source offline policy changed.");
            var existing = prior.Pins.SingleOrDefault(pin => pin.VersionId == versionId);
            if (existing is not null && existing.RepresentationId != representationId)
                throw new InvalidOperationException("The device has already selected a different representation for this version.");
            var pin = new HistoryOfflinePin(versionId, sourceId, representationId, [.. closure],
                manual || existing?.Explicit == true, HistoryOfflineStatus.Pending);
            Write(prior with { Pins = existing is null ? prior.Pins.Add(pin) : prior.Pins.Replace(existing, pin) });
        }
        return AddUse(closure);
    }

    /// <summary>Retain an exact existing closure while another operation consumes it on this device.</summary>
    internal async Task<IDisposable> HoldAsync(RepresentationId representationId, CancellationToken token = default)
    {
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        var graph = (await history.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
        return AddUse(HistoryRetentionGraph.DependencyFirst(graph, [representationId]));
    }

    internal async Task RecordStatusAsync(VersionId versionId, RepresentationId representationId, HistoryOfflineStatus status,
        CancellationToken token)
    {
        await using var gate = await history.MutationGate.EnterAsync(token).ConfigureAwait(false);
        var before = Read();
        if (before.Pins.SingleOrDefault(pin => pin.VersionId == versionId && pin.RepresentationId == representationId) is not { } pin
            || status == pin.Status) return;
        Write(before with { Pins = before.Pins.Replace(pin, pin with { Status = status }) });
    }

    internal async Task<HashSet<RepresentationId>> ProtectedAsync(IReadOnlyList<VersionRepresentation> representations, CancellationToken token)
    {
        var snapshot = Read();
        var roots = snapshot.Pins.SelectMany(pin => pin.Closure).ToHashSet();
        lock (_activeGate) roots.UnionWith(_active.Keys);
        if (!snapshot.Sources.IsEmpty)
        {
            // Protect new and unprepared versions immediately, before the policy worker chooses a representation.
            var selected = snapshot.Pins.Select(pin => pin.VersionId).ToHashSet();
            var sources = snapshot.Sources.ToHashSet();
            var unprepared = (await history.Query.GetAllVersionsAsync(token).ConfigureAwait(false))
                .Where(version => sources.Contains(version.SourceId) && !selected.Contains(version.VersionId)).Select(version => version.VersionId).ToHashSet();
            roots.UnionWith(representations.Where(item => unprepared.Contains(item.VersionId)).Select(item => item.RepresentationId));
        }
        if (roots.Count == 0) return roots;
        var graph = representations.ToDictionary(item => item.RepresentationId);
        foreach (var pin in snapshot.Pins)
            if (!graph.TryGetValue(pin.RepresentationId, out var selected) || selected.VersionId != pin.VersionId
                || !HistoryRetentionGraph.DependencyFirst(graph, [pin.RepresentationId]).SequenceEqual(pin.Closure))
                throw new InvalidDataException("A device offline pin no longer matches the committed History closure.");
        return HistoryRetentionGraph.DependencyFirst(graph, roots).ToHashSet();
    }

    private IDisposable AddUse(IReadOnlyList<RepresentationId> closure)
    {
        lock (_activeGate)
            foreach (var id in closure) _active[id] = _active.GetValueOrDefault(id) + 1;
        return new Use(this, closure.ToArray());
    }

    private void Release(IReadOnlyList<RepresentationId> closure)
    {
        lock (_activeGate)
            foreach (var id in closure)
                if (_active[id] == 1) _active.Remove(id);
                else _active[id]--;
    }

    private bool HasRequiredMarker()
    {
        try { _ = File.GetAttributes(PathName + ".required"); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private void Write(HistoryOfflineSnapshot snapshot)
    {
        snapshot = snapshot with { Revision = checked(snapshot.Revision + 1) };
        Validate(snapshot);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (bytes.Length > DocumentLimit) throw new InvalidDataException("Device offline state exceeds its metadata budget.");
        // If a process stops before this marker, the new snapshot is already authoritative.
        AtomicFileService.Write(PathName, stream => stream.Write(bytes));
        if (!HasRequiredMarker()) AtomicFileService.Write(PathName + ".required", stream => stream.WriteByte(1));
        history.ChangeFeed.Publish(history.ConfigId, HistoryChangeKind.LocalStateChanged);
    }

    private void Validate(HistoryOfflineSnapshot value)
    {
        if (value.ConfigId != history.ConfigId || value.FormatVersion != 1 || value.Revision < 0
            || value.Sources.IsDefault || value.Pins.IsDefault || value.Sources.Any(id => id.Value == Guid.Empty)
            || value.Sources.Distinct().Count() != value.Sources.Length
            || value.Pins.Any(pin => pin is null || pin.VersionId.Value == Guid.Empty || pin.SourceId.Value == Guid.Empty
                || pin.RepresentationId.Value == Guid.Empty || !Enum.IsDefined(pin.Status) || pin.Closure.IsDefaultOrEmpty
                || pin.Closure[^1] != pin.RepresentationId || pin.Closure.Any(id => id.Value == Guid.Empty)
                || pin.Closure.Distinct().Count() != pin.Closure.Length || !pin.Explicit && !value.Sources.Contains(pin.SourceId))
            || value.Pins.Select(pin => pin.VersionId).Distinct().Count() != value.Pins.Length)
            throw new InvalidDataException("Device offline protection requires recovery.");
    }

    private sealed class Use(HistoryOfflineState owner, RepresentationId[] closure) : IDisposable
    {
        private RepresentationId[]? _closure = closure;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closure, null) is { } held) owner.Release(held);
        }
    }
}
