using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Cloud;

internal enum HistoryHandoffReceiptDecision { Missing, Published, Conflict }

internal static class HistoryHandoffReceiptDelivery
{
    internal static HistoryHandoffReceiptDecision Compare(byte[]? observed, byte[] canonical)
        => observed is null ? HistoryHandoffReceiptDecision.Missing
            : observed.AsSpan().SequenceEqual(canonical) ? HistoryHandoffReceiptDecision.Published : HistoryHandoffReceiptDecision.Conflict;

    internal static async Task<HistoryHandoffReceiptDecision> PublishAsync(byte[] canonical,
        Func<CancellationToken, Task<byte[]?>> read, Func<CancellationToken, Task> verifyClosure,
        Func<byte[], CancellationToken, Task> writeOnce, CancellationToken token)
    {
        var before = Compare(await read(token).ConfigureAwait(false), canonical);
        if (before != HistoryHandoffReceiptDecision.Missing) return before;
        await verifyClosure(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        try { await writeOnce(canonical, token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or TimeoutException or OperationCanceledException)
        { /* The write may have committed. Reconcile only by reading the same key. */ }
        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        return Compare(await read(check.Token).ConfigureAwait(false), canonical);
    }
}
