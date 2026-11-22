using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderRewind.History.Cloud;

internal sealed record HistoryHandoffReceipt(int FormatVersion, Guid ReceiptId, HistoryConfigId ConfigId, SourceId SourceId,
    BranchId BranchId, BranchUpdateId BranchUpdateId, CheckpointId CheckpointId, VersionId VersionId,
    RepresentationId RepresentationId, Guid DeviceId, string? DeviceAlias, DateTimeOffset PublishedAtUtc,
    ImmutableSortedDictionary<string, string> Observations);

internal static class HistoryHandoffReceiptCodec
{
    internal const int MaximumBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 6
    };

    internal static string Prefix(HistoryConfigId config, SourceId source, BranchId branch)
        => $"_folderrewind/handoffs/v1/{HistoryRepositoryPaths.EncodeConfigPathSegment(config)}/{source}/{branch}";

    internal static string Key(HistoryHandoffReceipt receipt)
        => $"{Prefix(receipt.ConfigId, receipt.SourceId, receipt.BranchId)}/{receipt.ReceiptId:N}.json";

    internal static byte[] Encode(HistoryHandoffReceipt receipt)
    {
        if (receipt.FormatVersion != 1 || receipt.ReceiptId == Guid.Empty || receipt.DeviceId == Guid.Empty
            || string.IsNullOrWhiteSpace(receipt.ConfigId.Value) || receipt.SourceId.Value == Guid.Empty
            || receipt.BranchId.Value == Guid.Empty || receipt.BranchUpdateId.Value == Guid.Empty || receipt.CheckpointId.Value == Guid.Empty
            || receipt.VersionId.Value == Guid.Empty || receipt.RepresentationId.Value == Guid.Empty
            || receipt.PublishedAtUtc == default || receipt.PublishedAtUtc.Offset != TimeSpan.Zero
            || receipt.DeviceAlias is { } alias && (alias.Length is 0 or > 64 || alias.Trim() != alias
                || alias.Any(c => char.IsControl(c) || c is '/' or '\\' or ':'))
            || receipt.Observations is null || receipt.Observations.Count > 5
            || receipt.Observations.Any(pair => !IsEnvironmentFact(pair.Key, pair.Value)))
            throw new InvalidDataException("Invalid handoff receipt.");
        return JsonSerializer.SerializeToUtf8Bytes(receipt with { Observations = receipt.Observations.WithComparers(StringComparer.Ordinal) }, Json);
    }

    internal static HistoryHandoffReceipt Decode(byte[] bytes, HistoryConfigId config, SourceId source, BranchId branch, Guid receiptId)
    {
        if (bytes.Length is 0 or > MaximumBytes) throw new InvalidDataException("Invalid handoff receipt size.");
        var receipt = JsonSerializer.Deserialize<HistoryHandoffReceipt>(bytes, Json) ?? throw new InvalidDataException("Empty handoff receipt.");
        if (receipt.ConfigId != config || receipt.SourceId != source || receipt.BranchId != branch || receipt.ReceiptId != receiptId
            || !bytes.AsSpan().SequenceEqual(Encode(receipt)))
            throw new InvalidDataException("Handoff receipt identity or canonical bytes differ.");
        return receipt;
    }

    private static bool IsEnvironmentFact(string key, string? value) => key switch
    {
        "minecraft.dataVersion" => value is { Length: > 0 and <= 8 } && value.All(char.IsAsciiDigit),
        "minecraft.layout" or "minecraft.loader" or "minecraft.modpack" or "minecraft.dataPacks" =>
            value is { Length: > 0 and <= 80 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ','),
        _ => false
    };
}
