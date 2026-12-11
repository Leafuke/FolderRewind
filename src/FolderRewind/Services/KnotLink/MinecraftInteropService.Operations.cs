using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.Interop;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService
{
    internal string DomainId => _receipts.DomainId;
    private readonly SemaphoreSlim _jobs = new(16);

    private static JsonObject Initial(string id,string kind,string target)
    {
        var snapshot = new JsonObject { ["operationId"] = id, ["kind"] = kind, ["targetRef"] = target,
            ["rev"] = 1L, ["state"] = "queued" };
        if (kind is "restore" or "checkout")
        {
            snapshot["disk"] = "untouched"; snapshot["reopen"] = "notRequested"; snapshot["recoveryPending"] = false;
        }
        return snapshot;
    }

    private async Task<JsonObject> SubmitAsync(JsonObject body)
    {
        body.Only("operationId","sessionId","bindingId","admissionRef","kind","targetRef","options");
        var id = body.Uuid("operationId");
        var session = body.Uuid("sessionId");
        var kind = body.Required("kind");
        var requestedTarget = body.Required("targetRef");
        var targetRef = kind == "backupAll" ? requestedTarget : NormalizeSourceTargetRef(requestedTarget);
        var options = body["options"] as JsonObject ?? throw new InteropError("invalid_message");
        var intent = (JsonObject)body.DeepClone();
        intent.Remove("admissionRef"); intent.Remove("bindingId");
        var prior = _receipts.Find(id,intent);
        if (prior is not null) return prior;
        if (!_jobs.Wait(0)) return _receipts.Find(id,intent) ?? throw new InteropError("busy");
        bool dispatched = false;
        try
        {
            var explicitTarget = (bool?)options["explicitTarget"] == true;
            Binding? bound = body.ContainsKey("bindingId") || !explicitTarget ? RequireBinding(body) : null;
            if (!explicitTarget && (bound?.Target != targetRef || kind == "backupAll")) throw new InteropError("stale_binding");
            if (bound is not null)
            {
                var current = await MatchAsync(bound.Root).ConfigureAwait(false);
                if (!current.Any(t => Ref(t) == bound.Target && SameRoot(t.PhysicalRoot,bound.Root) && t.IsContainer == bound.Container))
                    throw new InteropError("stale_binding");
            }
            if (kind == "restore" && bound is { } b && (b.Container && b.Target == targetRef || explicitTarget && b.Environment == "dedicated"))
                throw new InteropError("target_unverified");
            var (config,folder) = Resolve(targetRef,kind == "backupAll");
            var copy = config.StorageMode == BackupStorageMode.FolderCopy;
            if (copy && (kind is not ("backup" or "backupAll") || bound?.FolderCopy != true
                || (bool?)options["protect"] == true || options.ContainsKey("mode") || options.ContainsKey("compression")))
                throw new InteropError("unsupported_option");
            var signature = NativeHistoryConfigLease.Signature(config);
            Func<Work,Task> execute;
            // Retain the submitted reference in the receipt. Peers treat that reference as opaque.
            var queued = Initial(id,kind,requestedTarget);
            switch (kind)
            {
                case "backup":
                case "backupAll":
                    var effective = BackupOptions(config,options);
                    bool protect = (bool?)options["protect"] ?? false;
                    if (kind == "backupAll" && options.ContainsKey("protect")) throw new InteropError("unsupported_option");
                    var folders = folder is null ? effective.SourceFolders.ToArray() : [effective.SourceFolders.Single(f => f.Id == folder.Id)];
                    var invocation = BackupInvocationOptions.ForRemote().WithComment((string?)options["comment"] ?? "").WithProtection(protect);
                    execute = async w =>
                    {
                        var r = await BackupService.ExecuteBackupTransactionAsync(effective,folders,invocation,
                            cancellationToken:_token).ConfigureAwait(false);
                        FinishBackup(w,r,protect);
                    };
                    break;
                case "cloudUpload":
                case "cloudHistoryPull":
                    options.Only(kind == "cloudUpload" ? ["backupRef"] : []);
                    var access = CloudAccess(config);
                    if (bound is null || bound.Container || bound.Target != targetRef || !(kind == "cloudUpload" ? access.Upload : access.Pull))
                        throw new InteropError("unsupported_option");
                    var destination = CloudSyncService.FreezeTarget(config);
                    VersionId? upload = kind == "cloudUpload" ? new VersionId(Guid.Parse(options.Uuid("backupRef"))) : null;
                    execute = async w =>
                    {
                        var current = Resolve(targetRef);
                        if (!destination.SameLocation(CloudSyncService.FreezeTarget(current.Config)))
                            throw new InteropError("stale_binding");
                        CloudSyncService.RequireMigrationCloudPermission(current.Config);
                        if (upload is { } version)
                        {
                            var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(current.Config, _token).ConfigureAwait(false);
                            var selected = await runtime.Query.GetVersionAsync(version, _token).ConfigureAwait(false);
                            if (selected is null || selected.SourceId.Value != Guid.Parse(current.Folder!.Id)) throw new InteropError("stale_ref");
                            var jobId = await CloudSyncService.QueueVersionClosureAsync(current.Config, version, _token, destination,
                                registered => w.Update(s => { s["cloudJobId"] = registered; s["backupRef"] = version.Value.ToString("D"); s["phase"] = "uploading"; }))
                                .ConfigureAwait(false);
                            var deadline = Environment.TickCount64 + (long)TimeSpan.FromMinutes(15).TotalMilliseconds;
                            while (Environment.TickCount64 < deadline)
                            {
                                var job = runtime.CloudJobs.Read().Jobs.FirstOrDefault(j => j.JobId == jobId);
                                if (job is null) break;
                                if (CloudResult(job, version.Value.ToString("D")) is { } result) { Finished(w, result); return; }
                                if (job.Phase is CloudJobPhase.NeedsAttention or CloudJobPhase.Paused or CloudJobPhase.RetryableFailure) break;
                                await Task.Delay(TimeSpan.FromSeconds(2), _token).ConfigureAwait(false);
                            }
                            Unresolved(w);
                        }
                        else
                        {
                            var pulled = await CloudSyncService.PullConfigurationHistoryAsync(current.Config, _token, destination).ConfigureAwait(false);
                            var result = new JsonObject { ["outcome"] = pulled.Succeeded ? "succeeded" : "failed",
                                ["unit"] = "packs", ["imported"] = pulled.DownloadedPacks, ["conflicts"] = pulled.DivergentBranches.Length + pulled.BranchNameCollisions.Length };
                            if (!pulled.Succeeded) result["code"] = pulled.Status == FolderRewind.History.Cloud.HistoryMetadataSyncStatus.IntegrityConflict
                                ? "history_conflict" : "operation_failed";
                            Finished(w, result);
                        }
                    };
                    break;
                case "checkout":
                    options.Only("branchId", "updateId", "preview");
                    if (bound is null || bound.Container || bound.Target != targetRef || folder is null)
                        throw new InteropError("target_unverified");
                    var branch = new BranchId(Guid.Parse(options.Uuid("branchId")));
                    var update = new BranchUpdateId(Guid.Parse(options.Uuid("updateId")));
                    queued["branchId"] = branch.Value.ToString("D");
                    queued["updateId"] = update.Value.ToString("D");
                    var preview = options.Required("preview");
                    execute = w => ExecuteCheckoutAsync(w, bound, branch, update, preview);
                    break;
                case "restore":
                    options.Only("explicitTarget","backupRef","mode","preservePlayerData","preservePaths","whitelist","allowCloudDownload");
                    var backupRef = options.Uuid("backupRef");
                    var versionId = new VersionId(Guid.Parse(backupRef));
                    var download = (bool?)options["allowCloudDownload"] == true;
                    var mode = ((string?)options["mode"] ?? "clean") switch
                    {
                        "clean" => BackupService.RestoreMode.Clean, "overwrite" => BackupService.RestoreMode.Overwrite,
                        _ => throw new InteropError("unsupported_option")
                    };
                    var restore = new RestoreRequestOptions { PreservePlayerDataOverride = (bool?)options["preservePlayerData"],
                        RestoreWhitelist = Strings(options,"whitelist"), RestorePreservePaths = RestorePreservePaths.Normalize(Strings(options,"preservePaths")),
                        Mode = mode.ToString().ToLowerInvariant() };
                    if (download)
                    {
                        if (explicitTarget || bound is null || bound.Target != targetRef)
                            throw new InteropError("unsupported_option");
                        var selection = bound;
                        void RecheckBinding()
                        {
                            if (!_bindings.TryGetValue(session, out var current) || current.Id != selection.Id
                                || current.Target != targetRef || !SameRoot(current.Root, selection.Root)
                                || NativeHistoryConfigLease.Signature(Resolve(targetRef).Config) != signature)
                                throw new InteropError("stale_binding");
                        }
                        execute = async w =>
                        {
                            var preparedForRestore = false;
                            try
                            {
                                RecheckBinding();
                                var result = await NativeHistoryApplicationService.RestoreVersionWithCloudAsync(config, folder!,
                                    versionId, mode, _token, signature, restore, target =>
                                    {
                                        RecheckBinding();
                                        w.BeforeWorldExit = () => { RecheckBinding(); return Task.CompletedTask; };
                                        w.Update(s => s["effectiveMode"] = target.EffectiveMode.ToString().ToLowerInvariant());
                                        preparedForRestore = true;
                                    }).ConfigureAwait(false);
                                FinishRestore(w, result, backupRef);
                            }
                            catch (NativeHistoryApplicationService.RestorePreflightException e)
                            {
                                throw new InteropError(e.Code);
                            }
                            catch (OperationCanceledException) when (!preparedForRestore)
                            {
                                Finished(w, new() { ["outcome"] = "cancelled", ["backupRef"] = backupRef });
                            }
                        };
                        break;
                    }
                    var prepared = await NativeHistoryApplicationService.PrepareVersionRestoreAsync(config,folder!,
                        versionId,mode,_token).ConfigureAwait(false);
                    if (prepared.Target is not { } pinned) throw new InteropError("stale_ref");
                    queued["effectiveMode"] = pinned.EffectiveMode.ToString().ToLowerInvariant();
                    execute = async w =>
                    {
                        var r = await NativeHistoryApplicationService.ExecutePreparedRestoreAsync(config,folder!,pinned,_token,restore)
                            .ConfigureAwait(false);
                        FinishRestore(w,r,backupRef);
                    };
                    break;
                case "setImportance":
                    options.Only("explicitTarget","backupRef","important");
                    var version = options.Uuid("backupRef");
                    bool important = options["important"]?.GetValue<bool>() ?? throw new InteropError("invalid_message");
                    execute = async w =>
                    {
                        if (!await NativeHistoryCoreGateway.SetVersionPinAsync(config.Id,new(Guid.Parse(folder!.Id)),new(Guid.Parse(version)),important,_token))
                            throw new InteropError("stale_ref");
                        Finished(w,new() { ["outcome"] = "succeeded", ["backupRef"] = version, ["important"] = important });
                    };
                    break;
                default: throw new InteropError("unsupported_option");
            }
            lock (_admission)
            {
                var reserved = _receipts.Reserve(id,intent,() =>
                {
                    if (_stop.IsCancellationRequested || App.IsShuttingDown) throw new InteropError("busy");
                    if (_window != body.Required("admissionRef") || _windowEnd <= Environment.TickCount64)
                        throw new InteropError("submission_expired");
                    return queued;
                });
                if (!reserved.New) return reserved.Snapshot;
                var work = new Work(this,id,kind,config.Id,targetRef,session,bound?.Target == targetRef ? bound.Id : null, copy);
                _work[id] = work;
                var job = Task.Run(async () =>
                {
                    Active.Value = work;
                    try
                    {
                        if (NativeHistoryConfigLease.Signature(Resolve(targetRef,kind == "backupAll").Config) != signature)
                            throw new InteropError("stale_binding");
                        work.Update(s => { s["state"] = "running"; s["phase"] = "preflight"; });
                        await execute(work).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        if (work.MustKeepGuard || ex is OperationCanceledException || kind == "cloudUpload" && _receipts.Get(id).ContainsKey("cloudJobId"))
                            Unresolved(work);
                        else Finished(work,new() { ["outcome"] = "failed", ["code"] = ex is InteropError ? ex.Message : "operation_failed" });
                        LogService.LogWarning($"Minecraft operation {id} ended ({ex.GetType().Name})","KnotLink");
                    }
                    finally
                    {
                        _work.TryRemove(id,out _);
                        work.Released.TrySetResult();
                        Active.Value = null;
                        _jobs.Release();
                    }
                });
                dispatched = true;
                _workers[id] = job;
                _ = job.ContinueWith(t => { _workers.TryRemove(id,out _); if (t.Exception is not null)
                    LogService.LogWarning($"Minecraft receipt {id} could not be finalized.","KnotLink"); },TaskScheduler.Default);
                LogService.LogInfo($"Minecraft operation {id} accepted ({kind}).","KnotLink");
                return reserved.Snapshot;
            }
        }
        catch (InteropError)
        {
            var existing = _receipts.Find(id,intent);
            if (existing is not null) return existing;
            throw;
        }
        finally { if (!dispatched) _jobs.Release(); }
    }

    private static string[] Strings(JsonObject options,string name) => !options.ContainsKey(name) ? [] :
        options[name] is JsonArray items ? items.Select(x => x?.GetValue<string>() ?? throw new InteropError("invalid_message")).ToArray()
        : throw new InteropError("invalid_message");

    private static BackupConfig BackupOptions(BackupConfig config, JsonObject options)
    {
        options.Only("explicitTarget","mode","comment","protect","compression","blacklist","whitelist","scope");
        var fields = new Dictionary<string,string>();
        var encoded = new Dictionary<string,string>();
        void Scalar(string key,string value) { fields[key]=value; encoded[key]=Uri.EscapeDataString(value); }
        void List(string key,string[] values) { fields[key]=string.Join(',',values); encoded[key]=KnotLinkKeyValueCodec.EncodeList(values); }
        if (options["mode"] is not null) Scalar("backup_mode",options.Required("mode"));
        if (options.ContainsKey("compression"))
        {
            if (options["compression"] is not JsonObject cmp) throw new InteropError("invalid_message");
            cmp.Only("method","level");
            Scalar("compression_method",cmp.Required("method"));
            if (cmp.ContainsKey("level")) Scalar("compression_level",cmp["level"]!.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (options.ContainsKey("whitelist")) List("backup_whitelist",Strings(options,"whitelist"));
        if (options.ContainsKey("blacklist")) List("backup_blacklist",Strings(options,"blacklist"));
        if (options.ContainsKey("scope"))
        {
            if (options["scope"] is not JsonObject scope) throw new InteropError("invalid_message");
            scope.Only("kind","dimensions","areas");
            var selection = scope.Required("kind");
            Scalar("backup_scope",selection switch { "full" => "full", "selectedRegions" => "selected-regions", _ => throw new InteropError("unsupported_option") });
            if (scope.ContainsKey("dimensions")) List("scope_dimensions",Strings(scope,"dimensions"));
            if (scope.ContainsKey("areas"))
            {
                if (scope["areas"] is not JsonArray areas) throw new InteropError("invalid_message");
                Scalar("scope_areas",string.Join('\n',areas.Select(area => area is JsonArray { Count:4 } rect
                    ? string.Join(',',rect.Select(n => n!.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    : throw new InteropError("invalid_message"))));
            }
        }
        var request = new KnotLinkCommandRequest("BACKUP","",fields,encoded);
        return KnotLinkService.TryCreateBackupOperationConfig(request,config,out var effective,out _) ? effective
            : throw new InteropError("unsupported_option");
    }

    private static void Finished(Work w, JsonObject result)
    {
        w.Update(s => { s["state"] = "finished"; s["result"] = result; s.Remove("phase"); });
        LogService.LogInfo($"Minecraft operation {w.Id} completed ({result.Required("outcome")}).","KnotLink");
    }
    private static void Unresolved(Work w) =>
        w.Update(s => { s["state"] = "unresolved"; s["phase"] = "recovering";
            if (w.Kind is "restore" or "checkout") { s["recoveryPending"] = true; s["reopen"] = "blocked"; } });

    private static void FinishBackup(Work w,BackupService.BackupTransactionExecutionResult result,bool protect)
    {
        if (result.HistoryRecoveryRequired) { Unresolved(w); return; }
        var success = result.Outcome is OperationOutcome.Success or OperationOutcome.NoChanges or OperationOutcome.SuccessWithWarnings;
        var r = new JsonObject { ["outcome"] = success ? "succeeded" : result.Outcome == OperationOutcome.Canceled ? "cancelled" : "failed" };
        if (!success && result.Outcome != OperationOutcome.Canceled)
            r["code"] = result.SourceOutcomes.Select(s => s.CopyFailureCode).FirstOrDefault(s => s is not null) ?? "operation_failed";
        if (result.CopyRunId is not null)
        {
            r["updatedFiles"] = result.ToOperationResult().UpdatedCopyFiles;
            if (result.CopyVerification) r["verified"] = success;
        }
        if (w.Kind == "backupAll")
        {
            var sources = result.SourceOutcomes;
            r["counts"] = new JsonObject { ["created"] = sources.Count(s => s.CreatedNewArchive), ["unchanged"] = sources.Count(s => s.Status == BackupSourceExecutionStatus.Reused),
                ["failed"] = sources.Count(s => s.OperationOutcome is OperationOutcome.Failed or OperationOutcome.Blocked),
                ["cancelled"] = sources.Count(s => s.OperationOutcome == OperationOutcome.Canceled) };
            if (result.CopyRunId is not null) r["counts"]!["updated"] = sources.Count(s => s.Status == BackupSourceExecutionStatus.Copied);
            if (result.CopyRunId is not null)
            {
                r["failureCodes"] = new JsonObject(sources.Where(s => s.CopyFailureCode is not null)
                    .Select(s => new KeyValuePair<string, JsonNode?>(w.ConfigId + "/" + s.FolderId, JsonValue.Create(s.CopyFailureCode))));
            }
            r["failures"] = MinecraftWire.Array(sources.Where(s => s.OperationOutcome is OperationOutcome.Failed or OperationOutcome.Blocked)
                .Select(s => w.ConfigId + "/" + s.FolderId));
        }
        else if (success)
        {
            var refId = result.CommittedBatch?.Run.SourceResults.SingleOrDefault()?.VersionId;
            if ((protect || result.CreatedNewArchive) && refId is null) { Unresolved(w); return; }
            r["effect"] = result.ToOperationResult().CopyChanged ? "copied" : result.CreatedNewArchive ? "created" : protect ? "reused" : "unchanged";
            if (refId is not null) r["backupRef"] = refId.Value.Value.ToString("D");
            if (protect) r["important"] = true;
        }
        var warnings = result.SourceOutcomes.SelectMany(s => s.WarningCodes).Concat(result.CompletionDiagnostics.Select(d => d.Code)).Distinct().ToArray();
        if (warnings.Length != 0) w.Update(s => s["warningCodes"] = MinecraftWire.Array(warnings));
        Finished(w,r);
    }

    private static void FinishRestore(Work w,HistoryRestoreResult result,string backupRef)
    {
        w.MutationObserved(result);
        if (w.MustKeepGuard) { Unresolved(w); return; }
        var r = new JsonObject { ["outcome"] = result.Succeeded ? "succeeded" : "failed", ["backupRef"] = backupRef };
        if (!result.Succeeded) r["code"] = "operation_failed";
        Finished(w,r);
    }

    internal static LocalOperation? EnterLocal(string kind, string configId, IReadOnlyList<ManagedFolder> folders,
        string? operationId = null, bool copy = false, bool diagnoseBackup = false, bool allowUncoordinatedCopy = false)
    {
        if (folders.Count == 0) return null;
        var host = Current;
        if (host is null)
        {
            LogRegistration("interop_unavailable");
            return null;
        }
        if (Active.Value is { } active)
        {
            LogRegistration("reused", active.Id);
            return null;
        }
        var targets = folders.Select(f => SourceTargetRef(configId, Guid.Parse(f.Id))).ToHashSet(StringComparer.Ordinal);
        var peers = host._bindings.Values.Where(b => targets.Contains(b.Target)).ToArray();
        if (peers.Length == 0)
        {
            LogRegistration("no_binding", candidateCount: 0);
            return null;
        }
        var id = operationId ?? Guid.NewGuid().ToString("D");
        var target = folders.Count == 1 ? targets.Single() : configId;
        var work = new Work(host,id,kind,configId,target,copy ? null : peers[0].Session, folderCopy: copy,
            allowUncoordinatedCopy: allowUncoordinatedCopy);
        host._receipts.Reserve(id,new JsonObject { ["origin"] = "host", ["targetRef"] = target },() => Initial(id,kind,target));
        host._work[id] = work;
        Active.Value = work;
        work.Update(s => s["state"] = "running");
        LogRegistration("registered", id, peers.Length);
        return new(host,work);

        void LogRegistration(string outcome, string? receiptId = null, int? candidateCount = null)
        {
            if (!diagnoseBackup) return;
            var message = $"event=minecraft.backup.registration; outcome={outcome}";
            if (receiptId is not null) message += $"; operationId={receiptId}";
            if (candidateCount is int count) message += $"; bindingCandidates={count}";
            LogService.LogInfo(message, "KnotLink");
        }
    }

    internal sealed class LocalOperation(MinecraftInteropService host, Work work) : IDisposable
    {
        private bool _finished;
        internal void FinishBackup(BackupService.BackupTransactionExecutionResult r, bool protect)
        { MinecraftInteropService.FinishBackup(work,r,protect); _finished = true; }
        internal void FinishRestore(HistoryRestoreResult r, string backupRef = "")
        { MinecraftInteropService.FinishRestore(work,r,backupRef); _finished = true; }
        public void Dispose()
        {
            try { if (!_finished) Unresolved(work); }
            finally { host._work.TryRemove(work.Id,out _); work.Released.TrySetResult(); Active.Value = null; }
        }
    }
}
