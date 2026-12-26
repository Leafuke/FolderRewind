using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Merge;

public sealed class SemanticMergeEngine(MergeSessionStore store, SemanticMergeBinding binding, ISemanticMergeResolver resolver)
{
    public SemanticMergeBinding Binding { get; } = binding;
    public MergeProviderDescriptor Descriptor => Binding.Descriptor;
    internal ValueTask<SemanticMergeInvocation> AcquireAsync(CancellationToken token) => resolver.AcquireAsync(Binding, token);

    internal async Task<MergeFileProposal> AnalyzeAsync(MergeSession session, HistoryMergeSourcePlan source,
        MergeTreeManifest b, MergeTreeManifest o, MergeTreeManifest t, IHistoryMergeProvider generic, CancellationToken token,
        MergePreparationReporter? progress = null)
    {
        RequireBinding(session);
        using var invocation = await resolver.AcquireAsync(Binding, token).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, invocation.Context.PluginLifetime);
        token = lifetime.Token;
        using var views = new InputViews(store.SessionDirectory(session.Id), source, b, o, t, token);
        var request = Request(session, source, b, o, t, views, progress);
        var include = FileSystemHistoryRestoreMutationBackend.CreateBoundaryMatcher(new(source.SourceId,
            store.SessionDirectory(session.Id), source.Ours!.EffectiveSourceBoundary) { LogicalDirectory = source.Ours.SourceDescriptorSnapshot.PathHint });
        using var writer = new SemanticMergePlanWriter(store, session, source.SourceId, b, o, t, include, token);
        var diagnostics = RequireSuccess(await Task.Run(async () => await invocation.Provider.AnalyzeAsync(request, writer,
            invocation.Context with { OperationCancellation = token }).ConfigureAwait(false), token).ConfigureAwait(false));
        progress?.Report(MergePreparationStage.OrganizingResults);
        var owned = await writer.CompleteAsync().ConfigureAwait(false);
        MergeTreeManifest Unclaimed(MergeTreeManifest tree) => MergeTreeManifest.Create(tree.Files.Where(p => !owned.Contains(p.Key)), tree.Directories);
        var remainingBase = Unclaimed(b); var remainingOurs = Unclaimed(o); var remainingTheirs = Unclaimed(t);
        var proposal = generic.Analyze(source.SourceId, remainingBase, remainingOurs, remainingTheirs);
        HistoryMergeService.ValidateProposal(source.SourceId, remainingBase, remainingOurs, remainingTheirs, proposal);
        var conflicts = proposal.Conflicts.ToBuilder();
        var conflictedPaths = proposal.Conflicts.SelectMany(c => c.Subject.Paths).ToHashSet(StringComparer.Ordinal);
        foreach (var path in remainingOurs.Paths.Concat(proposal.Automatic.Paths).Distinct(StringComparer.Ordinal))
        {
            if (conflictedPaths.Contains(path) || remainingOurs.Files.GetValueOrDefault(path)?.Digest == proposal.Automatic.Files.GetValueOrDefault(path)?.Digest
                && remainingOurs.Directories.Contains(path) == proposal.Automatic.Directories.Contains(path)) continue;
            ImmutableSortedDictionary<string, MergeFileValue> Side(MergeTreeManifest tree)
                => tree.Files.TryGetValue(path, out var file) ? ImmutableSortedDictionary<string, MergeFileValue>.Empty.Add(path, file) : ImmutableSortedDictionary<string, MergeFileValue>.Empty;
            var id = "host-automatic:" + source.SourceId + ":" + path;
            conflicts.Add(new(id, new(source.SourceId, [path]), MergeConflictKind.ModifyModify, id, Side(remainingBase), Side(remainingOurs), Side(proposal.Automatic))
            {
                AutomaticDisplayOnly = true,
                BaseDirectories = remainingBase.Directories.Contains(path) ? [path] : [],
                OursDirectories = remainingOurs.Directories.Contains(path) ? [path] : [],
                TheirsDirectories = proposal.Automatic.Directories.Contains(path) ? [path] : []
            });
        }
        return proposal with { Conflicts = conflicts.ToImmutable(), Automatic = proposal.Automatic with
        { SemanticDiagnostics = diagnostics, RequiredAbsentPaths = views.RequiredAbsentPaths } };
    }

    internal async Task<MergeTreeManifest> BuildAsync(MergeSession session, MergeSessionSource source, MergeTreeManifest automatic,
        string resultRoot, CancellationToken token)
    {
        RequireBinding(session);
        using var invocation = await resolver.AcquireAsync(Binding, token).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, invocation.Context.PluginLifetime);
        token = lifetime.Token;
        using var views = new InputViews(store.SessionDirectory(session.Id), source.Plan, source.Base, source.Ours, source.Theirs, token);
        var request = Request(session, source.Plan, source.Base, source.Ours, source.Theirs, views);
        var files = automatic.Files.ToBuilder(); var directories = automatic.Directories.ToHashSet(StringComparer.Ordinal);
        var budget = new SemanticMergeOutputBudget(automatic.Files.Values.Sum(f => f.Length), automatic.Files.Count);
        var diagnostics = source.Automatic.SemanticDiagnostics.ToBuilder();
        foreach (var group in store.SemanticGroups(session, source.Plan.SourceId))
        {
            token.ThrowIfCancellationRequested();
            var state = CandidateChoices(session, source.Plan.SourceId, group.GroupId, token);
            var (composed, notices) = await ComposeGroupAsync(session, source, request, group, state, invocation, resultRoot, budget, token).ConfigureAwait(false);
            diagnostics.AddRange(notices);
            if (diagnostics.Count > 64) throw new InvalidDataException("Merge diagnostics exceed the Source budget.");
            foreach (var file in composed.Files)
                if (!files.TryAdd(file.Key, file.Value)) throw new InvalidDataException("Semantic Merge output overlaps another result.");
            directories.UnionWith(composed.Directories);
        }
        var merged = MergeTreeManifest.Create(files, directories);
        if (merged.Files.Count > Plugin.Runtime.Artifacts.ArtifactTransformLimits.Default.MaximumFiles
            || merged.Files.Values.Sum(f => f.Length) > Plugin.Runtime.Artifacts.ArtifactTransformLimits.Default.MaximumBytes)
            throw new IOException("Semantic Merge result exceeds the Source budget.");
        return merged with { SemanticDiagnostics = diagnostics.ToImmutable(),
            HasCompleteDirectoryInventory = source.HasCompleteDirectoryInventory,
            RequiredAbsentPaths = source.Automatic.RequiredAbsentPaths
            .Concat(views.RequiredAbsentPaths).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToImmutableArray() };
    }

    // A group may be ready while other files are still unresolved. The exact same composition
    // and validation path runs for previews and for HistoryMergeCommitBuilder.
    internal async Task<MergeFilePreview?> PreviewCandidateAsync(MergeSession session, MergeSessionSource source,
        MergeSubject subject, CancellationToken token, Stream? destination = null)
    {
        // An export must drain all writes to its caller-owned stream. A visual preview
        // owns its private staging and can release the UI while an old callback winds down.
        if (destination is not null)
            return await ReadCandidateAsync(session, source, subject, token, destination).ConfigureAwait(false);
        var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var build = ReadCandidateAsync(session, source, subject, pending.Token, null);
        try { return await build.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false); }
        finally
        {
            if (build.IsCompleted) { _ = build.Exception; pending.Dispose(); }
            else _ = DrainCanceledPreviewAsync(build, pending);
        }
    }

    private static async Task DrainCanceledPreviewAsync(Task build, CancellationTokenSource pending)
    {
        try { await pending.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* The caller already observed cancellation/timeout. Still drain the provider. */ }
        finally
        {
            try { await build.ConfigureAwait(false); }
            catch (Exception) when (build.IsFaulted || build.IsCanceled) { }
            pending.Dispose();
        }
    }

    private async Task<MergeFilePreview?> ReadCandidateAsync(MergeSession session, MergeSessionSource source,
        MergeSubject subject, CancellationToken token, Stream? destination)
    {
        RequireBinding(session);
        store.RequireCandidateRevision(session);
        var descriptor = subject.Presentation ?? throw new InvalidDataException("Merge subject has no presentation.");
        var state = CandidateChoices(session, source.Plan.SourceId, subject.GroupId, token);
        if (!state.Ready) return null;
        var group = store.SemanticGroups(session, source.Plan.SourceId).Single(g => g.GroupId == subject.GroupId);
        using var invocation = await resolver.AcquireAsync(Binding, token).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, invocation.Context.PluginLifetime);
        token = lifetime.Token;
        var root = store.SessionDirectory(session.Id);
        using var views = new InputViews(root, source.Plan, source.Base, source.Ours, source.Theirs, token);
        var request = Request(session, source.Plan, source.Base, source.Ours, source.Theirs, views);
        var scratch = Path.Combine(root, "previews", Guid.NewGuid().ToString("N"));
        try
        {
            var (composed, _) = await ComposeGroupAsync(session, source, request, group, state, invocation, scratch, new(), token).ConfigureAwait(false);
            var file = composed.Files.GetValueOrDefault(descriptor.OutputPath);
            if (destination is not null)
            {
                if (file is null) throw new InvalidOperationException("Deleted candidates have no content to export.");
                using var verified = new SemanticMergeSourceView(MergeTreeManifest.Empty, root, token);
                await using var input = await verified.OpenVerifiedAsync(file, token).ConfigureAwait(false);
                await input.CopyToAsync(destination, token).ConfigureAwait(false);
            }
            var value = await MergeFilePreview.ReadVerifiedAsync(file, root, token).ConfigureAwait(false);
            store.RequireCandidateRevision(session);
            return value;
        }
        finally { HistoryRestoreTransactionJournalStore.CleanupStaging([scratch]); }
    }

    private sealed record ChoiceState(bool Ready, string? Identity, IReadOnlyList<(string Path, MergeFileValue File)> ManualFiles,
        MergeFileValue? WholeFile = null);

    private ChoiceState CandidateChoices(MergeSession session, SourceId source, string group, CancellationToken token)
    {
        if (!store.HasGroupPresentation(session, source, group)) return new(true, null, []);
        string? after = null;
        var manual = new List<(string, MergeFileValue)>();
        var wholeFile = store.GetGroupManual(session, source, group);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = store.SemanticDecisionPage(session, source, group, after, 500);
            foreach (var (conflict, resolution) in page)
            {
                if (resolution is null) return new(false, null, []);
                if (conflict.IsTextUnit && (wholeFile is not null || resolution.Choice == MergeResolutionChoice.Manual)
                    && (wholeFile is null || resolution.Choice != MergeResolutionChoice.Manual || resolution.Manual != wholeFile))
                    throw new InvalidDataException("Inconsistent whole-file override.");
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { conflict.InputSignature, resolution.Choice,
                    Digest = resolution.Manual?.Digest, Length = resolution.Manual?.Length }));
                if (conflict.SemanticSubject?.Presentation is not { } descriptor) continue;
                if (descriptor is { RendererId: "text-diff/v1", SchemaVersion: 1 }
                    && resolution is { Choice: MergeResolutionChoice.Manual, Manual: { } file })
                    manual.Add((descriptor.OutputPath, file));
            }
            if (page.Count < 500) break;
            after = page[^1].Conflict.Id;
        }
        return new(true, Convert.ToHexString(hash.GetHashAndReset()), manual, wholeFile);
    }

    private async Task<(MergeTreeManifest Tree, ImmutableArray<PluginDiagnostic> Diagnostics)> ComposeGroupAsync(
        MergeSession session, MergeSessionSource source, MergeAnalysisRequest request, MergeOutputGroup group, ChoiceState choices,
        SemanticMergeInvocation invocation, string resultRoot, SemanticMergeOutputBudget budget, CancellationToken token)
    {
        if (!choices.Ready) throw new InvalidDataException("Merge group still has unresolved subjects.");
        var id = source.Plan.SourceId;
        var paths = store.SemanticPaths(session, id, group.GroupId);
        var inputs = new Dictionary<MergeInputSide, MergeTreeManifest> {
            [MergeInputSide.Base] = source.Base, [MergeInputSide.Ours] = source.Ours, [MergeInputSide.Theirs] = source.Theirs };
        using var decisions = new DecisionReader(store, session, id, group.GroupId, token);
        using var output = new SemanticMergeOutputWorkspace(Path.Combine(resultRoot, "semantic-" + Guid.NewGuid().ToString("N")), inputs,
            paths.Where(p => p.Input).Select(p => p.Path), paths.Where(p => p.Output).Select(p => p.Path), token, budget);
        ImmutableArray<PluginDiagnostic> notices = [];
        if (choices.WholeFile is { } imported)
        {
            var path = paths.Single(p => p.Input && p.Output).Path;
            using var verified = new SemanticMergeSourceView(MergeTreeManifest.Empty, store.SessionDirectory(session.Id), token);
            await using var input = await verified.OpenVerifiedAsync(imported, token).ConfigureAwait(false);
            await using var destination = await output.OpenWriteAsync(path, token).ConfigureAwait(false);
            await input.CopyToAsync(destination, token).ConfigureAwait(false);
        }
        else
        {
            notices = RequireSuccess(await Task.Run(async () => await invocation.Provider.BuildAsync(new(request, group, decisions), output,
                invocation.Context with { OperationCancellation = token }).ConfigureAwait(false), token).ConfigureAwait(false));
        }
        var composed = await output.CompleteAsync().ConfigureAwait(false);
        if (choices.WholeFile is { } expected && (composed.Files.Count != 1
            || composed.Files.Values.Single().Digest != expected.Digest || composed.Files.Values.Single().Length != expected.Length))
            throw new InvalidDataException("Whole-file override differs from the imported bytes.");
        foreach (var (path, manual) in choices.ManualFiles)
            if (!composed.Files.TryGetValue(path, out var result) || result.Digest != manual.Digest || result.Length != manual.Length)
                throw new InvalidDataException("Manual merge output differs from the imported file.");
        if (choices.Identity is { } signature)
            store.VerifyOrRememberCandidate(session, id, group.GroupId, signature, composed.Digest);
        return (composed, notices);
    }

    private void RequireBinding(MergeSession session)
    {
        if (session.Plan.SemanticProvider != Binding) throw new InvalidOperationException("Semantic Merge provider binding changed; recompute the plan.");
        store.RequireCurrentContract(session, Descriptor);
    }
    private static ImmutableArray<PluginDiagnostic> RequireSuccess(MergeProviderResult result)
    {
        if (result is null || result.Outcome is not (OperationOutcome.Success or OperationOutcome.SuccessWithWarnings))
            throw new HistoryMergeBlockedException(new(MergeDiagnosticCode.PreparationFailed,
                Detail: result is null ? "Merge provider returned no result." : string.Join("; ", result.Diagnostics.Select(d => d.Code))));
        if (result.Diagnostics.Count > 64) throw new InvalidDataException("Too many Merge diagnostics.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result.Diagnostics);
        if (bytes.Length > 65536) throw new InvalidDataException("Merge diagnostics exceed the record budget.");
        return JsonSerializer.Deserialize<PluginDiagnostic[]>(bytes)!.ToImmutableArray();
    }
    private MergeAnalysisRequest Request(MergeSession session, HistoryMergeSourcePlan source,
        MergeTreeManifest b, MergeTreeManifest o, MergeTreeManifest t, InputViews views, MergePreparationReporter? progress = null)
    {
        var reads = progress is null ? null : new AnalysisReadProgress(progress);
        MergeVersionInput Input(CheckpointSource? identity, MergeTreeManifest tree, IMergeSourceView view)
        {
            if (identity?.VersionId is not { } version || tree.InputRepresentationId is not { } representation)
                throw new InvalidDataException("Semantic Merge requires fixed Version and Representation identities.");
            var boundary = identity.EffectiveSourceBoundary;
            return new(version.ToString(), representation.ToString(), tree.Digest,
                new(boundary.SchemaVersion, (MergeBoundaryScope)boundary.ScopeMode, boundary.ScopeRules,
                    (MergeBoundaryFilter)boundary.FilterMode, boundary.FilterRules, boundary.UseRegex, boundary.Fingerprint)
                    { TypedFilterRules = boundary.Rules }, reads is null ? view : new ProgressSourceView(view, reads));
        }
        return new(session.Id, session.Plan.Revision, source.SourceId.Value, Binding.Kind, Binding.PolicyId, Binding.PolicyVersion,
            Input(source.Base, b, views.Base), Input(source.Ours, o, views.Ours), Input(source.Theirs, t, views.Theirs), MergeLimits.Default);
    }

    private sealed class InputViews : IDisposable
    {
        internal SemanticMergeSourceView Base { get; }
        internal SemanticMergeSourceView Ours { get; }
        internal SemanticMergeSourceView Theirs { get; }
        private readonly Dictionary<string, SemanticMergeCoverage> _proofs = new(StringComparer.Ordinal);
        internal ImmutableArray<string> RequiredAbsentPaths => _proofs.Values.SelectMany(p => p.RequiredAbsentPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToImmutableArray();
        internal InputViews(string root, HistoryMergeSourcePlan plan, MergeTreeManifest b, MergeTreeManifest o, MergeTreeManifest t, CancellationToken token)
        {
            // Absence shortcuts must hold in every input, avoiding a live-target absence
            // precondition for a directory already present on another selected side.
            // Core archive inventories can omit empty or newly created directories; only
            // a verified capture witness may prove their historical absence.
            var inventory = b.HasCompleteDirectoryInventory && o.HasCompleteDirectoryInventory && t.HasCompleteDirectoryInventory
                ? b.Paths.Concat(o.Paths).Concat(t.Paths).ToArray() : null;
            SemanticMergeCoverage? Coverage(CheckpointSource? identity)
            {
                if (identity is null) return null;
                var key = identity.EffectiveSourceBoundaryFingerprint + "\0" + identity.SourceDescriptorSnapshot.PathHint;
                if (!_proofs.TryGetValue(key, out var proof)) _proofs.Add(key, proof = new(identity.EffectiveSourceBoundary, identity.SourceDescriptorSnapshot.PathHint, inventory));
                return proof;
            }
            Base = new(b, root, token, Coverage(plan.Base)); Ours = new(o, root, token, Coverage(plan.Ours)); Theirs = new(t, root, token, Coverage(plan.Theirs));
        }
        public void Dispose() { Base.Dispose(); Ours.Dispose(); Theirs.Dispose(); }
    }

    private sealed class AnalysisReadProgress(MergePreparationReporter reporter)
    {
        private long _opened;
        internal void Opened() => reporter.Report(MergePreparationStage.AnalyzingWorld, Interlocked.Increment(ref _opened));
    }
    private sealed class ProgressSourceView(IMergeSourceView inner, AnalysisReadProgress progress) : IMergeSourceView
    {
        private readonly HashSet<string> _opened = new(StringComparer.Ordinal);
        public ValueTask<MergeInputPage> ReadPageAsync(string? cursor, int count, CancellationToken token) => inner.ReadPageAsync(cursor, count, token);
        public ValueTask<MergePathCoverage> InspectPathAsync(string path, CancellationToken token) => inner.InspectPathAsync(path, token);
        public ValueTask<MergeCoverageResult> CheckCoverageAsync(MergeCoverageQuery query, CancellationToken token) => inner.CheckCoverageAsync(query, token);
        public async ValueTask<Stream> OpenReadAsync(string path, CancellationToken token)
        {
            var stream = await inner.OpenReadAsync(path, token).ConfigureAwait(false);
            lock (_opened) if (_opened.Add(path)) progress.Opened();
            return stream;
        }
    }
    private sealed class DecisionReader(MergeSessionStore store, MergeSession session, SourceId source, string group, CancellationToken token)
        : IMergeDecisionReader, IDisposable
    {
        private readonly SemanticMergeSourceView _view = new(MergeTreeManifest.Empty, store.SessionDirectory(session.Id), token);
        private bool _disposed;
        private void Check(CancellationToken callToken)
        { ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested(); callToken.ThrowIfCancellationRequested(); }
        public ValueTask<MergeDecisionPage> ReadPageAsync(string? cursor, int count, CancellationToken cancellationToken)
        {
            Check(cancellationToken);
            var rows = store.SemanticDecisionPage(session, source, group, cursor, count);
            var decisions = rows.Select(row =>
            {
                var resolution = row.Resolution ?? throw new InvalidDataException("Merge subject is unresolved.");
                if (resolution.PlanRevision != session.Plan.Revision || resolution.InputSignature != row.Conflict.InputSignature
                    || row.Conflict.SemanticSubject is not { } subject || !MergeSessionStore.SemanticChoiceAllowed(subject, resolution.Choice))
                    throw new InvalidDataException("Merge subject decision is stale or invalid.");
                return new MergeSubjectDecision(subject, MergeSessionStore.SemanticChoice(resolution.Choice),
                    resolution.Choice == MergeResolutionChoice.Manual ? row.Conflict.Id : null);
            }).ToArray();
            return ValueTask.FromResult(new MergeDecisionPage(Array.AsReadOnly(decisions), rows.Count == count ? rows[^1].Conflict.Id : null));
        }
        public ValueTask<Stream> OpenDataReadAsync(string key, CancellationToken cancellationToken)
        { Check(cancellationToken); return OpenAsync(store.ReadSemanticData(session, source, key), cancellationToken); }
        public ValueTask<Stream> OpenManualReadAsync(string contentId, CancellationToken cancellationToken)
        {
            Check(cancellationToken);
            var row = store.GetConflict(session, contentId);
            if (row.Conflict.Subject.SourceId != source || row.Conflict.SemanticSubject?.GroupId != group
                || row.Resolution is not { Choice: MergeResolutionChoice.Manual, Manual: { } file } resolution
                || resolution.PlanRevision != session.Plan.Revision || resolution.InputSignature != row.Conflict.InputSignature)
                throw new UnauthorizedAccessException("Manual Merge content is outside the fixed group.");
            return OpenAsync(file, cancellationToken);
        }
        private ValueTask<Stream> OpenAsync(MergeFileValue value, CancellationToken cancellationToken)
        {
            return _view.OpenVerifiedAsync(value, cancellationToken);
        }
        public void Dispose() { if (_disposed) return; _disposed = true; _view.Dispose(); }
    }
}
