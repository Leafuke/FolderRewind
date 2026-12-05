using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed record MergeReviewLine(string Path, string Kind);
public sealed partial class MergePageViewModel
{
    public bool ShowCompletion => State.Result?.TargetCommitted == true || State.Session?.State == MergeSessionState.Committed;
    public bool ShowReview => !ShowSetup && !ShowCompletion && Operations?.Review is not null;
    public bool ShowWorkspace => !ShowSetup && !ShowCompletion && !ShowReview && HasSession;
    public bool CanApplyReview => IsIdle && ShowReview && CanGenerate;
    public bool CanShowResult => IsIdle && ShowCompletion;
    public bool HasBranchChanges => Operations?.Review?.BranchChanges.Length > 0;
    public bool HasWorkingChanges => Operations?.Review?.WorkingChanges.Length > 0;
    public string ResultDiagnostic => State.Result?.Diagnostic ?? "";
    public string ProviderDiagnostics => string.Join("\n", Operations?.Review?.Prepared.Sources.SelectMany(s => s.SemanticDiagnostics)
        .Select(d => d.Arguments.TryGetValue("message.default", out var fallback)
            ? I18n.PickBest(d.Arguments.Where(p => p.Key.StartsWith("message.", StringComparison.Ordinal) && p.Key != "message.default")
                .ToDictionary(p => p.Key[8..], p => p.Value), fallback) ?? fallback
            : d.Code + (d.Arguments.Count == 0 ? "" : ": " + string.Join("; ", d.Arguments.Select(p => p.Key + "=" + p.Value)))) ?? []);
    public bool HasProviderDiagnostics => ShowReview && ProviderDiagnostics.Length != 0;
    public string ProtectionText => I18n.GetString(Operations?.Review?.NeedsProtection == true ? "MergeWorkspace_ProtectionRequired" : "MergeWorkspace_ProtectionNotRequired");
    private bool IsSpatialReview => Operations?.Review?.MapDecisions > 0 || (State.Session?.Plan.SemanticProvider is { } binding
        && binding.ProviderId.PluginId.Value == binding.Kind.OwnerId.Value && HasSpatialWorkspace);
    public string ReviewValidation => I18n.GetString(IsSpatialReview ? "MergeWorkspace_Validation.Text" : "MergeReview_FileValidation");
    public string ReviewSummary
    {
        get
        {
            if (Operations?.Review is not { } r) return "";
            var spatial = IsSpatialReview;
            return I18n.Format(spatial ? "MergeReview_Counts" : "MergeReview_FileCounts",
                spatial ? r.MapDecisions : r.MapDecisions + r.OtherDecisions, r.WorkingChanges.Length,
                r.WorkingChanges.Count(c => c.Kind == MergeChangeKind.Deleted), r.WorkingChanges.Count(c => c.Kind == MergeChangeKind.Added),
                r.WorkingChanges.Count(c => c.Kind is MergeChangeKind.Modified or MergeChangeKind.Structure), r.BranchChanges.Length, r.OtherDecisions);
        }
    }
    public IEnumerable<MergeReviewLine> BranchChanges => Operations?.Review?.BranchChanges.Select(c => new MergeReviewLine(c.Path + (c.IsDirectory ? "/" : ""), I18n.GetString("MergeWorkspace_Change_" + c.Kind))) ?? [];
    public bool HasDeletedPaths => Operations?.Review?.WorkingChanges.Any(c => c.Kind == MergeChangeKind.Deleted) == true;
    public IEnumerable<MergeReviewLine> DeletedPaths => Operations?.Review?.WorkingChanges.Where(c => c.Kind == MergeChangeKind.Deleted)
        .Select(c => new MergeReviewLine(c.Path + (c.IsDirectory ? "/" : ""), I18n.GetString(c.ExplicitlyDeleted ? "MergeReview_ChosenDeletion" : "MergeReview_UnconfirmedDeletion"))) ?? [];
    public IEnumerable<MergeReviewLine> WorkingChanges => Operations?.Review?.WorkingChanges.Where(c => c.Kind != MergeChangeKind.Deleted).Select(c => new MergeReviewLine(c.Path + (c.IsDirectory ? "/" : ""), I18n.GetString("MergeWorkspace_Change_" + c.Kind))) ?? [];
    public Task GenerateAsync() => Operations is null ? Task.CompletedTask : ExecuteAsync(Operations.GenerateReviewAsync);
    public Task ApplyReviewAsync() => Operations is null ? Task.CompletedTask : ExecuteAsync(Operations.ApplyReviewedAsync);
    public void EditDecisions() { Operations?.DismissReview(); Notify(); }
    public async Task ShowResultAsync(bool safety)
    {
        if (Navigation is not { } navigation || Operations?.Runtime is not { } runtime || State.Session is not { } session) return;
        CheckpointId? checkpoint = null;
        if (!safety && session.IntendedPackId is { } packId)
        {
            checkpoint = await Task.Run(() =>
            {
                var codec = new HistoryPackCodec();
                var pack = codec.Decode(File.ReadAllBytes(runtime.Repository.Paths.GetPackPath(packId))).Pack;
                return pack.Objects.Select(codec.DeserializeKnown).OfType<BranchUpdate>().Single(u => u.Reason == BranchUpdateReason.Merged).TargetCheckpointId;
            });
        }
        NavigationService.NavigateTo("History", new HistoryReturnContext(navigation.ConfigId, navigation.FolderId,
            session.Plan.Ours.BranchId, "", HistoryPresentationMode.Advanced, FocusCheckpoint: checkpoint, OpenSafetySnapshots: safety));
    }
}
