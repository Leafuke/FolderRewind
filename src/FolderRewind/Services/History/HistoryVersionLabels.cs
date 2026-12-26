using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class HistoryVersionLabels
{
    internal static async Task<Dictionary<VersionId, string>> ReadAsync(HistoryRuntime runtime,
        IEnumerable<SourceVersion> versions, CancellationToken token)
    {
        var updates = (await runtime.Query.GetAllAnnotationUpdatesAsync(token).ConfigureAwait(false)).ToLookup(a => a.Target);
        var checkpoints = (await runtime.Query.GetAllCheckpointsAsync(token).ConfigureAwait(false)).ToDictionary(c => c.CheckpointId, c => c.VersionId);
        var branches = HistoryBranchProjection.Build(await runtime.Query.GetAllBranchUpdatesAsync(token).ConfigureAwait(false));
        var tips = branches.SelectMany(b => b.Tips)
            .Where(t => !t.IsDeleted && t.TargetCheckpointId is { } id && checkpoints.ContainsKey(id))
            .ToLookup(t => checkpoints[t.TargetCheckpointId!.Value], t => t.Name);
        var labels = new Dictionary<VersionId, string>();
        foreach (var version in versions)
        {
            var target = new HistoryAnnotationTarget(HistoryAnnotationTargetKind.Version, version.VersionId.Value);
            var comment = HistoryAnnotationProjection.Project(target, updates[target]).EffectiveComment;
            labels[version.VersionId] = string.Join(" · ", new[] { comment, version.SourceDescriptorSnapshot.DisplayName,
                UserDisplayFormatter.LongDateTime(version.CreatedAtUtc.LocalDateTime) }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var names = string.Join(", ", tips[version.VersionId].Distinct().Order(StringComparer.Ordinal));
            if (names.Length > 0) labels[version.VersionId] += " · " + I18n.Format("HistoryVersion_AtTip", names);
        }
        foreach (var group in labels.GroupBy(p => p.Value).Where(g => g.Count() > 1).ToArray())
            foreach (var entry in group) labels[entry.Key] += " · " + entry.Key.ToString()[..8];
        return labels;
    }
}
