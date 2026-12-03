using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using FolderRewind.Services;

namespace FolderRewind.History.Retention;

public enum HistoryMaintenanceState
{
    WaitingForIdle, WaitingForCloud, Preparing, Committing, Reclaiming, Paused,
    NeedsCompaction, Completed, NeedsAttention, RetryPending, WaitingForAuthorization, WaitingForGroupRetry, GroupsNeedAttention
}

public sealed record HistoryMaintenanceJob
{
    public int Version { get; init; } = 1;
    public string ConfigId { get; init; } = "";
    public string JobId { get; init; } = Guid.NewGuid().ToString("N");
    public long RequestedGeneration { get; init; }
    public long ProcessedGeneration { get; init; }
    public string LastRequestMarker { get; init; } = "";
    public DateTimeOffset NotBeforeUtc { get; init; }
    public DateTimeOffset? LastAttemptUtc { get; init; }
    public int Failures { get; init; }
    public HistoryMaintenanceState State { get; init; }
    public ImmutableArray<HistoryCleanupGroupFault> GroupFaults { get; init; } = [];
    public string Diagnostic { get; init; } = "";
    [JsonIgnore] public bool IsExecuting => State is HistoryMaintenanceState.Preparing or HistoryMaintenanceState.Committing or HistoryMaintenanceState.Reclaiming;
    [JsonIgnore] public bool HasPending => RequestedGeneration > ProcessedGeneration;
}

/// <summary>Device-local scheduling evidence. It never grants permission to delete a path.</summary>
public sealed class HistoryMaintenanceJobStore(string configId, string localStateRoot)
{
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = Gates.GetOrAdd(Path.GetFullPath(Path.Combine(localStateRoot, "maintenance-job.json")), _ => new());
    public string ConfigId { get; } = configId;
    private string PathForJob => Path.Combine(localStateRoot, "maintenance-job.json");
    public HistoryMaintenanceJob Read()
    {
        lock (_sync)
        {
            if (!File.Exists(PathForJob)) return new() { ConfigId = ConfigId, State = HistoryMaintenanceState.Completed };
            using var stream = new FileStream(PathForJob, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("Maintenance scheduling evidence exceeds its bound.");
            var job = JsonSerializer.Deserialize(stream, MaintenanceJsonContext.Default.HistoryMaintenanceJob);
            // Earlier v1 jobs have no group failures. Source-generated deserialization
            // supplies a default ImmutableArray when the init-only field is absent.
            if (job is { GroupFaults.IsDefault: true }) job = job with { GroupFaults = [] };
            if (job is null || job.Version != 1 || job.ConfigId != ConfigId || !Guid.TryParseExact(job.JobId, "N", out _)
                || job.GroupFaults.Any(f => f is null || string.IsNullOrEmpty(f.GroupId) || f.Issues.IsDefaultOrEmpty
                    || !Guid.TryParseExact(f.IncidentId, "N", out _) || f.Failures is < 0 or > 3)
                || job.GroupFaults.Select(f => f.GroupId).Distinct(StringComparer.Ordinal).Count() != job.GroupFaults.Length
                || job.ProcessedGeneration < 0 || job.RequestedGeneration < job.ProcessedGeneration || !Enum.IsDefined(job.State))
                throw new InvalidDataException("Maintenance scheduling evidence requires recovery.");
            return job;
        }
    }
    public HistoryMaintenanceJob Update(Func<HistoryMaintenanceJob, HistoryMaintenanceJob> change)
    {
        lock (_sync)
        {
            var current = Read();
            var job = change(current);
            if (job != current)
                AtomicFileService.Write(PathForJob, stream =>
                {
                    JsonSerializer.Serialize(stream, job, MaintenanceJsonContext.Default.HistoryMaintenanceJob);
                    if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("Maintenance scheduling evidence exceeds its bound.");
                });
            return job;
        }
    }
    public HistoryMaintenanceJob Request(string marker, DateTimeOffset now, IReadOnlySet<string>? changedSources = null, bool recheckAll = false)
        => Update(job => marker.Length > 0 && job.LastRequestMarker == marker ? job : job with
        {
            RequestedGeneration = checked(job.RequestedGeneration + 1), LastRequestMarker = marker,
            GroupFaults = Rearm(job.GroupFaults, changedSources, recheckAll),
            NotBeforeUtc = !job.HasPending || job.State == HistoryMaintenanceState.WaitingForGroupRetry && job.NotBeforeUtc > now.AddSeconds(120)
                ? now.AddSeconds(120) : job.NotBeforeUtc,
            State = job.State == HistoryMaintenanceState.Paused || job.IsExecuting ? job.State : HistoryMaintenanceState.WaitingForIdle,
            Failures = 0, Diagnostic = ""
        });

    internal static ImmutableArray<HistoryCleanupGroupFault> Rearm(ImmutableArray<HistoryCleanupGroupFault> faults,
        IReadOnlySet<string>? sources, bool all)
        => [.. faults.Select(f => all || sources != null && f.GroupId.Split(',').Any(sources.Contains) ? f.Recheck() : f)];

    internal HistoryMaintenanceJob RecordGroupResults(HistoryMaintenanceJob started, HistoryCleanupReport report,
        DateTimeOffset now, out IReadOnlyList<HistoryCleanupGroupFault> newIncidents)
    {
        var alerts = new List<HistoryCleanupGroupFault>();
        var updated = Update(current =>
        {
            var faults = current.GroupFaults.ToDictionary(f => f.GroupId);
            var groups = report.Sources.GroupBy(row => row.GroupId).ToDictionary(group => group.Key);
            foreach (var obsolete in faults.Keys.Except(groups.Keys).ToArray()) faults.Remove(obsolete);
            foreach (var (id, rows) in groups)
            {
                if (rows.Any(row => row.DeferredFault || row.Status is "Deferred" or "Canceled" or "Pending" or "Interrupted")) continue;
                var issues = rows.Where(row => row.Status is "Blocked" or "Incomplete")
                    .SelectMany(row => row.Issues).Distinct().OrderBy(i => i.Code).ThenBy(i => i.Version).ThenBy(i => i.Detail).ToImmutableArray();
                if (issues.IsEmpty) { faults.Remove(id); continue; }
                faults.TryGetValue(id, out var prior);
                var same = prior != null && prior.Issues.SequenceEqual(issues);
                var failures = same ? Math.Min(3, prior!.Failures + 1) : 1;
                var fault = new HistoryCleanupGroupFault(id, string.Join(", ", rows.Select(r => r.Name)), same ? prior!.IncidentId : Guid.NewGuid().ToString("N"),
                    issues, failures, now.AddMinutes(failures == 1 ? 1 : 5));
                if (!same) alerts.Add(fault);
                var original = started.GroupFaults.FirstOrDefault(f => f.GroupId == id);
                // A request may have rearmed this group while its old attempt was running.
                if (current.RequestedGeneration > started.RequestedGeneration && prior?.Failures == 0 && original?.Failures != 0)
                    fault = fault.Recheck();
                faults[id] = fault;
            }
            var ordered = faults.Values.OrderBy(f => f.GroupId, StringComparer.Ordinal).ToImmutableArray();
            return current.GroupFaults.SequenceEqual(ordered) ? current : current with { GroupFaults = ordered };
        });
        newIncidents = alerts;
        return updated;
    }

}

public readonly record struct HistoryMaintenanceActivity(TimeSpan IdleFor, double CpuPercent, double DiskQueue, bool Available = true)
{
    public bool CanStart => Available && IdleFor >= TimeSpan.FromSeconds(60) && CpuPercent < 20 && DiskQueue < 0.5;
    public bool MustYield => !Available || IdleFor < TimeSpan.FromSeconds(60) || CpuPercent >= 60 || DiskQueue >= 2;
}

/// <summary>One global worker, with UI, configuration and activity supplied by the Host.</summary>
public sealed class HistoryMaintenanceCoordinator(
    Func<HistoryMaintenanceActivity> activity,
    Func<bool> foregroundBusy,
    Func<HistoryMaintenanceJob, IProgress<string>, CancellationToken, Task<HistoryMaintenanceState>> execute,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, HistoryMaintenanceJobStore> _stores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _immediate = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _disabled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _wakeDuringAttempt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HistoryMaintenanceJob> _queueFaults = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _execution = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _lifetime, _attempt;
    private Task _worker = Task.CompletedTask;
    private string? _activeConfig;
    private bool _runRequested, _disposed;
    private bool _forced;
    private int _idleSamples, _busySamples;
    public event Action<HistoryMaintenanceJob>? Changed;
    public event Action<string, Exception>? Faulted;

    public void Register(HistoryMaintenanceJobStore store)
    {
        _disabled.TryRemove(store.ConfigId, out _);
        _stores.TryAdd(store.ConfigId, store);
    }
    public HistoryMaintenanceJob Request(HistoryMaintenanceJobStore store, string marker, IReadOnlySet<string>? changedSources = null, bool recheckAll = false)
    {
        Register(store);
        HistoryMaintenanceJob job;
        try { job = store.Request(marker, _clock.GetUtcNow(), changedSources, recheckAll); }
        catch (Exception ex) when (IsQueueFailure(ex))
        {
            SuspendQueue(store.ConfigId, null, ex);
            throw;
        }
        Publish(_queueFaults.TryGetValue(job.ConfigId, out var fault) ? job with
            { State = HistoryMaintenanceState.NeedsAttention, Diagnostic = fault.Diagnostic } : job);
        return job;
    }
    public void PublishCurrent(string configId)
    {
        if (_queueFaults.TryGetValue(configId, out var fault)) Publish(fault);
        else if (_stores.TryGetValue(configId, out var store)) Publish(store.Read());
    }
    public void Pause(string configId)
    {
        if (!_stores.TryGetValue(configId, out var store)) return;
        if (TryUpdate(store, null, j => j with { State = HistoryMaintenanceState.Paused }, out var paused))
            Publish(paused);
        lock (_sync) if (_activeConfig == configId) _attempt?.Cancel();
    }
    public void Resume(string configId, bool immediately = false)
    {
        if (!_stores.TryGetValue(configId, out var store)) return;
        _queueFaults.TryGetValue(configId, out var previous);
        if (!TryUpdate(store, previous, j => j with
        {
            GroupFaults = immediately ? HistoryMaintenanceJobStore.Rearm(j.GroupFaults, null, true) : j.GroupFaults,
            State = HistoryMaintenanceState.WaitingForIdle, NotBeforeUtc = immediately ? _clock.GetUtcNow() : j.NotBeforeUtc,
            RequestedGeneration = j.HasPending ? j.RequestedGeneration : checked(j.RequestedGeneration + 1), Failures = 0, Diagnostic = ""
        }, out var resumed)) return;
        if (immediately) _immediate[configId] = 0;
        _queueFaults.TryRemove(configId, out _);
        Publish(resumed);
    }
    public void RequestYield()
    { lock (_sync) _attempt?.Cancel(); }
    public void Start()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _runRequested = true;
            if (!_worker.IsCompleted) return;
            if (ExecutionContext.IsFlowSuppressed()) StartWorker();
            else using (ExecutionContext.SuppressFlow()) StartWorker();
        }
    }

    private void StartWorker()
    {
        _lifetime?.Dispose();
        _lifetime = new();
        var token = _lifetime.Token;
        _idleSamples = _busySamples = 0;
        _worker = Task.Run(() => RunAsync(token));
        _ = _worker.ContinueWith(stopped =>
        {
            lock (_sync)
                if (ReferenceEquals(_worker, stopped) && _runRequested && token.IsCancellationRequested)
                    Start();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private async Task RunAsync(CancellationToken token)
    {
        using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(token);
        var observer = MonitorAsync(monitoring.Token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                await RunOnceAsync(token, observeActivity: false).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(5), _clock, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            monitoring.Cancel();
            try { await observer.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }
    private async Task MonitorAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        { ObserveActivity(); await Task.Delay(TimeSpan.FromSeconds(5), _clock, token).ConfigureAwait(false); }
    }
    public void ObserveActivity()
    {
        var sample = activity();
        lock (_sync)
        {
            _idleSamples = sample.CanStart ? Math.Min(3, _idleSamples + 1) : 0;
            _busySamples = sample.Available && sample.CpuPercent < 60 && sample.DiskQueue < 2 ? 0 : _busySamples + 1;
            if (_attempt is not null && (foregroundBusy() || !_forced && (sample.IdleFor < TimeSpan.FromSeconds(60) || !sample.Available || _busySamples >= 3)))
                _attempt.Cancel();
        }
    }
    public async Task RunOnceAsync(CancellationToken token = default, bool observeActivity = true)
    {
        if (observeActivity) ObserveActivity();
        if (foregroundBusy() || !await _execution.WaitAsync(0, token).ConfigureAwait(false)) return;
        try
        {
            foreach (var store in _stores.Values.Where(s => !IsSuspended(s.ConfigId)).OrderBy(SafeLastAttempt))
            {
                if (IsSuspended(store.ConfigId)) continue;
                HistoryMaintenanceJob job;
                try { job = store.Read(); }
                catch (Exception ex) when (IsQueueFailure(ex)) { SuspendQueue(store.ConfigId, null, ex); continue; }
                if (!job.HasPending || job.State is HistoryMaintenanceState.Paused or HistoryMaintenanceState.NeedsAttention
                    or HistoryMaintenanceState.NeedsCompaction || job.NotBeforeUtc > _clock.GetUtcNow()
                    || _idleSamples < 3 && !_immediate.ContainsKey(job.ConfigId)) continue;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (_sync) { _attempt = attempt; _activeConfig = job.ConfigId; _forced = _immediate.TryRemove(job.ConfigId, out _); }
                try { if (await RunAttemptAsync(store, job, attempt).ConfigureAwait(false)) break; }
                finally { lock (_sync) { _attempt = null; _activeConfig = null; _forced = false; } }
            }
        }
        finally { _execution.Release(); }
    }

    private async Task<bool> RunAttemptAsync(HistoryMaintenanceJobStore store, HistoryMaintenanceJob job, CancellationTokenSource attempt)
    {
        bool started = false;
        if (!TryUpdate(store, job, j =>
        {
            // Pause and preparation share the durable store lock.
            if (!j.HasPending || j.State is HistoryMaintenanceState.Paused or HistoryMaintenanceState.NeedsAttention
                or HistoryMaintenanceState.NeedsCompaction || _disabled.ContainsKey(j.ConfigId)) return j;
            _wakeDuringAttempt.TryRemove(j.ConfigId, out _);
            started = true;
            return j with { State = HistoryMaintenanceState.Preparing, LastAttemptUtc = _clock.GetUtcNow() };
        }, out var current) || !started) return false;

        Publish(current);
        long generation = current.RequestedGeneration;
        Func<HistoryMaintenanceJob, HistoryMaintenanceJob> finish;
        Exception? error = null;
        try
        {
            attempt.Token.ThrowIfCancellationRequested();
            var state = await execute(current, new Stage(stage =>
            {
                var next = stage == "committing" ? HistoryMaintenanceState.Committing
                    : stage == "reclaiming" ? HistoryMaintenanceState.Reclaiming : HistoryMaintenanceState.Preparing;
                if (current.State == next || _queueFaults.ContainsKey(store.ConfigId)) return;
                if (!TryUpdate(store, current, j => j.State == HistoryMaintenanceState.Paused ? j : j with { State = next }, out var updated))
                {
                    attempt.Cancel();
                    return;
                }
                if (updated != current) Publish(updated);
                current = updated;
            }), attempt.Token).ConfigureAwait(false);
            finish = j => j with
            {
                State = j.State == HistoryMaintenanceState.Paused ? j.State
                    : j.RequestedGeneration > generation ? HistoryMaintenanceState.WaitingForIdle : state,
                ProcessedGeneration = state is HistoryMaintenanceState.Completed or HistoryMaintenanceState.NeedsCompaction or HistoryMaintenanceState.GroupsNeedAttention ? generation : j.ProcessedGeneration,
                NotBeforeUtc = state == HistoryMaintenanceState.WaitingForGroupRetry && j.RequestedGeneration == generation
                    ? j.GroupFaults.Where(f => f.Failures < 3).Select(f => f.RetryAtUtc).DefaultIfEmpty(_clock.GetUtcNow()).Min()
                    : RetryDeadline(j.ConfigId, state),
                Failures = 0, Diagnostic = ""
            };
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            finish = j => j.State == HistoryMaintenanceState.Paused ? j : j with { State = HistoryMaintenanceState.WaitingForIdle };
        }
        catch (Exception ex)
        {
            error = ex;
            finish = j => j with
            {
                Failures = j.Failures + 1,
                State = j.State == HistoryMaintenanceState.Paused ? j.State
                    : j.Failures >= 2 ? HistoryMaintenanceState.NeedsAttention : HistoryMaintenanceState.RetryPending,
                NotBeforeUtc = _clock.GetUtcNow().AddMinutes(j.Failures == 0 ? 1 : j.Failures == 1 ? 5 : 15),
                Diagnostic = FormatDiagnostic(ex)
            };
        }
        if (!_queueFaults.ContainsKey(store.ConfigId) && TryUpdate(store, current, finish, out var finished))
            Publish(finished);
        if (error is not null) Faulted?.Invoke(store.ConfigId, error);
        return true;
    }

    private bool TryUpdate(HistoryMaintenanceJobStore store, HistoryMaintenanceJob? known,
        Func<HistoryMaintenanceJob, HistoryMaintenanceJob> change, out HistoryMaintenanceJob updated)
    {
        try { updated = store.Update(change); return true; }
        catch (Exception ex) when (IsQueueFailure(ex))
        {
            SuspendQueue(store.ConfigId, known, ex);
            updated = null!;
            return false;
        }
    }

    private void SuspendQueue(string configId, HistoryMaintenanceJob? known, Exception error)
    {
        var lastKnown = known ?? _queueFaults.GetValueOrDefault(configId) ?? new HistoryMaintenanceJob { ConfigId = configId };
        var fault = lastKnown with { State = HistoryMaintenanceState.NeedsAttention, Diagnostic = FormatDiagnostic(error) };
        _queueFaults[configId] = fault;
        _immediate.TryRemove(configId, out _);
        Publish(fault);
        Faulted?.Invoke(configId, error);
    }

    private static bool IsQueueFailure(Exception error)
        => error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;

    private bool IsSuspended(string configId)
        => _disabled.ContainsKey(configId) || _queueFaults.ContainsKey(configId);

    private static string FormatDiagnostic(Exception error)
    {
        var detail = error.GetType().Name + ": " + error.Message;
        return detail.Length > 4096 ? detail[..4096] : detail;
    }
    private static DateTimeOffset SafeLastAttempt(HistoryMaintenanceJobStore store)
    { try { return store.Read().LastAttemptUtc ?? DateTimeOffset.MinValue; } catch { return DateTimeOffset.MinValue; } }
    private void Publish(HistoryMaintenanceJob job) => Changed?.Invoke(job);
    private sealed class Stage(Action<string> callback) : IProgress<string> { public void Report(string value) => callback(value); }
    private DateTimeOffset RetryDeadline(string configId, HistoryMaintenanceState state)
    {
        var released = _wakeDuringAttempt.TryRemove(configId, out _);
        if (state == HistoryMaintenanceState.WaitingForAuthorization) return released ? _clock.GetUtcNow() : _clock.GetUtcNow().AddMinutes(5);
        return _clock.GetUtcNow().AddSeconds(state == HistoryMaintenanceState.WaitingForCloud ? released ? 0 : 300 : 5);
    }

    public void Wake(string configId)
    {
        if (IsSuspended(configId) || !_stores.TryGetValue(configId, out var store)) return;
        bool awakened = false;
        if (TryUpdate(store, null, j =>
        {
            if (!j.HasPending) return j;
            // Share the store lock with the transition to WaitingForCloud: a
            // release can arrive after the attempt observes Held but before it publishes waiting.
            if (j.IsExecuting) _wakeDuringAttempt[j.ConfigId] = 0;
            if (j.State is not (HistoryMaintenanceState.WaitingForCloud or HistoryMaintenanceState.WaitingForAuthorization)) return j;
            awakened = true;
            return j with { NotBeforeUtc = _clock.GetUtcNow() };
        }, out var updated) && awakened) Publish(updated);
    }
    public async ValueTask<IAsyncDisposable> EnterManualAsync(CancellationToken token)
    {
        RequestYield();
        await _execution.WaitAsync(token).ConfigureAwait(false);
        return new ManualLease(_execution);
    }
    private sealed class ManualLease(SemaphoreSlim semaphore) : IAsyncDisposable
    { public ValueTask DisposeAsync() { semaphore.Release(); return ValueTask.CompletedTask; } }

    public async Task StopForConfigAsync(string configId, CancellationToken token = default)
    {
        _disabled[configId] = 0;
        lock (_sync) if (_activeConfig == configId) _attempt?.Cancel();
        await _execution.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _stores.TryRemove(configId, out _);
            _immediate.TryRemove(configId, out _);
            _queueFaults.TryRemove(configId, out _);
            _wakeDuringAttempt.TryRemove(configId, out _);
        }
        finally { _execution.Release(); }
    }
    public async Task StopAsync(CancellationToken token = default)
    {
        Task stopping;
        lock (_sync)
        {
            _runRequested = false;
            stopping = _worker;
            _lifetime?.Cancel();
            _attempt?.Cancel();
        }
        await stopping.WaitAsync(token).ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await StopAsync().ConfigureAwait(false);
        _lifetime?.Dispose();
        _execution.Dispose();
    }
}

[JsonSerializable(typeof(HistoryMaintenanceJob))]
internal partial class MaintenanceJsonContext : JsonSerializerContext;
