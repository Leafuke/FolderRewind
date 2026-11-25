using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Interop;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService
{
    private void QueueReconciliation()
    {
        lock (_admission)
        {
            if (_token.IsCancellationRequested || !_recovery.IsCompleted || Environment.TickCount64 < _nextRecovery) return;
            _nextRecovery = Environment.TickCount64 + 60000;
            _recovery = Task.Run(ReconcileBackupsAsync);
        }
    }
    // Query initialized history indexes only. Observing a receipt must not initialize
    // a repository or start transaction recovery against a possibly reopened world.
    private async Task ReconcileBackupsAsync()
    {
        foreach (var (id, intent, snapshot) in _receipts.UnresolvedBackups())
        {
            if (_work.ContainsKey(id) || intent["options"] is not JsonObject options || (bool?)options["protect"] == true) continue;
            try
            {
                var configId = snapshot.Required("targetRef").Split('/')[0];
                if (!NativeHistoryCoreGateway.TryGetRuntime(new(configId),out var runtime) || runtime is null) continue;
                var run = await runtime.Query.GetRunAsync(new RunId(Guid.Parse(id)),_token).ConfigureAwait(false);
                if (run is null) continue;
                var sources = run.SourceResults;
                var r = new JsonObject { ["outcome"] = run.Outcome is BackupRunOutcome.Completed or BackupRunOutcome.NoChange ? "succeeded" : "failed" };
                if ((string?)r["outcome"] == "failed") r["code"] = "operation_failed";
                if (snapshot.Required("kind") == "backupAll")
                    r["counts"] = new JsonObject { ["created"] = sources.Count(s => s.Outcome == BackupRunSourceOutcome.Captured),
                        ["unchanged"] = sources.Count(s => s.Outcome == BackupRunSourceOutcome.Reused),
                        ["failed"] = sources.Count(s => s.Outcome is BackupRunSourceOutcome.Failed or BackupRunSourceOutcome.Unavailable),
                        ["cancelled"] = 0 };
                else
                {
                    if (sources.Length != 1 || configId + "/" + sources[0].SourceId.Value.ToString("D") != snapshot.Required("targetRef")) continue;
                    var src = sources[0];
                    if ((string?)r["outcome"] == "succeeded")
                    {
                        if (src.Outcome == BackupRunSourceOutcome.Captured && src.VersionId is null) continue;
                        r["effect"] = src.Outcome == BackupRunSourceOutcome.Captured ? "created" : "unchanged";
                        if (src.VersionId is { } v) r["backupRef"] = v.Value.ToString("D");
                    }
                }
                _receipts.Change(id, s =>
                {
                    s["state"] = "finished"; s["result"] = r; s.Remove("phase");
                    s["warningCodes"] = MinecraftWire.Array(run.Diagnostics.Select(d => d.Code).Distinct());
                });
            }
            catch (Exception ex) when (!_token.IsCancellationRequested)
            { LogService.LogWarning($"Minecraft receipt {id} remains unresolved ({ex.GetType().Name}).","KnotLink"); }
        }
    }
}
