using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Application;

internal sealed record HistoryWorkingStatePreservationPlan(
    HistoryWorkspace Workspace,
    SourceId SourceId,
    BranchUpdate Anchor,
    ImmutableArray<BranchUpdateId> ObservedTips,
    string BoundaryFingerprint,
    WorkspaceSourceDirectory Directory)
{
    internal WorkspaceSourceBaseline Baseline => Workspace.GetSourceState(SourceId);
}

internal sealed record HistoryWorkingStatePreservation(
    HistoryWorkingStatePreservationPlan Plan,
    HistoryBranchCreationIntent Branch,
    Func<CancellationToken, ValueTask>? RevalidateStoppedSource);
