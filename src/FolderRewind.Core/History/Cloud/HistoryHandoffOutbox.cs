using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FolderRewind.History.Cloud;

internal enum HistoryHandoffSendPhase { Capturing, LocalCommitPrepared, PayloadPending, ReceiptPending, Published, Conflict, Abandoned }

internal sealed record HistoryHandoffCaptureBasis(SourceId SourceId, BranchId? BranchId, BranchUpdateId? ExpectedTip,
    BranchUpdateId? MergedUpdate, long WorkspaceRevision, VersionId? BaseVersionId, string ConfigSignature,
    string BoundaryFingerprint, DirectoryObjectIdentity Directory, RepresentationId? ReviewedMergeRepresentationId = null);

internal sealed record HistoryHandoffSendSelection(PackId PackId, HistoryTransactionId TransactionId, BranchId BranchId,
    BranchUpdateId BranchUpdateId, CheckpointId CheckpointId, VersionId VersionId, RepresentationId RepresentationId,
    ImmutableArray<RepresentationId> Closure, ImmutableSortedDictionary<string, string> Observations);

internal sealed record HistoryHandoffSendIntent(Guid ReceiptId, HistoryHandoffCaptureBasis Basis, CloudJobTarget Target,
    Guid DeviceId, string? DeviceAlias, DateTimeOffset CreatedAtUtc, ImmutableArray<RepresentationId> StartingRoots,
    HistoryHandoffSendPhase Phase = HistoryHandoffSendPhase.Capturing, HistoryHandoffSendSelection? Selection = null,
    byte[]? ReceiptBytes = null)
{
    internal bool IsTerminal => Phase is HistoryHandoffSendPhase.Published or HistoryHandoffSendPhase.Abandoned;
    internal string JobId => ReceiptId.ToString("N");
}

// All writes are made inside the History mutation gate. Selection is recorded before its Pack is published.
internal sealed class HistoryHandoffOutbox(HistoryRuntime history)
{
    private sealed record Document(int Version, HistoryConfigId ConfigId, ImmutableArray<HistoryHandoffSendIntent> Sends);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaximumBytes = 16 * 1024 * 1024;
    internal string JournalPath => Path.Combine(history.Repository.Paths.LocalStateRoot, "handoff-outbox.v1.json");

    internal ImmutableArray<HistoryHandoffSendIntent> Read()
    {
        try
        {
            using var stream = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaximumBytes) throw new InvalidDataException("Handoff outbox exceeds its recovery budget.");
            var document = JsonSerializer.Deserialize<Document>(stream, Json)
                ?? throw new InvalidDataException("Handoff outbox is empty.");
            if (document.Version != 1 || document.ConfigId != history.ConfigId || document.Sends.IsDefault
                || document.Sends.Any(item => item is null) || document.Sends.Select(item => item.ReceiptId).Distinct().Count() != document.Sends.Length)
                throw new InvalidDataException("Handoff outbox identity differs from this repository.");
            foreach (var item in document.Sends) Validate(item);
            return document.Sends;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (!HasRequiredMarker()) return [];
            throw new InvalidDataException("Handoff outbox protection evidence is missing.", error);
        }
        catch (JsonException error) { throw new InvalidDataException("Handoff outbox protection needs recovery.", error); }
    }

    internal HistoryHandoffSendIntent Require(Guid id) => Read().SingleOrDefault(item => item.ReceiptId == id)
        ?? throw new InvalidOperationException("Handoff intent is missing.");

    internal void Begin(HistoryHandoffSendIntent intent)
    {
        var current = Read();
        if (intent.Phase != HistoryHandoffSendPhase.Capturing || current.Any(item => item.ReceiptId == intent.ReceiptId))
            throw new InvalidOperationException("Handoff receipt identity was already admitted.");
        Validate(intent);
        Save(current.Add(intent));
    }

    internal HistoryHandoffSendIntent PrepareSelection(Guid id, HistoryHandoffSendSelection selection, bool alreadyCommitted)
        => Change(id, item => item.Phase == HistoryHandoffSendPhase.Capturing
            ? item with { Selection = selection, Phase = alreadyCommitted ? HistoryHandoffSendPhase.PayloadPending : HistoryHandoffSendPhase.LocalCommitPrepared }
            : throw new InvalidOperationException("Handoff selection has already been frozen."));

    internal HistoryHandoffSendIntent ConfirmLocalCommit(Guid id)
        => Change(id, item => item.Phase == HistoryHandoffSendPhase.LocalCommitPrepared
            ? item with { Phase = HistoryHandoffSendPhase.PayloadPending } : item);

    internal HistoryHandoffSendIntent ResetUncommittedSelection(Guid id)
        => Change(id, item => item.Phase == HistoryHandoffSendPhase.LocalCommitPrepared
            ? item with { Phase = HistoryHandoffSendPhase.Capturing, Selection = null } : item);

    internal HistoryHandoffSendIntent PrepareReceipt(Guid id, byte[] canonical)
        => Change(id, item => item.ReceiptBytes is not null && item.ReceiptBytes.AsSpan().SequenceEqual(canonical) ? item
            : item.Phase == HistoryHandoffSendPhase.PayloadPending
                ? item with { Phase = HistoryHandoffSendPhase.ReceiptPending, ReceiptBytes = canonical }
                : throw new InvalidOperationException("Handoff receipt contents have already been frozen."));

    internal HistoryHandoffSendIntent ResolveReceipt(Guid id, HistoryHandoffReceiptDecision decision)
        => Change(id, item => item.IsTerminal ? item : item with { Phase = decision switch
        {
            HistoryHandoffReceiptDecision.Published => HistoryHandoffSendPhase.Published,
            HistoryHandoffReceiptDecision.Conflict => HistoryHandoffSendPhase.Conflict,
            _ => item.Phase
        } });

    internal HistoryHandoffSendIntent Abandon(Guid id) => Change(id, item => item.IsTerminal ? item : item with { Phase = HistoryHandoffSendPhase.Abandoned });

    internal ImmutableArray<RepresentationId> ProtectedRoots() => [.. Read().Where(item => !item.IsTerminal)
        .SelectMany(item => item.StartingRoots.Concat(item.Selection?.Closure ?? [])).Distinct()];

    private HistoryHandoffSendIntent Change(Guid id, Func<HistoryHandoffSendIntent, HistoryHandoffSendIntent> update)
    {
        var sends = Read();
        var previous = sends.SingleOrDefault(item => item.ReceiptId == id) ?? throw new InvalidOperationException("Handoff intent is missing.");
        var next = update(previous);
        if (next == previous) return previous;
        Validate(next);
        Save(sends.Replace(previous, next));
        return next;
    }

    private void Save(ImmutableArray<HistoryHandoffSendIntent> sends)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, history.ConfigId, sends), Json);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Handoff outbox exceeds its recovery budget.");
        AtomicFileService.Write(JournalPath, stream => stream.Write(bytes));
        if (!HasRequiredMarker()) AtomicFileService.Write(JournalPath + ".required", stream => stream.WriteByte(1));
        history.ChangeFeed.Publish(history.ConfigId, HistoryChangeKind.LocalStateChanged);
    }

    private bool HasRequiredMarker()
    {
        try { _ = File.GetAttributes(JournalPath + ".required"); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private void Validate(HistoryHandoffSendIntent item)
    {
        if (item.ReceiptId == Guid.Empty || item.DeviceId == Guid.Empty || item.Target is null || !history.ConfigId.Matches(item.Target.ConfigId)
            || string.IsNullOrWhiteSpace(item.Target.RemoteRoot) || item.Basis is null || item.Basis.SourceId.Value == Guid.Empty
            || item.Basis.Directory is not { Directory: true } || item.Basis.WorkspaceRevision < -1
            || item.Basis.ReviewedMergeRepresentationId is { } reviewed && (reviewed.Value == Guid.Empty || item.Basis.MergedUpdate is null)
            || string.IsNullOrWhiteSpace(item.Basis.ConfigSignature) || string.IsNullOrWhiteSpace(item.Basis.BoundaryFingerprint)
            || item.StartingRoots.IsDefault || item.StartingRoots.Any(id => id.Value == Guid.Empty)
            || !Enum.IsDefined(item.Phase) || item.CreatedAtUtc == default || item.CreatedAtUtc.Offset != TimeSpan.Zero
            || item.DeviceAlias is { } alias && (alias.Length is 0 or > 64 || alias != alias.Trim() || alias.Any(c => char.IsControl(c) || c is '/' or '\\' or ':')))
            throw new InvalidDataException("Invalid handoff outbox intent.");
        var selected = item.Selection;
        if (item.Phase == HistoryHandoffSendPhase.Capturing && selected is not null
            || item.Phase is not (HistoryHandoffSendPhase.Capturing or HistoryHandoffSendPhase.Abandoned) && selected is null
            || selected is not null && (selected.Closure.IsDefaultOrEmpty || selected.Closure[^1] != selected.RepresentationId
                || selected.Closure.Any(id => id.Value == Guid.Empty) || selected.Closure.Distinct().Count() != selected.Closure.Length
                || selected.PackId.Value == Guid.Empty || selected.TransactionId.Value == Guid.Empty
                || selected.BranchId.Value == Guid.Empty || selected.BranchUpdateId.Value == Guid.Empty || selected.CheckpointId.Value == Guid.Empty
                || selected.VersionId.Value == Guid.Empty || selected.Observations is null
                || item.Basis.BranchId is { } reviewedBranch && selected.BranchId != reviewedBranch
                || item.Basis.MergedUpdate is { } reviewedMerge && selected.BranchUpdateId != reviewedMerge
                || item.Basis.ReviewedMergeRepresentationId is { } reviewedRep && selected.RepresentationId != reviewedRep))
            throw new InvalidDataException("Invalid handoff selection evidence.");
        if (item.ReceiptBytes is null && item.Phase is HistoryHandoffSendPhase.ReceiptPending or HistoryHandoffSendPhase.Published or HistoryHandoffSendPhase.Conflict)
            throw new InvalidDataException("The frozen handoff receipt is missing.");
        if (item.ReceiptBytes is { } bytes)
        {
            if (selected is null) throw new InvalidDataException("Handoff receipt has no committed selection.");
            var receipt = HistoryHandoffReceiptCodec.Decode(bytes, history.ConfigId, item.Basis.SourceId, selected.BranchId, item.ReceiptId);
            if (receipt.BranchUpdateId != selected.BranchUpdateId || receipt.CheckpointId != selected.CheckpointId
                || receipt.VersionId != selected.VersionId || receipt.RepresentationId != selected.RepresentationId || receipt.DeviceId != item.DeviceId
                || receipt.DeviceAlias != item.DeviceAlias || !receipt.Observations.SequenceEqual(selected.Observations))
                throw new InvalidDataException("The frozen receipt differs from the selected handoff.");
        }
    }
}
