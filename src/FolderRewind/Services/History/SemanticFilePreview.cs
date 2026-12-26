using FolderRewind.History.Application;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record SemanticFilePreview(MergePreviewDescriptor Descriptor, IReadOnlyDictionary<MergeInputSide, MergeFilePreview> Sides,
    MergeFilePreview? Candidate, FileComparisonResult? Comparison)
{
    internal static async Task ExportCandidateAsync(BackupConfig config, MergeSession session, MergeConflict conflict, Stream destination, CancellationToken token)
    {
        if (!NativeHistoryApplicationService.MergeBindingCurrent(session)) throw new InvalidOperationException(I18n.GetString("Merge_SemanticUnavailable"));
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        var store = runtime.MergeSessions;
        store.RequireCandidateRevision(session);
        var row = store.GetConflict(session, conflict.Id).Conflict;
        if (row.InputSignature != conflict.InputSignature || row.SemanticSubject is not { Presentation: not null } subject)
            throw new InvalidDataException("Merge candidate is unavailable.");
        var source = store.Sources(session).Single(s => s.Plan.SourceId == row.Subject.SourceId);
        var engine = NativeHistoryApplicationService.MergeEngine(runtime, session.Plan.SemanticProvider)
            ?? throw new InvalidOperationException("Merge provider is unavailable.");
        if (await engine.PreviewCandidateAsync(session, source, subject, token, destination).ConfigureAwait(false) is null)
            throw new InvalidOperationException("Merge group is unresolved.");
    }
    internal static async Task<SemanticFilePreview> ReadAsync(BackupConfig config, MergeSession session, MergeConflict conflict, CancellationToken token)
    {
        if (!NativeHistoryApplicationService.MergeBindingCurrent(session)) throw new InvalidOperationException(I18n.GetString("Merge_SemanticUnavailable"));
        var runtime = await NativeHistoryCoreGateway.EnsureReadableAsync(config, token).ConfigureAwait(false);
        var store = runtime.MergeSessions;
        store.RequireCandidateRevision(session);
        var persisted = store.GetConflict(session, conflict.Id).Conflict;
        if (persisted.InputSignature != conflict.InputSignature || persisted.SemanticSubject is not { Presentation: { } presentation } subject)
            throw new InvalidDataException("Merge subject presentation is unavailable.");
        var source = store.Sources(session).Single(s => s.Plan.SourceId == persisted.Subject.SourceId);
        var paths = store.SemanticPaths(session, source.Plan.SourceId, subject.GroupId);
        if (!paths.Any(p => p.Output && p.Path == presentation.OutputPath))
            throw new InvalidDataException("Merge candidate is outside its group.");
        var root = store.SessionDirectory(session.Id);
        var inputs = new Dictionary<MergeInputSide, ComparisonInputFile>();
        var sides = new Dictionary<MergeInputSide, MergeFilePreview>();
        foreach (var side in Enum.GetValues<MergeInputSide>())
        {
            var (tree, version) = side switch {
                MergeInputSide.Base => (source.Base, source.Plan.Base), MergeInputSide.Ours => (source.Ours, source.Plan.Ours),
                _ => (source.Theirs, source.Plan.Theirs) };
            var reference = presentation.Sources.FirstOrDefault(item => item.Side == side);
            MergeFileValue? file = null;
            if (reference is not null && (!paths.Any(p => p.Input && p.Path == reference.RelativePath)
                || !tree.Files.TryGetValue(reference.RelativePath, out file)))
                throw new InvalidDataException("Merge preview input is outside its group.");
            var absent = !tree.Files.ContainsKey(presentation.OutputPath);
            inputs.Add(side, new(version!.VersionId!.Value.ToString(), tree.InputRepresentationId!.Value.ToString(),
                file is not null ? MergePathPresence.Present : absent ? MergePathPresence.Absent : MergePathPresence.Unknown, root, file));
            sides.Add(side, await MergeFilePreview.ReadVerifiedAsync(file, root, token, persisted.IsTextUnit).ConfigureAwait(false));
        }
        var binding = session.Plan.SemanticProvider ?? throw new InvalidDataException("Merge provider is unavailable.");
        var providerOptions = PluginV3FileComparison.Options(binding.Kind).Where(item => item.PluginId == binding.ProviderId.PluginId
            && item.PackageSha256 == binding.PackageSha256 && item.Version == binding.PluginVersion).ToArray();
        var comparisonProvider = providerOptions.Length == 1 ? providerOptions[0] : providerOptions.SingleOrDefault(item => item.LocalId == binding.ProviderId.ProviderId);
        // v2 describes precisely which ranges or fields to read from the three verified inputs.
        var comparison = persisted.IsTextUnit || comparisonProvider is null ? null : await PluginV3FileComparison.CompareAsync(comparisonProvider, binding.Kind, source.Plan.SourceId.Value,
            presentation.OutputPath, inputs[MergeInputSide.Ours], inputs[MergeInputSide.Theirs], token).ConfigureAwait(false);
        var engine = NativeHistoryApplicationService.MergeEngine(runtime, binding)!;
        var candidate = await engine.PreviewCandidateAsync(session, source, subject, token).ConfigureAwait(false);
        store.RequireCandidateRevision(session);
        return new(presentation, sides, candidate, comparison);
    }
}
