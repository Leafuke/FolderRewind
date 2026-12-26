using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FolderRewind.Services;

internal static class CloudAdoptionLocalEvidence
{
    internal static IReadOnlyDictionary<SourceId, HistoryContinuationCandidate> ReadConfirmedTips(
        string directory, CloudAdoptionIntent intent, DataMigrationProjectState state)
    {
        if (state.SourceFileSha256 != intent.HistoryFingerprint || state.Project.PackSha256 is not { Count: > 0 } fingerprints
            || state.Project.Migration is not { } migration || migration.Continuation.Length != intent.Sources.Length)
            throw Changed();
        var paths = HistoryRepositoryPaths.ForConfigDirectory(directory, intent.ConfigId);
        using var repositoryPath = new DirectoryPathLease(paths.RepositoryRoot);
        DirectoryPathBoundary.RequireUnlinkedPath(paths.RepositoryRoot, directory);
        var codec = new HistoryPackCodec();
        var packs = new List<HistoryPackReadResult>();
        var verified = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var path in Directory.EnumerateFiles(paths.PacksRoot, "*.frpack", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            DirectoryPathBoundary.RequireUnlinkedPath(path, paths.RepositoryRoot);
            using var stream = File.OpenRead(path);
            bytes = checked(bytes + stream.Length);
            if (bytes > HistoryMigrationBundleService.MaximumMetadataBytes) throw Changed();
            var original = new byte[checked((int)stream.Length)];
            stream.ReadExactly(original);
            var pack = codec.Decode(original);
            var packId = pack.Pack.PackId;
            if (!StringComparer.OrdinalIgnoreCase.Equals(path, paths.GetPackPath(packId))) throw Changed();
            if (fingerprints.TryGetValue(packId.ToString(), out var expected))
            {
                if (HistoryPackCodec.ComputeSha256(original) != expected || !verified.Add(packId.ToString())) throw Changed();
            }
            packs.Add(pack);
        }
        if (verified.Count != fingerprints.Count) throw Changed();
        new HistoryRepositoryValidator(codec).Validate(intent.ConfigId, packs);
        var facts = HistoryRepositoryValidator.BuildObjectMap(packs).Values
            .Where(item => item.SchemaVersion == 1 && HistoryObjectKinds.IsKnown(item.Kind)).Select(codec.DeserializeKnown).ToArray();
        var tips = HistoryBranchProjection.Build(facts.OfType<BranchUpdate>()).Where(branch => !branch.IsDeleted && !branch.IsMultiTip)
            .Select(branch => branch.Tips.Single()).ToDictionary(tip => tip.UpdateId);
        var checkpoints = facts.OfType<SourceCheckpoint>().ToDictionary(cp => cp.CheckpointId);
        var confirmed = new Dictionary<SourceId, HistoryContinuationCandidate>();
        foreach (var selected in intent.Sources)
        {
            var source = SourceId.Parse(selected.SourceId);
            var hint = migration.Continuation.SingleOrDefault(item => item.SourceId == source);
            if (hint is null || !tips.TryGetValue(BranchUpdateId.Parse(selected.BranchUpdateId!), out var tip)
                || tip.SourceId != source || tip.UpdateId != hint.ActiveBranchUpdateId || tip.BranchId != hint.ActiveBranchId
                || tip.TargetCheckpointId is not { } checkpointId || checkpointId != hint.CheckpointAncestryAnchorId
                || !checkpoints.TryGetValue(checkpointId, out var checkpoint) || checkpoint.SourceId != source)
                throw Changed();
            confirmed.Add(source, new(tip.BranchId, tip.UpdateId, tip.Name, checkpointId, checkpoint.VersionId));
        }
        return confirmed;
    }

    internal static void RequireAllSelections(IReadOnlyDictionary<SourceId, HistoryContinuationCandidate> confirmed,
        IReadOnlyList<HistoryContinuationSelection> selections)
    {
        if (selections.Count != confirmed.Count || selections.Select(item => item.SourceId).Distinct().Count() != confirmed.Count
            || selections.Any(item => !confirmed.TryGetValue(item.SourceId, out var expected) || item.UpdateId != expected.UpdateId))
            throw Changed();
    }

    internal static string WorkspaceFingerprint(HistoryWorkspace workspace,
        IReadOnlyDictionary<SourceId, HistoryContinuationCandidate> confirmed)
    {
        foreach (var (source, candidate) in confirmed)
        {
            var state = workspace.GetSourceState(source);
            if (state.ActiveBranchId != candidate.BranchId || state.ActiveBranchUpdateId != candidate.UpdateId
                || state.CheckpointAncestryAnchorId != candidate.CheckpointId
                || !(state is { Relation: WorkspaceBaselineRelation.Exact, RequiresFullCapture: false } && state.BaseVersionId == candidate.VersionId
                    || state is { Relation: WorkspaceBaselineRelation.Unknown, RequiresFullCapture: true, BaseVersionId: null }))
                throw Changed();
        }
        return HistoryPackCodec.ComputeSha256(JsonSerializer.SerializeToUtf8Bytes(workspace));
    }

    private static InvalidDataException Changed() => new(I18n.GetString("Migration_CheckExpired"));
}
