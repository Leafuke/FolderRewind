using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.Interop;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.History.Application;
using FolderRewind.Models;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService
{
    internal sealed class Work(MinecraftInteropService host, string id, string kind, string configId, string target,
        string? initiator, string? actionBinding = null, bool folderCopy = false, bool allowUncoordinatedCopy = false) : ICorrelatedOperationSteps
    {
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Id => id;
        internal Guid GuidId => Guid.Parse(id);
        internal string Kind => kind;
        internal Func<Task>? BeforeWorldExit { get; set; }
        internal string ConfigId => configId;
        internal bool MayHaveOpened { get; private set; }
        internal bool OpenConfirmed { get; private set; }
        internal bool MustKeepGuard { get; private set; }
        private readonly object _gate = new();
        private Pending? _step;
        private readonly Dictionary<string, (string Session, string Outcome, bool Continuous, string? Handoff)> _acks = [];
        private readonly Dictionary<Guid, string> _copyFrozen = [];
        private readonly HashSet<Guid> _copyThawed = [];
        private readonly HashSet<Guid> _copyReleased = [];
        private readonly HashSet<Guid> _copyFreezeClaimed = [];
        private readonly HashSet<Guid> _publishedSaves = [];
        internal bool CopyFrozen(Guid source) { lock (_gate) return _copyFrozen.ContainsKey(source); }
        internal string? CopyWorld(Guid source) { lock (_gate) return _copyFrozen.GetValueOrDefault(source); }
        internal bool CopyThawed(Guid source) { lock (_gate) return _copyThawed.Contains(source); }
        internal bool CopyReleaseUnknown(Guid source)
        { lock (_gate) return _copyFreezeClaimed.Contains(source) && !_copyReleased.Contains(source); }
        private readonly HashSet<string> _observers = initiator is null ? [] : [initiator];
        private Binding? _exited;

        internal bool CheckoutReleased
        {
            get { lock (_gate) return _exited is { } peer && peer.Id == actionBinding && peer.Session == initiator; }
        }
        private string? _handoff;
        private bool _eligible;

        private sealed class Pending(Binding peer, string kind, Guid? releases)
        {
            internal readonly string Id = Guid.NewGuid().ToString("D");
            internal readonly Binding Peer = peer;
            internal readonly string Kind = kind;
            internal readonly Guid? Releases = releases;
            internal readonly TaskCompletionSource<CorrelatedStepResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly long StartedAt = Environment.TickCount64;
            internal long Deadline = Environment.TickCount64 + 5000;
            internal long LaunchUntil;
            internal bool Claimed;
        }

        internal bool Involves(string session) { lock (_gate) return _observers.Contains(session); }
        internal JsonObject Update(Action<JsonObject> apply, JsonObject? ack = null)
        {
            lock (_gate)
            {
                var snapshot = host._receipts.Change(id, apply, ack);
                foreach (var session in _observers) host.Hint(session,id,snapshot["rev"]!.GetValue<long>());
                return snapshot;
            }
        }

        internal JsonObject Read(string? session)
        {
            lock (_gate)
            {
                var s = host._receipts.Get(id);
                ProjectStep(s,session);
                return s;
            }
        }

        internal void ProjectStep(JsonObject snapshot, string? session)
        {
            lock (_gate)
            {
                snapshot.Remove("step");
                if (_step is not { } p || p.Peer.Session != session || p.Done.Task.IsCompleted) return;
                var step = new JsonObject { ["stepId"] = p.Id, ["kind"] = p.Kind, ["sessionId"] = session,
                    ["targetRef"] = p.Peer.Target, ["status"] = p.Claimed ? "claimed" : "pending",
                    ["remainingMs"] = Math.Max(0, p.Deadline - Environment.TickCount64) };
                if (p.Releases is Guid previous) step["releasesStepId"] = previous.ToString("D");
                snapshot["step"] = step;
            }
        }

        internal void MutationStarting()
        {
            MustKeepGuard = true;
            Update(s => { s["disk"] = "unknown"; s["phase"] = "committing"; });
        }

        internal void MutationObserved(HistoryRestoreResult result)
        {
            var disk = result.Status switch
            {
                HistoryRestoreStatus.Committed or HistoryRestoreStatus.CommittedWithPostActionWarning
                    or HistoryRestoreStatus.CommittedRecoveryRequired => "committed",
                HistoryRestoreStatus.MutationFailedRolledBack => "rolledBack",
                HistoryRestoreStatus.NoChanges or HistoryRestoreStatus.BlockedBeforeMutation => "untouched",
                _ => "unknown"
            };
            lock (_gate)
            {
                MustKeepGuard = disk == "unknown" || result.Status == HistoryRestoreStatus.CommittedRecoveryRequired;
                _eligible = !MustKeepGuard;
                Update(s => { s["disk"] = disk; s["recoveryPending"] = MustKeepGuard;
                    s["reopen"] = _exited is null ? "notRequested" : _eligible ? "eligible" : "blocked"; });
            }
        }

        public async ValueTask<CorrelatedStepResult> RequestAsync(Guid operationId, Guid folderId, string physicalRoot,
            string stepKind, Guid? releasesStepId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GuidId != operationId || stepKind is not ("saveAndFreeze" or "thaw" or "saveAndExit" or "open"))
                throw Reject("step_conflict");
            if (stepKind == "saveAndExit" && BeforeWorldExit is { } recheck)
                await recheck().ConfigureAwait(false);
            var sourceTarget = SourceTargetRef(ConfigId, folderId);
            Binding[] peers;
            try
            {
                var physical = MinecraftTargetGuard.Canonical(physicalRoot);
                peers = host._bindings.Values.Where(b => b.Target == sourceTarget
                    && SameRoot(MinecraftTargetGuard.Canonical(b.Root), physical)).ToArray();
            }
            catch (Exception error) when (IsBackupStep(stepKind) && error is
                (InteropError or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException))
            {
                LogBackupStepRejected(GuidId, folderId, stepKind, "target_unverified");
                throw;
            }
            // A submitting game has already proved this exact binding. A stale binding from
            // an earlier JVM must neither take its action nor prevent the new owner from saving.
            if (!folderCopy && actionBinding is not null && target == sourceTarget)
                peers = peers.Where(b => b.Session == initiator && b.Id == actionBinding).ToArray();
            if (stepKind == "saveAndFreeze" && releasesStepId is null && (!folderCopy || allowUncoordinatedCopy) && peers.Length <= 1
                && (peers.Length == 0 || !Volatile.Read(ref host._registered)))
            {
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_step is null && !_publishedSaves.Contains(folderId))
                    {
                        LogBackupStepRejected(GuidId, folderId, stepKind, peers.Length == 0 ? "no_binding" : "interop_unavailable");
                        return SaveUnavailable;
                    }
                }
            }
            if (peers.Length != 1) throw Reject(peers.Length == 0 ? "stale_binding" : "target_ambiguous");
            var peer = peers[0];
            if (folderCopy && !peer.FolderCopy) throw Reject("unsupported_option");
            Pending p;
            lock (_gate)
            {
                if (_step is not null || (stepKind == "open" && (!_eligible || _exited != peer))
                    || (stepKind == "thaw" && (releasesStepId is null || !_acks.TryGetValue(releasesStepId.Value.ToString("D"),out var prior)
                        || prior.Session != peer.Session || prior.Outcome != "frozen")))
                    throw Reject("step_conflict");
                if (stepKind == "open")
                {
                    var guard = NativeHistoryRestoreOrchestrator.Current?.Guard ?? throw new InteropError("target_unverified");
                    guard.PrepareOpen(physicalRoot);
                }
                _observers.Add(peer.Session);
                _step = p = new(peer,stepKind,releasesStepId);
                if (stepKind == "saveAndFreeze") _publishedSaves.Add(folderId);
                Update(s => { s["phase"] = stepKind == "open" ? "postAction" : "waitingGame"; ProjectStep(s,peer.Session); });
                LogBackupStep(p, "publish", "pending");
            }

            string? interrupted = null;
            try
            {
                while (true)
                {
                    var remaining = Volatile.Read(ref p.Deadline) - Environment.TickCount64;
                    if (remaining <= 0)
                    {
                        interrupted = "expired";
                        throw new InteropError("step_expired");
                    }
                    try { return await p.Done.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(1000,remaining)), cancellationToken).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        if (host._token.IsCancellationRequested) throw new OperationCanceledException(host._token);
                        if (!p.Claimed) host.Hint(peer.Session,id,host._receipts.Get(id)["rev"]!.GetValue<long>());
                    }
                }
            }
            catch (OperationCanceledException)
            {
                interrupted = "cancelled";
                throw;
            }
            finally
            {
                lock (_gate)
                {
                    if (interrupted is not null)
                        LogBackupStep(p, p.Claimed ? "ack" : "claim", interrupted);
                    _step = null;
                    if (!p.Claimed && stepKind is "saveAndFreeze" or "saveAndExit")
                        host._bindings.TryRemove(new KeyValuePair<string, Binding>(peer.Session, peer));
                    Update(s => { s.Remove("step"); if (stepKind == "open" && !p.Done.Task.IsCompletedSuccessfully) s["followUp"] = "unconfirmed"; });
                }
            }

            InteropError Reject(string code)
            {
                LogBackupStepRejected(GuidId, folderId, stepKind, code);
                return new InteropError(code);
            }
        }

        private void LogBackupStep(Pending step, string stage, string outcome, bool? continuous = null)
        {
            if (!IsBackupStep(step.Kind)) return;
            var message = $"event=minecraft.backup.step; operationId={Id}; stepId={step.Id}; stepKind={step.Kind}; "
                + $"stage={stage}; outcome={outcome}; elapsedMs={Environment.TickCount64 - step.StartedAt}; binding={step.Peer.Id[..8]}";
            if (step.Releases is Guid released) message += $"; releasesStepId={released:D}";
            if (continuous is bool confirmed) message += confirmed ? "; continuous=true" : "; continuous=false";
            var level = outcome is "expired" or "failed" or "abandoned" || continuous == false ? LogLevel.Warning : LogLevel.Info;
            LogService.Log(message, level, "KnotLink");
        }

        internal JsonObject Respond(JsonObject body)
        {
            var key = body.Uuid("stepId");
            var session = body.Uuid("sessionId");
            var verb = body.Required("verb");
            var handoff = body.ContainsKey("handoffId") ? body.Uuid("handoffId") : null;
            var outcome = (string?)body["outcome"];
            var continuous = (bool?)body["continuous"] ?? false;
            lock (_gate)
            {
                if (verb == "ack" && _acks.TryGetValue(key,out var old))
                {
                    if (old != (session,outcome,continuous,handoff)) throw new InteropError("step_conflict");
                    return Read(session);
                }
                var p = _step;
                if (p is null || key != p.Id || session != p.Peer.Session || Environment.TickCount64 >= p.Deadline)
                    throw new InteropError("step_expired");
                if (!host._bindings.TryGetValue(session,out var current) || current != p.Peer) throw new InteropError("stale_binding");
                if (p.Kind == "open" && (handoff != _handoff || !_eligible)) throw new InteropError("step_conflict");
                if (verb == "claim")
                {
                    if (outcome is not null || body.ContainsKey("continuous")) throw new InteropError("invalid_message");
                    if (!p.Claimed)
                    {
                        p.Claimed = true;
                        if (folderCopy && p.Kind == "saveAndFreeze") _copyFreezeClaimed.Add(Guid.Parse(p.Peer.Target.Split('/')[^1]));
                        p.LaunchUntil = Environment.TickCount64 + 5000;
                        Volatile.Write(ref p.Deadline,Environment.TickCount64 + 30000);
                        if (p.Kind == "open") MayHaveOpened = true;
                        Update(s => { ProjectStep(s,session); });
                        LogBackupStep(p, "claim", "accepted");
                    }
                    var remaining = (p.Kind == "open" ? p.LaunchUntil : p.Deadline) - Environment.TickCount64;
                    if (remaining <= 0) throw new InteropError("step_expired");
                    return new() { ["stepId"] = key, ["kind"] = p.Kind, ["remainingMs"] = remaining };
                }
                if (verb != "ack" || !p.Claimed || outcome is null) throw new InteropError("step_conflict");
                var valid = outcome is "failed" or "abandoned" || p.Kind switch
                {
                    "saveAndFreeze" => outcome == "frozen",
                    "thaw" => outcome == "thawed" && body.ContainsKey("continuous"),
                    "saveAndExit" => outcome == "released" && (p.Peer.Environment != "dedicated" || handoff is not null),
                    "open" => outcome == (p.Peer.Environment == "dedicated" ? "scriptStarted" : "opened"),
                    _ => false
                };
                if (!valid) throw new InteropError("step_conflict");
                if (p.Kind == "saveAndExit" && outcome == "released") { _exited = p.Peer; _handoff = handoff; }
                if (p.Kind == "open") OpenConfirmed = outcome is "opened" or "failed" or "abandoned";
                if (folderCopy)
                {
                    var source = Guid.Parse(p.Peer.Target.Split('/')[^1]);
                    if (p.Kind == "saveAndFreeze" && outcome == "frozen") _copyFrozen[source] = p.Peer.Root;
                    if (p.Kind == "thaw" && outcome == "thawed")
                    {
                        _copyReleased.Add(source);
                        if (continuous) _copyThawed.Add(source);
                    }
                }
                var snapshot = Update(s =>
                {
                    s.Remove("step");
                    if (p.Kind == "open") s["followUp"] = outcome == "failed" ? "openFailed" : outcome;
                },body);
                _acks.Add(key,(session,outcome,continuous,handoff));
                p.Done.TrySetResult(new(Guid.Parse(key),outcome,continuous));
                LogBackupStep(p, "ack", outcome, outcome == "thawed" ? continuous : null);
                return snapshot;
            }
        }
    }

    private static bool IsBackupStep(string kind) => kind is "saveAndFreeze" or "thaw";

    internal static void LogBackupStepRejected(Guid operationId, Guid sourceId, string kind, string reason)
    {
        if (IsBackupStep(kind))
            LogService.LogWarning($"event=minecraft.backup.step-rejected; operationId={operationId:D}; sourceId={sourceId:D}; "
                + $"stepKind={kind}; reason={reason}", "KnotLink");
    }

    private JsonObject RespondStep(JsonObject body)
    {
        body.Only("operationId","sessionId","stepId","verb","outcome","continuous","handoffId");
        if (body.Required("verb") == "ack" && _receipts.PriorAck(body.Uuid("operationId"),body) is { } saved)
        {
            if (_work.TryGetValue(body.Uuid("operationId"),out var active)) return active.Read(body.Uuid("sessionId"));
            saved.Remove("step");
            return saved;
        }
        return _work.TryGetValue(body.Uuid("operationId"),out var work) ? work.Respond(body) : throw new InteropError("step_expired");
    }
    private void Hint(string session, string id, long revision)
    {
        var hint = MinecraftWire.Encode(new JsonObject { ["v"] = 3, ["type"] = "changed", ["instanceId"] = _instance,
            ["sessionId"] = session, ["operationId"] = id, ["rev"] = revision },4096);
        _ = SendHintAsync(session,hint);
    }
    private async Task SendHintAsync(string session,string hint)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(_token);
            budget.CancelAfter(TimeSpan.FromSeconds(2));
            var sender = Volatile.Read(ref _sender);
            if (sender is null) return;
            await sender.EmitAsync(AppId,"s." + _instance + "." + session,hint,budget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException or ObjectDisposedException or InvalidOperationException)
        { /* A hint has no delivery guarantee. GET always returns the durable decision. */ }
    }
}
