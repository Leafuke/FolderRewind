using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using System;
using System.IO;
using System.Text.Json;

namespace FolderRewind.Services;

internal sealed record HistoryHandoffNewLocationIntent(int Format, Guid IntentId, HistoryHandoffReceipt Receipt,
    CloudJobTarget Target, string ReceiptSha256, string HistorySha256, HistoryWorkspace ExpectedWorkspace, bool InitializeWorkspace,
    WorkspaceSourceDirectory Parent, string NewPath, string OldPath, string OldRevision, string NewRevision, string RevertRevision);

/// <summary>Device-local decision for the interval between saving the source binding and committing checkout.</summary>
internal static class HistoryHandoffNewLocationState
{
    private const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static bool HasPending(string configId) => ExistsOrUnknown(PathFor(configId)) || ExistsOrUnknown(MirrorPath(configId));

    private static bool ExistsOrUnknown(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static HistoryHandoffNewLocationIntent? Read(string configId)
    {
        var primary = ReadAt(PathFor(configId));
        var mirror = ReadAt(MirrorPath(configId));
        if (primary is not null && mirror is not null && !primary.AsSpan().SequenceEqual(mirror)) throw InvalidIntent();
        var bytes = primary ?? mirror;
        if (bytes is null) return null;
        var intent = JsonSerializer.Deserialize<HistoryHandoffNewLocationIntent>(bytes, Json);
        if (intent is null || intent.Format != 1 || intent.IntentId == Guid.Empty || intent.Receipt is null
            || intent.Target is null || intent.Parent is null || intent.ExpectedWorkspace is null || !intent.Receipt.ConfigId.Matches(configId)
            || intent.ExpectedWorkspace.ConfigId != intent.Receipt.ConfigId || intent.Target.ConfigId != intent.Receipt.ConfigId.Value
            || string.IsNullOrWhiteSpace(intent.OldRevision) || !Guid.TryParseExact(intent.NewRevision, "N", out _)
            || !Guid.TryParseExact(intent.RevertRevision, "N", out _)
            || intent.OldRevision == intent.NewRevision || intent.OldRevision == intent.RevertRevision || intent.NewRevision == intent.RevertRevision
            || !Path.IsPathFullyQualified(intent.OldPath) || !Path.IsPathFullyQualified(intent.NewPath)
            || WorkspaceSourceDirectory.SamePath(intent.OldPath, intent.NewPath)
            || Path.GetDirectoryName(intent.NewPath) is not { } parent || !WorkspaceSourceDirectory.SamePath(parent, intent.Parent.LogicalPath)
            || intent.ReceiptSha256 != HistoryPackCodec.ComputeSha256(HistoryHandoffReceiptCodec.Encode(intent.Receipt)))
            throw InvalidIntent();
        return intent;
    }

    internal static void Create(HistoryHandoffNewLocationIntent intent)
    {
        if (HasPending(intent.Receipt.ConfigId.Value)) throw new InvalidOperationException(I18n.GetString("HistoryHandoff_NewBindingPending"));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(intent, Json);
        if (bytes.Length > MaximumBytes) throw InvalidIntent();
        AtomicFileService.Write(PathFor(intent.Receipt.ConfigId.Value), stream => stream.Write(bytes));
        AtomicFileService.Write(MirrorPath(intent.Receipt.ConfigId.Value), stream => stream.Write(bytes));
    }

    internal static void Complete(HistoryHandoffNewLocationIntent intent)
    {
        var config = intent.Receipt.ConfigId.Value;
        if (Read(config)?.IntentId != intent.IntentId) throw new InvalidOperationException(I18n.GetString("HistoryHandoff_Changed"));
        File.Delete(PathFor(config));
        File.Delete(MirrorPath(config));
    }

    private static byte[]? ReadAt(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaximumBytes) throw InvalidIntent();
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) throw InvalidIntent();
            return bytes;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static InvalidDataException InvalidIntent() => new(I18n.GetString("HistoryHandoff_NewBindingPending"));

    private static string PathFor(string configId)
        => Path.Combine(HistoryRepositoryPaths.ForConfigDirectory(ConfigService.ConfigDirectory, new(configId)).LocalStateRoot,
            "handoff-new-location.json");

    private static string MirrorPath(string configId) => Path.Combine(ConfigService.ConfigDirectory, "handoff-new-locations",
        HistoryRepositoryPaths.EncodeConfigPathSegment(new(configId)) + ".json");
}

internal sealed record ConfirmedHandoffSourceBinding(HistoryHandoffNewLocationIntent Intent, bool Revert, Action ValidatePath)
{
    internal string Path => Revert ? Intent.OldPath : Intent.NewPath;
    internal string Revision => Revert ? Intent.RevertRevision : Intent.NewRevision;
    internal bool IsSource(Models.ManagedFolder source) => Guid.TryParse(source.Id, out var id) && id == Intent.Receipt.SourceId.Value
        && WorkspaceSourceDirectory.SamePath(Path, source.Path);
}
