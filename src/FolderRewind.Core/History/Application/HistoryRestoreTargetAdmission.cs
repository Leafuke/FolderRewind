using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Interop;

namespace FolderRewind.History.Application;

internal sealed record HistoryGuardedSource(SourceId Source, string Target, string Boundary,
    RestoreObjectIdentity ParentIdentity, RestoreObjectIdentity? TargetIdentity);

internal sealed record HistoryRestoreGuardEvidence(MinecraftTargetGuard.Claim Claim, string KindOwner,
    string Kind, HistoryGuardedSource[] Sources);

internal sealed class HistoryRestoreTargetAdmission(MinecraftTargetGuard guard, bool borrowed,
    HistoryRestoreGuardEvidence? evidence = null) : IDisposable
{
    private bool _settled;
    private bool _started;
    internal HistoryTransactionId? Transaction { get; private set; }
    internal MinecraftTargetGuard Guard => guard;
    internal HistoryRestoreGuardEvidence? Evidence => evidence;
    internal void Settled() => _settled = true;
    internal void Starting(HistoryTransactionId? transaction = null)
    {
        _started = true;
        Transaction = transaction;
    }
    internal void Observe(HistoryRestoreResult result)
    {
        if (result.Status is HistoryRestoreStatus.Committed or HistoryRestoreStatus.CommittedWithPostActionWarning
            or HistoryRestoreStatus.BlockedBeforeMutation or HistoryRestoreStatus.MutationFailedRolledBack
            or HistoryRestoreStatus.NoChanges) Settled();
    }
    public void Dispose()
    {
        if (borrowed) return;
        if (!_started || _settled) guard.Release();
        else guard.Detach();
    }
}

internal sealed class HistoryRestoreReplayAdmission(HistoryRestoreTargetAdmission target,
    IReadOnlyList<IAsyncDisposable> stoppedSources) : IAsyncDisposable
{
    internal void Settled() => target.Settled();
    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var protection in stoppedSources.Reverse())
                await protection.DisposeAsync().ConfigureAwait(false);
        }
        finally { target.Dispose(); }
    }
}
