using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Application;

public sealed partial class HistoryRestoreService
{
    internal HistoryRestorePreparationSession? CreatePreparationSession(IReadOnlyList<HistoryRestoreSourceBinding> bindings, HistoryWorkspace expected)
    {
        var session = UseTargetVolumeWorkspaces && bindings.Count > 0
            ? new HistoryRestorePreparationSession(_history, _journals, expected, bindings, ProtectedRestoreRoots, RestoreConfigurationSignature) : null;
        if (session is not null) ReportRestorePhase("preparing", session.Journal.TransactionId);
        return session;
    }

    private void ReportRestorePhase(string phase, HistoryTransactionId transaction)
    {
        Services.HistoryOperationDiagnostics.Current?.Observe("transaction", transaction.ToString());
        Services.HistoryOperationDiagnostics.Current?.Observe("stage", phase);
        try { _history.DiagnosticSink?.Invoke($"event=restore.{phase}; transaction={transaction}", "Restore"); }
        catch { /* Journals, never the diagnostic sink, determine transaction correctness. */ }
    }
    internal HistoryRestorePreparationSession? TryCreatePreparationSession(IReadOnlyList<HistoryRestoreSourceBinding> bindings,
        HistoryWorkspace expected, out string? diagnostic)
    {
        diagnostic = null;
        try { return CreatePreparationSession(bindings, expected); }
        catch (Exception error) { diagnostic = error.Message; return null; }
    }

    private static HistoryRestoreResult BlockedAfterPreparation(Exception error, HistoryRestorePreparationSession? session)
    {
        session?.Abort();
        return Blocked(session?.Diagnostic is { } cleanup ? error.Message + "; " + cleanup : error.Message);
    }

    private async Task<HistoryRestoreResult> ExecuteTargetVolumeMutationAsync(HistoryRestorePreparationSession session,
        IReadOnlyList<PreparedRestoreSource> prepared, HistoryWorkspace expected, HistoryWorkspace desired, CancellationToken token,
        HistoryRestoreTargetAdmission? admission)
    {
        var applied = prepared.Select(p => p.Binding.SourceId).ToArray();
        HistoryRestoreTransactionJournal? journal = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var plan = HistoryRestoreMutationPlanner.Build(session, prepared, AllowDirectorySwap && !HoldCurrentReadProtection,
                HoldCurrentReadProtection, UnchangedTargetSources, PublishNewSourceDirectory);
            var directories = session.Journal.Workspaces.ToDictionary(item => item.Location.SourceId,
                item => item.Location);
            var publishedRoots = plan.Actions.Where(action => directories.TryGetValue(action.Source, out var location)
                && StringComparer.OrdinalIgnoreCase.Equals(action.To, location.Target))
                .ToDictionary(action => action.Source, action => action.Identity);
            desired = new HistoryWorkspace(desired.ConfigId, desired.StateRevision, desired.SourceBaselines.Select(state =>
            {
                if (!directories.TryGetValue(state.SourceId, out var location)) return state;
                var root = publishedRoots.GetValueOrDefault(state.SourceId) ?? location.TargetIdentity;
                return state with { ExactDirectory = state.Relation == WorkspaceBaselineRelation.Exact && root is { Directory: true }
                    ? WorkspaceSourceDirectory.FromIdentity(location.LogicalTarget ?? location.Target, location.Target, root) : null };
            }));
            var newTreeDigest = PublishNewSourceDirectory
                ? (await Merge.MergeTreeManifest.ReadAsync(prepared.Single().StagingDirectory, _ => true, token).ConfigureAwait(false)).Digest : null;
            ValidateCurrentInputs?.Invoke();
            if (BeforeDestinationMutation is { } recheck) await recheck(token).ConfigureAwait(false);
            journal = session.Freeze(plan, expected, desired, StoppedSource, newTreeDigest, admission?.Evidence);
            admission?.Starting(journal.TransactionId);
            ReportRestorePhase("mutation-started", journal.TransactionId);
            var locations = new RestorePlanLocations(plan);
            using (HistoryRestoreFileSystemPlanStore.Execute(plan,
                Path.Combine(_journals.TransactionDirectory(journal.TransactionId), "restore-progress.bin"), token, locations))
            {
                HistoryRestoreFileSystemPlanStore.ValidatePublished(plan, locations);
                journal = journal with { Phase = HistoryRestoreTransactionPhase.WorkspaceApplying }; session.SetJournal(journal);
                HistoryRestoreFileSystemPlanStore.Reach("before-workspace");
                await _journals.CompleteLocalStateAsync(journal, token).ConfigureAwait(false);
                HistoryRestoreFileSystemPlanStore.Reach("after-workspace");
                HistoryRestoreFileSystemPlanStore.ValidatePublished(plan, locations);
                _journals.CompleteWithDeferredCleanup(journal, committed: true);
            }
            session.Finish();
            await _history.EnsureIndexCurrentAsync(CancellationToken.None).ConfigureAwait(false);
            await _history.RefreshLocalStateHealthAsync(CancellationToken.None).ConfigureAwait(false);
            _history.ChangeFeed.Publish(_history.ConfigId, HistoryChangeKind.LocalStateChanged);
            ReportRestorePhase("committed", journal.TransactionId);
            return new(HistoryRestoreStatus.Committed, "", true, applied);
        }
        catch (Exception error)
        {
            if (journal is null)
            {
                session.Abort(); return new(HistoryRestoreStatus.BlockedBeforeMutation,
                    session.Diagnostic is null ? error.Message : error.Message + "; " + session.Diagnostic, false, []);
            }
            bool committed = false;
            try
            {
                var actual = (await _history.WorkspaceStore.LoadAsync(CancellationToken.None).ConfigureAwait(false)).Value;
                committed = actual is not null && HistoryRestoreTransactionJournalStore.WorkspaceEquals(actual, desired);
                await _journals.RecoverIncompleteAsync(CancellationToken.None, AcquireStoppedReplay, admission).ConfigureAwait(false); session.Finish();
                if (PublishNewSourceDirectory)
                    committed = (await _history.WorkspaceStore.LoadAsync(CancellationToken.None).ConfigureAwait(false)).Value is { } final
                        && HistoryRestoreTransactionJournalStore.WorkspaceEquals(final, desired);
                return new(committed ? HistoryRestoreStatus.CommittedWithPostActionWarning : HistoryRestoreStatus.MutationFailedRolledBack,
                    error.Message, committed, committed ? applied : []);
            }
            catch (Exception recovery)
            {
                session.Finish(); return new(committed ? HistoryRestoreStatus.CommittedRecoveryRequired : HistoryRestoreStatus.MutationFailedRecoveryRequired,
                    error.Message + "; recovery required: " + recovery.Message, committed, committed ? applied : []);
            }
        }
    }
}
