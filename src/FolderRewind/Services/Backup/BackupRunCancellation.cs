using System;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal enum BackupRunStage { Preparing, Capturing, Canceling, Committing, Finished }

internal sealed class BackupRunCancellation : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _source = new();
    private BackupRunStage _stage;
    private Task _callbacks = Task.CompletedTask;

    public CancellationToken Token => _source.Token;
    public BackupRunStage Stage { get { lock (_sync) return _stage; } }

    public void BeginCapture()
    {
        lock (_sync)
        {
            if (_stage == BackupRunStage.Preparing) _stage = BackupRunStage.Capturing;
        }
    }

    public bool TryRequestCancellation()
    {
        lock (_sync)
        {
            if (_stage != BackupRunStage.Capturing) return false;
            _stage = BackupRunStage.Canceling;
            _callbacks = _source.CancelAsync();
            return true;
        }
    }

    public bool TryBeginCommit()
    {
        lock (_sync)
        {
            if (_stage != BackupRunStage.Capturing) return false;
            _stage = BackupRunStage.Committing;
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task callbacks;
        lock (_sync)
        {
            _stage = BackupRunStage.Finished;
            callbacks = _callbacks;
        }

        try { await callbacks.ConfigureAwait(false); }
        finally { _source.Dispose(); }
    }
}
