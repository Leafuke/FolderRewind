using FolderRewind.History.Capture;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class BackupCaptureRollback
{
    internal static async Task<bool> RunAsync(IEnumerable<ICaptureCommitParticipant?> participants,
        IEnumerable<ICaptureCleanupHandle?> handles, Action<Exception> report)
    {
        var succeeded = true;
        foreach (var participant in participants.OfType<ICaptureCommitParticipant>())
        {
            try { await participant.AbortCommitAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { succeeded = false; report(error); }
            try { participant.EndOperation(); }
            catch (Exception error) { succeeded = false; report(error); }
        }
        foreach (var handle in handles.OfType<ICaptureCleanupHandle>())
        {
            try { await handle.CleanupAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { succeeded = false; report(error); }
        }
        return succeeded;
    }
}
