using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Domain;

namespace FolderRewind.History.Retention;

public sealed class HistoryCleanupReport
{
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public string Trigger { get; set; } = "Manual";
    public int KeepCount { get; set; }
    public HistoryRetentionBenefitPolicy Policy { get; set; }
    public string Status { get; set; } = "Running";
    public List<HistoryCleanupSourceReport> Sources { get; set; } = [];
    public List<string> NativeCollectionIds { get; set; } = [];
    public int UnknownHistoricalNativeReceipts { get; set; }
    public List<HistoryCleanupIssue> Issues { get; set; } = [];
    [JsonIgnore]
    public bool HasWarnings => Status is not ("Completed" or "NoWork" or "NeedsCompaction")
        || Issues.Count != 0 || Sources.Any(source => source.Issues.Count != 0);

    internal HistoryCleanupReport CopyForAccounting()
    {
        var copy = (HistoryCleanupReport)MemberwiseClone();
        copy.Sources = Sources.Select(source => source.Copy()).ToList();
        copy.Issues = [.. Issues];
        return copy;
    }
}

public sealed class HistoryCleanupSourceReport
{
    public string SourceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public int? Before { get; set; }
    public int? After { get; set; }
    public int? Recent { get; set; }
    public int? ExtraProtected { get; set; }
    // Shared-group byte/file totals are attached only to the first member, never double counted.
    public int DeletedArchives { get; set; }
    public int NativeDeletedObjects { get; set; }
    public long CreatedBytes { get; set; }
    public long ReclaimedBytes { get; set; }
    public List<HistoryCleanupIssue> Issues { get; set; } = [];

    internal HistoryCleanupSourceReport Copy() => (HistoryCleanupSourceReport)MemberwiseClone();
}

public sealed record HistoryCleanupIssue(string Code, string Detail = "", string? Version = null);

internal sealed class HistoryCleanupAccounting
{
    public int Version { get; set; } = 1;
    public HashSet<string> CollectionIds { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> UnknownCollectionIds { get; set; } = new(StringComparer.Ordinal);
    public HistoryCleanupReport? Report { get; set; }
}

public sealed class HistoryCleanupReportStore(string localStateRoot)
{
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);
    internal IDisposable BeginRun()
    {
        var key = Path.GetFullPath(localStateRoot);
        Active[key] = 0;
        return new ActiveRun(key);
    }
    private sealed class ActiveRun(string key) : IDisposable
    {
        public void Dispose() => Active.TryRemove(key, out _);
    }
    private string PathFor(string name) => Path.Combine(localStateRoot, name);
    private HistoryCleanupReport? ReadDisplay()
    {
        try
        {
            var path = PathFor("retention-report.json");
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 16 * 1024 * 1024) return null;
            var report = JsonSerializer.Deserialize(File.ReadAllText(path), CleanupJsonContext.Default.HistoryCleanupReport);
            return Normalize(report);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    private HistoryCleanupAccounting ReadAccounting()
    {
        var path = PathFor("retention-accounting.json");
        if (!File.Exists(path)) return new() { CollectionIds = ReadDisplay()?.NativeCollectionIds?.ToHashSet(StringComparer.Ordinal) ?? [] };
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("Cleanup accounting exceeds its recovery budget.");
        var result = JsonSerializer.Deserialize(stream, CleanupJsonContext.Default.HistoryCleanupAccounting);
        if (result is null || result.Version != 1 || result.CollectionIds is null || result.CollectionIds.Count > 4096
            || result.UnknownCollectionIds is null || !result.UnknownCollectionIds.IsSubsetOf(result.CollectionIds))
            throw new InvalidDataException("Cleanup accounting requires recovery.");
        return result;
    }
    public HistoryCleanupReport? Read()
    {
        try { return Normalize(ReadAccounting().Report) ?? ReadDisplay(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { return ReadDisplay(); }
    }
    private HistoryCleanupReport? Normalize(HistoryCleanupReport? report)
    {
        if (report is null || report.Sources is null || report.NativeCollectionIds is null || report.Issues is null
            || report.Sources.Any(s => s is null || s.Issues is null)) return null;
        if (report.Status == "Running" && !Active.ContainsKey(Path.GetFullPath(localStateRoot))) report.Status = "Interrupted";
        return report;
    }
    internal void RequireAccounting() => _ = ReadAccounting();

    internal async Task<(HistoryCleanupReport Report, IReadOnlyList<NativeArtifactCollectionResult> Counted)> AccountCollectionsAsync(
        HistoryCleanupReport report, IReadOnlyList<NativeArtifactCollectionResult> collections, Func<SourceId, string>? sourceName = null)
    {
        if (collections.Count == 0) return (report, []);
        var accounting = ReadAccounting();
        var snapshot = report.CopyForAccounting();
        var receipts = collections.GroupBy(c => c.CollectionId).ToArray();
        snapshot.NativeCollectionIds = receipts.Select(r => r.Key).ToList();
        var counted = new List<NativeArtifactCollectionResult>();
        foreach (var receipt in receipts)
        {
            if (!accounting.CollectionIds.Add(receipt.Key)) continue;
            if (receipt.Any(c => c.LegacyAccounting))
            {
                accounting.UnknownCollectionIds.Add(receipt.Key);
                continue;
            }
            foreach (var collection in receipt)
            {
                counted.Add(collection);
                var sourceId = collection.SourceId.ToString();
                var row = snapshot.Sources.FirstOrDefault(r => r.SourceId == sourceId);
                if (row is null)
                {
                    row = new() { SourceId = sourceId, GroupId = sourceId, Name = sourceName?.Invoke(collection.SourceId) ?? sourceId };
                    snapshot.Sources.Add(row);
                }
                row.NativeDeletedObjects += collection.DeletedObjects;
                row.ReclaimedBytes += collection.ReclaimedBytes;
                if (row.Status is "Pending" or "NoWork" or "NoSpaceBenefit") row.Status = "Completed";
            }
        }
        snapshot.UnknownHistoricalNativeReceipts = receipts.Count(r => accounting.UnknownCollectionIds.Contains(r.Key));
        var project = SaveAccounting(accounting, snapshot);
        if (project)
        {
            try { SaveDisplay(snapshot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { snapshot.Issues.Add(new("ReportWriteFailed", ex.Message)); }
        }

        foreach (var receipt in receipts)
        {
            var acknowledge = receipt.First().Acknowledge;
            if (acknowledge is null) continue;
            try
            {
                await acknowledge(CancellationToken.None).ConfigureAwait(false);
                accounting.CollectionIds.Remove(receipt.Key);
                accounting.UnknownCollectionIds.Remove(receipt.Key);
            }
            catch (Exception ex) { snapshot.Issues.Add(new("CollectionAckPending", ex.Message)); }
        }
        // Drop deduplication evidence only for acknowledgements that actually
        // succeeded. A different destination's receipts may still exist.
        try { WriteAccounting(accounting); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { snapshot.Issues.Add(new("ReportWriteFailed", ex.Message)); }
        return (snapshot, counted);
    }

    public void Save(HistoryCleanupReport report)
    {
        if (SaveAccounting(ReadAccounting(), report)) SaveDisplay(report);
    }

    private bool SaveAccounting(HistoryCleanupAccounting accounting, HistoryCleanupReport report)
    {
        if (accounting.CollectionIds.Count > 4096) throw new IOException("Cleanup accounting requires pending receipts to be acknowledged.");
        bool meaningful = report.Trigger != "Automatic" || report.UnknownHistoricalNativeReceipts > 0
            || report.Sources.Any(s => s.ReclaimedBytes != 0 || s.CreatedBytes != 0)
            || report.Status is not ("Running" or "NoWork" or "NeedsCompaction");
        if (meaningful) accounting.Report = report;
        WriteAccounting(accounting);
        return meaningful;
    }

    private void WriteAccounting(HistoryCleanupAccounting accounting)
        => Write("retention-accounting.json", JsonSerializer.Serialize(accounting, CleanupJsonContext.Default.HistoryCleanupAccounting));

    private void SaveDisplay(HistoryCleanupReport report)
        => Write("retention-report.json", JsonSerializer.Serialize(report, CleanupJsonContext.Default.HistoryCleanupReport));
    public Dictionary<string, string> ReadCache()
    {
        try
        {
            var path = PathFor("retention-cache.json");
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), CleanupJsonContext.Default.DictionaryStringString) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
    public void SaveCache(Dictionary<string, string> cache) => Write("retention-cache.json",
        JsonSerializer.Serialize(cache, CleanupJsonContext.Default.DictionaryStringString));
    private void Write(string name, string text)
    {
        FolderRewind.Services.AtomicFileService.Write(PathFor(name), stream =>
        {
            using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(text); writer.Flush();
        });
    }
}

[JsonSerializable(typeof(HistoryCleanupReport))]
[JsonSerializable(typeof(HistoryCleanupAccounting))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class CleanupJsonContext : JsonSerializerContext;
