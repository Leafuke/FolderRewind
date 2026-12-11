using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.Interop;
using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace FolderRewind.Services.KnotLink;

internal sealed partial class MinecraftInteropService
{
    private sealed record BranchContext(BackupConfig Config, ManagedFolder Folder, SourceId Source,
        HistoryRuntime History, HistoryWorkspace Workspace, string Stamp, string Signature);

    private async Task<BranchContext> ReadBranchContextAsync(Binding binding)
    {
        if (!_bindings.TryGetValue(binding.Session, out var live) || live != binding)
            throw new InteropError("stale_binding");
        if (binding.Container) throw new InteropError("target_unverified");
        var (config, folder) = Resolve(binding.Target);
        if (folder is null || config.StorageMode != BackupStorageMode.VersionHistory)
            throw new InteropError("unsupported_option");
        var matches = await MatchAsync(binding.Root).ConfigureAwait(false);
        if (!matches.Any(m => Ref(m) == binding.Target && !m.IsContainer && SameRoot(m.PhysicalRoot, binding.Root)))
            throw new InteropError("stale_binding");
        var signature = NativeHistoryConfigLease.Signature(config);
        HistoryRuntime history;
        try { history = await NativeHistoryCoreGateway.EnsureReadableAsync(config, _token).ConfigureAwait(false); }
        catch (System.IO.FileNotFoundException) { throw new InteropError("branch_workspace_unavailable"); }
        catch (System.IO.DirectoryNotFoundException) { throw new InteropError("branch_workspace_unavailable"); }
        await history.EnsureIndexCurrentAsync(_token).ConfigureAwait(false);
        var workspace = (await history.WorkspaceStore.LoadAsync(_token).ConfigureAwait(false)).Value
            ?? throw new InteropError("branch_workspace_unavailable");
        var stamp = new JsonArray(binding.Session, binding.Id, binding.Target, signature, workspace.StateRevision);
        return new(config, folder, new(Guid.Parse(folder.Id)), history, workspace,
            Convert.ToHexString(SHA256.HashData(MinecraftWire.Utf8.GetBytes(stamp.ToJsonString()))), signature);
    }

    private async Task<JsonObject> BranchBackupsAsync(JsonObject body)
    {
        body.Only("view", "sessionId", "bindingId", "targetRef", "branchId", "cursor", "limit");
        var bound = RequireBinding(body);
        if (NormalizeSourceTargetRef(body.Required("targetRef")) != bound.Target) throw new InteropError("stale_binding");
        var ctx = await ReadBranchContextAsync(bound).ConfigureAwait(false);
        var active = ctx.Workspace.GetSourceState(ctx.Source).ActiveBranchId;
        var selected = body.ContainsKey("branchId") ? new BranchId(Guid.Parse(body.Uuid("branchId"))) : active;
        var branches = (await ctx.History.Query.GetBranchesAsync(_token).ConfigureAwait(false)).Branches
            .Where(b => !b.IsDeleted && b.Tips.Any(t => t.SourceId == ctx.Source)).ToArray();
        var branch = branches.SingleOrDefault(b => b.BranchId == selected);
        if (selected is not null && branch is null) throw new InteropError("stale_branch");
        var header = new JsonObject { ["activeBranch"] = active?.Value.ToString("D"),
            ["activeName"] = branches.SingleOrDefault(b => b.BranchId == active)?.Tips[0].Name,
            ["branchId"] = selected?.Value.ToString("D"), ["name"] = branch?.Tips[0].Name,
            ["divergent"] = branch?.IsMultiTip ?? false, ["project"] = ctx.Config.Name };
        var rows = new List<JsonObject> { header };
        if (branch is not null)
        {
            var checkpoints = await ctx.History.Index.ReadSourceFactsAsync<SourceCheckpoint>(ctx.Source, _token).ConfigureAwait(false);
            var reachable = HistoryCheckpointGraph.ReachableCheckpoints(checkpoints, ctx.Source,
                branch.Tips.Where(t => !t.IsDeleted && t.TargetCheckpointId.HasValue).Select(t => t.TargetCheckpointId!.Value));
            var versions = await new HistoryPresentationQueryService(ctx.History).QuerySourceCatalogAsync(ctx.Source, _token).ConfigureAwait(false);
            var allowCloudRestore = NativeHistoryApplicationService.CanDownloadBeforeRestore(ctx.Config);
            rows.AddRange(versions.Where(v => v.CheckpointId is { } checkpoint && reachable.Contains(checkpoint))
                .OrderByDescending(v => v.CreatedAtUtc).ThenBy(v => v.CheckpointId!.Value.Value)
                .DistinctBy(v => v.VersionId).OrderBy(v => v.VersionId.Value)
                .Select(version => MinecraftBackupCatalog.CreateEntry(version, allowCloudRestore)));
        }
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(MinecraftWire.Utf8.GetBytes(ctx.Stamp));
        if (branch is not null)
            foreach (var tip in branch.Tips) digest.AppendData(tip.UpdateId.Value.ToByteArray());
        foreach (var row in rows) digest.AppendData(MinecraftWire.Utf8.GetBytes(row.ToJsonString()));
        header["revision"] = Convert.ToHexString(digest.GetHashAndReset());
        return Page(body, rows);
    }

    private async Task<JsonObject> BranchCatalogAsync(JsonObject body, bool preview)
    {
        body.Only("view","sessionId","bindingId","targetRef","branchId","updateId","cursor","limit","browseOnly");
        bool browseOnly = !preview && (bool?)body["browseOnly"] == true;
        var binding = RequireBinding(body);
        if (NormalizeSourceTargetRef(body.Required("targetRef")) != binding.Target) throw new InteropError("stale_binding");
        var context = await ReadBranchContextAsync(binding).ConfigureAwait(false);
        var branches = (await context.History.Query.GetBranchesAsync(_token).ConfigureAwait(false)).Branches
            .Where(b => !b.IsDeleted && b.Tips.Any(t => t.SourceId == context.Source))
            .OrderBy(b => b.Tips[0].Name, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.BranchId.Value).ToArray();
        var active = context.Workspace.GetSourceState(context.Source);
        var summary = new JsonObject { ["project"] = context.Config.Name, ["source"] = context.Folder.DisplayName,
            ["activeBranch"] = active.ActiveBranchId?.Value.ToString("D"), ["activeUpdate"] = active.ActiveBranchUpdateId?.Value.ToString("D"),
            ["activeName"] = branches.FirstOrDefault(b => b.BranchId == active.ActiveBranchId)?.Tips[0].Name };
        var rows = new List<JsonObject> { summary };
        BranchId? requested = preview ? new BranchId(Guid.Parse(body.Uuid("branchId"))) : null;
        foreach (var branch in branches)
        {
            if (requested is not null && branch.BranchId != requested) continue;
            var tip = branch.Tips[0];
            var row = new JsonObject { ["branchId"] = branch.BranchId.Value.ToString("D"), ["name"] = tip.Name,
                ["state"] = branch.IsMultiTip ? "multiple_tips" : tip.TargetCheckpointId is null ? "empty_branch" : "available" };
            if (!branch.IsMultiTip && tip.TargetCheckpointId is not null)
            {
                row["updateId"] = tip.UpdateId.Value.ToString("D");
                row["checkpointId"] = tip.TargetCheckpointId?.Value.ToString("D");
                if (preview && body.Uuid("updateId") != tip.UpdateId.Value.ToString("D")) throw new InteropError("stale_branch");
            }
            else if (preview) throw new InteropError("stale_branch");
            rows.Add(row);
        }
        if (preview && rows.Count != 2) throw new InteropError("stale_branch");
        var page = Page(body, rows);
        if (browseOnly) return page;
        HistoryRestoreSourceBinding? sourceBinding = null;
        foreach (var row in page["items"]!.AsArray().OfType<JsonObject>())
        {
            if (row["updateId"] is null) continue;
            var update = new BranchUpdateId(Guid.Parse(row.Required("updateId")));
            var branch = new BranchId(Guid.Parse(row.Required("branchId")));
            if (active.ActiveBranchUpdateId == update && active.ActiveBranchId == branch)
                row["state"] = "already_current";
            else
            {
                sourceBinding ??= await NativeHistoryApplicationService.BindingAsync(context.Config, context.Folder, _token).ConfigureAwait(false);
                var plan = await NativeHistoryApplicationService.PlanCheckoutAsync(context.Config, context.History, context.Workspace,
                    [sourceBinding], update, AssessmentDepth.Fast, _token).ConfigureAwait(false);
                row["state"] = BranchReadiness(plan.Readiness);
                row["versionId"] = plan.Checkpoint?.VersionId.Value.ToString("D");
                if (preview && (plan.CanExecute || plan.Readiness == HistoryCheckoutReadiness.PreparationRequired))
                    await CheckDepartureAsync(context).ConfigureAwait(false);
            }
            if (preview) row["preview"] = PreviewStamp(context, branch, update);
        }
        return page;
    }

    private static string PreviewStamp(BranchContext context, BranchId branch, BranchUpdateId update) =>
        Convert.ToHexString(SHA256.HashData(MinecraftWire.Utf8.GetBytes($"{context.Stamp}/{branch}/{update}")));

    private static string BranchReadiness(HistoryCheckoutReadiness state) => state switch
    {
        HistoryCheckoutReadiness.Ready or HistoryCheckoutReadiness.ProtectionRequired => "ready",
        HistoryCheckoutReadiness.PreparationRequired => "prepare_required",
        HistoryCheckoutReadiness.WorkingStatePreservationRequired => "working_state_conflict",
        HistoryCheckoutReadiness.BranchReconciliationRequired or HistoryCheckoutReadiness.StalePlan => "stale_branch",
        HistoryCheckoutReadiness.CoordinatorUnavailable => "plugin_unavailable",
        HistoryCheckoutReadiness.ConfigurationMappingRequired or HistoryCheckoutReadiness.ConfigurationBoundaryChangeRequired => "branch_mapping_required",
        _ => "branch_unavailable"
    };

    private async Task CheckDepartureAsync(BranchContext context)
    {
        var active = context.Workspace.GetSourceState(context.Source);
        if (active.ActiveBranchId is { } branch && active.ActiveBranchUpdateId is { } update)
        {
            var tips = await context.History.Query.GetBranchTipsAsync(branch, _token).ConfigureAwait(false);
            if (tips.Count == 1 && tips[0].SourceId == context.Source && !tips[0].IsDeleted && tips[0].TargetCheckpointId is not null && tips[0].UpdateId == update) return;
        }
        var comparison = await NativeHistoryApplicationService.CompareWorkingStateAsync(context.Config, context.Source, _token).ConfigureAwait(false);
        if (!comparison.IsEqual) throw new InteropError("working_state_conflict");
    }

    private async Task ExecuteCheckoutAsync(Work work, Binding binding, BranchId branch, BranchUpdateId update, string preview)
    {
        async Task<BranchContext> Validate()
        {
            var ctx = await ReadBranchContextAsync(binding).ConfigureAwait(false);
            if (preview != PreviewStamp(ctx, branch, update)) throw new InteropError("stale_branch");
            var tips = await ctx.History.Query.GetBranchTipsAsync(branch, _token).ConfigureAwait(false);
            if (tips.Count != 1 || tips[0].SourceId != ctx.Source || tips[0].IsDeleted ||
                tips[0].UpdateId != update || tips[0].TargetCheckpointId is null) throw new InteropError("stale_branch");
            return ctx;
        }

        var context = await Validate().ConfigureAwait(false);
        var active = context.Workspace.GetSourceState(context.Source);
        var result = new JsonObject { ["outcome"] = "succeeded", ["branchId"] = branch.Value.ToString("D"), ["updateId"] = update.Value.ToString("D") };
        if (active.ActiveBranchId == branch && active.ActiveBranchUpdateId == update)
        {
            result["effect"] = "already_current";
            Finished(work, result);
            return;
        }
        var plan = await NativeHistoryApplicationService.PrepareCheckoutAsync(context.Config, update, _token).ConfigureAwait(false);
        if (!plan.CanExecute) throw new InteropError(BranchReadiness(plan.Readiness));
        context = await Validate().ConfigureAwait(false);
        await CheckDepartureAsync(context).ConfigureAwait(false);
        string? exitError = null;
        work.BeforeWorldExit = async () =>
        {
            try
            {
                var current = await Validate().ConfigureAwait(false);
                await CheckDepartureAsync(current).ConfigureAwait(false);
            }
            catch (InteropError e) { exitError = e.Message; throw; }
        };
        var switched = await NativeHistoryApplicationService.CheckoutAsync(context.Config, update, _token,
            context.Workspace.StateRevision, context.Signature, () => work.CheckoutReleased).ConfigureAwait(false);
        work.MutationObserved(switched);
        if (work.MustKeepGuard) { Unresolved(work); return; }
        if (switched.Succeeded) result["effect"] = "switched";
        else
        {
            result["outcome"] = "failed";
            result["code"] = exitError ?? (switched.Diagnostic is "working_state_conflict" or "stale_branch" or "stale_binding" ? switched.Diagnostic
                : switched.CheckoutPlan is { CanExecute: false } failed ? BranchReadiness(failed.Readiness) : "operation_failed");
        }
        Finished(work, result);
    }
}
