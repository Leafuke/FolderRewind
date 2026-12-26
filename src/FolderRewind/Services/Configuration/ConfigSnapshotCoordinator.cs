using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

/// <summary>Coalesces requests before UI snapshot capture. Persistence is queued synchronously in capture order.</summary>
internal sealed class ConfigSnapshotCoordinator<T>(Action<Action> schedule, Func<T> capture,
    Func<T, bool, Task<ConfigSaveResult>> persist)
{
    private readonly object _sync = new();
    private List<Request> _pending = [];
    private readonly HashSet<Task> _settling = [];
    private Task _editBarrier = Task.CompletedTask;
    private bool _scheduled;
    private bool _sealed;

    public Task<ConfigSaveResult> EnqueueAsync(Action? mutation, bool publish, CancellationToken token)
        => EnqueueCore(mutation, null, publish, token);

    public Task<ConfigSaveResult> EnqueueEditAsync(Action<ConfigFieldEdit> mutation, bool publish, CancellationToken token)
    {
        var edit = new ConfigFieldEdit();
        return EnqueueCore(() => mutation(edit), edit, publish, token);
    }

    private Task<ConfigSaveResult> EnqueueCore(Action? mutation, ConfigFieldEdit? edit, bool publish, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new Request(mutation, edit, publish, token);
        lock (_sync)
        {
            if (_sealed) { request.Dispose(); return Task.FromResult(Failure(new InvalidOperationException("Configuration saves are sealed."))); }
            _pending.Add(request);
            if (_scheduled) return request.Completion.Task;
            _scheduled = true;
        }
        try { schedule(Drain); }
        catch (Exception error)
        {
            List<Request> failed;
            lock (_sync) { failed = _pending; _pending = []; _scheduled = false; }
            foreach (var item in failed) { item.Completion.TrySetResult(Failure(error)); item.Dispose(); }
        }
        return request.Completion.Task;
    }

    // Both normal dispatch and the synchronous compatibility save call this on the UI owner.
    public void Drain()
    {
        List<Request> batch;
        lock (_sync) { batch = _pending; _pending = []; _scheduled = false; }
        if (batch.Count == 0) return;

        // A later field edit must not use a failed batch's provisional value as its undo baseline.
        // Plain detached saves still coalesce through the writer while no field edit is pending.
        var wait = !_editBarrier.IsCompleted;
        var work = wait ? ApplyAfterAsync(_editBarrier, batch) : Apply(batch);
        if (wait || batch.Exists(request => request.Edit is not null)) _editBarrier = work;
        if (work.IsCompleted) return;
        lock (_sync) _settling.Add(work);
        _ = ForgetSettledAsync(work);
    }

    private async Task ApplyAfterAsync(Task previous, List<Request> batch)
    {
        await previous.ConfigureAwait(false);
        try { await PostAsync(() => Apply(batch)).ConfigureAwait(false); }
        catch (Exception error)
        {
            foreach (var request in batch)
            {
                request.Dispose();
                request.Completion.TrySetResult(Failure(error));
            }
        }
    }

    private Task Apply(List<Request> batch)
    {
        var accepted = new List<Request>(batch.Count);
        foreach (var request in batch)
        {
            // Cancellation competes only with admission, never with an applied edit or its write.
            if (!request.TryAccept()) continue;
            try { request.Mutation?.Invoke(); accepted.Add(request); }
            catch (Exception error)
            {
                try { request.Edit?.Undo(); }
                catch (Exception rollback) { error = new AggregateException(error, rollback); }
                request.Completion.TrySetResult(Failure(error));
            }
        }
        if (accepted.Count == 0) return Task.CompletedTask;
        Task<ConfigSaveResult> write;
        try { write = persist(capture(), accepted.Exists(item => item.Publish)); }
        catch (Exception error) { write = Task.FromResult(Failure(error)); }
        return CompleteAsync(accepted, write);
    }

    private Task PostAsync(Func<Task> work)
    {
        var completion = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        schedule(() =>
        {
            try { completion.SetResult(work()); }
            catch (Exception error) { completion.SetException(error); }
        });
        return completion.Task.Unwrap();
    }

    private async Task ForgetSettledAsync(Task batchTask)
    {
        try { await batchTask.ConfigureAwait(false); }
        finally { lock (_sync) _settling.Remove(batchTask); }
    }

    public Task WaitForPendingAsync()
    {
        lock (_sync) return Task.WhenAll(_settling);
    }

    public void Seal()
    {
        lock (_sync) _sealed = true;
        Drain();
    }

    private async Task CompleteAsync(List<Request> requests, Task<ConfigSaveResult> persistence)
    {
        ConfigSaveResult result;
        try { result = await persistence.ConfigureAwait(false); }
        catch (Exception error) { result = Failure(error); }
        if (!result.Success && requests.Exists(r => r.Edit?.HasChanges == true))
        {
            try
            {
                await PostAsync(async () =>
                {
                    List<Exception>? errors = null;
                    for (int i = requests.Count - 1; i >= 0; i--)
                    {
                        try { requests[i].Edit?.Undo(); }
                        catch (Exception error) { (errors ??= []).Add(error); }
                    }
                    if (errors is not null) throw new AggregateException(errors);
                    // A compatibility save can have captured this edit while the first write was in flight.
                    var rollback = await persist(capture(), false).ConfigureAwait(false);
                    if (!rollback.Success) throw rollback.Exception ?? new System.IO.IOException(rollback.ErrorMessage);
                }).ConfigureAwait(false);
            }
            catch (Exception rollback)
            {
                result = Failure(new ConfigEditRollbackException("Configuration compensation failed.",
                    result.Exception ?? new System.IO.IOException(result.ErrorMessage), rollback));
            }
        }
        foreach (var request in requests) request.Completion.TrySetResult(result);
    }

    private static ConfigSaveResult Failure(Exception error) => new() { ErrorMessage = error.Message, Exception = error };
    private sealed class Request : IDisposable
    {
        public Action? Mutation { get; }
        public bool Publish { get; }
        public TaskCompletionSource<ConfigSaveResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;
        private int _claimed;
        internal ConfigFieldEdit? Edit { get; }
        public Request(Action? mutation, ConfigFieldEdit? edit, bool publish, CancellationToken token)
        {
            Mutation = mutation; Edit = edit; Publish = publish;
            _registration = token.Register(() =>
            {
                if (Interlocked.CompareExchange(ref _claimed, 1, 0) == 0) Completion.TrySetCanceled(token);
            });
        }
        internal bool TryAccept()
        {
            var accepted = Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
            Dispose();
            return accepted;
        }
        public void Dispose() => _registration.Dispose();
    }
}

/// <summary>UI-owned compensations for writes to individual persisted fields.</summary>
internal sealed class ConfigFieldEdit
{
    private readonly Stack<Action> _undo = new();
    internal bool HasChanges => _undo.Count != 0;
    internal Func<bool>? StillOwnsRevision { get; set; }

    public void Set<TValue>(Func<TValue> read, Action<TValue> write, TValue value)
    {
        var previous = read();
        if (EqualityComparer<TValue>.Default.Equals(previous, value)) return;
        _undo.Push(() =>
        {
            // A later edit of this field wins. Unrelated fields are never copied back.
            if (EqualityComparer<TValue>.Default.Equals(read(), value)) write(previous);
        });
        write(value);
    }

    internal void Undo()
    {
        if (StillOwnsRevision?.Invoke() == false) return;
        List<Exception>? errors = null;
        while (_undo.TryPop(out var undo))
        {
            try { undo(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException(errors);
    }
}
