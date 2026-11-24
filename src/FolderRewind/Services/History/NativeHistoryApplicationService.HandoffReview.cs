using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record HandoffVersionChanges(int Added, int Changed, int Removed);

internal static partial class NativeHistoryApplicationService
{
    internal static async Task<HandoffVersionChanges?> CompareHandoffVersionsAsync(BackupConfig config, PreparedHandoff prepared,
        CancellationToken token)
    {
        var review = prepared.Review;
        RequireHandoffConfig(config, review.ConfigSignature, review.Target);
        var receipt = review.Candidate.Receipt;
        var baseline = review.Workspace?.GetSourceState(receipt.SourceId);
        if (baseline?.Relation != WorkspaceBaselineRelation.Exact || baseline.BaseVersionId is not { } prior) return null;
        if (prior == receipt.VersionId) return new(0, 0, 0);

        var runtime = prepared.Runtime;
        var before = await runtime.Query.GetVersionAsync(prior, token).ConfigureAwait(false);
        var after = await runtime.Query.GetVersionAsync(receipt.VersionId, token).ConfigureAwait(false);
        if (before is null || after is null || before.EffectiveSourceBoundaryFingerprint != after.EffectiveSourceBoundaryFingerprint) return null;
        var restore = CreateRestoreService(config, runtime, confirmedRepresentation: (receipt.VersionId, receipt.RepresentationId));
        async Task<MergeTreeManifest> ReadVersionAsync(SourceVersion version)
        {
            var source = await restore.PrepareSourceAsync(version, review.Binding, MaterializationFidelity.Exact,
                HistoryRestoreApplyMode.Clean, token).ConfigureAwait(false);
            try { return await MergeTreeManifest.ReadAsync(source.StagingDirectory, _ => true, token).ConfigureAwait(false); }
            finally { HistoryRestoreTransactionJournalStore.CleanupStaging([source.StagingDirectory]); }
        }
        try
        {
            var changes = MergeReviewSnapshot.Compare(await ReadVersionAsync(before).ConfigureAwait(false),
                await ReadVersionAsync(after).ConfigureAwait(false));
            return new(changes.Count(change => change.Kind == MergeChangeKind.Added),
                changes.Count(change => change.Kind is MergeChangeKind.Modified or MergeChangeKind.Structure),
                changes.Count(change => change.Kind == MergeChangeKind.Deleted));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        { return null; }
    }
}
