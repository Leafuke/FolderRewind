using FolderRewind.History.Application;
using FolderRewind.History.Storage;
using FolderRewind.History.LocalState;
using FolderRewind.Models;
using FolderRewind.Recipes;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record RecipePreview(string Summary, bool Overlap, IReadOnlyDictionary<string, WorkspaceSourceDirectory> Directories)
{
    internal static Task<RecipePreview> InspectAsync(BackupConfig project, IEnumerable<BackupConfig> peers,
        CancellationToken token)
    {
        var others = peers.Where(c => c.Id != project.Id).SelectMany(c => c.SourceFolders.Select(f => (c.Name, f.Path))).ToArray();
        var copy = ConfigSnapshotMapper.Copy(project);
        return Task.Run(async () =>
        {
            var text = new List<string>();
            var roots = new Dictionary<string, WorkspaceSourceDirectory>(StringComparer.OrdinalIgnoreCase);
            bool overlap = false;
            var priorPaths = others.Select(item => (item.Name, Path: WorkspaceSourceDirectory.TryRead(item.Path)?.PhysicalPath ?? item.Path)).ToArray();
            foreach (var folder in copy.SourceFolders)
            {
                token.ThrowIfCancellationRequested();
                var root = WorkspaceSourceDirectory.TryRead(folder.Path) ?? throw new IOException(I18n.GetString("Setup_SourceUnavailable"));
                if (roots.Values.Any(other => Intersects(root.PhysicalPath, other.PhysicalPath)))
                    throw new InvalidOperationException(I18n.GetString("Recipes_ScopeConflict"));
                roots.Add(folder.Path, root);
                var duplicates = priorPaths.Where(other => Intersects(root.PhysicalPath, other.Path)).Select(x => x.Name).Distinct().ToArray();
                if (duplicates.Length != 0)
                {
                    overlap = true;
                    text.Add(I18n.Format("Recipes_Overlap", string.Join(", ", duplicates)));
                }
                var result = await HistorySourceBoundaryResolver.ResolveAsync(copy, folder, token);
                if (result.IsBlocked) throw new InvalidOperationException(I18n.GetString("Recipes_ScopeConflict"));
                var binding = new HistoryRestoreSourceBinding(new(Guid.Parse(folder.Id)), folder.Path, result.Boundary);
                var scope = new HistoryRestoreTreeScope(binding);
                var exclusions = result.CopyExclusions == null ? null :
                    new HistoryRestoreTreeScope(new(binding.SourceId, folder.Path, result.CopyExclusions));
                int included = 0, excluded = 0, scanned = 0;
                long size = 0;
                var examples = new List<string>();
                foreach (var entry in scope.Enumerate(folder.Path, includeExcluded: true))
                {
                    token.ThrowIfCancellationRequested();
                    if (++scanned > 5000) break;
                    if (entry.Directory) continue;
                    if (entry.Managed && (exclusions == null || exclusions.Includes(entry.RelativePath)))
                    {
                        size += new FileInfo(entry.FullPath).Length;
                        if (++included <= 3) examples.Add("+ " + entry.RelativePath);
                    }
                    else if (++excluded <= 3) examples.Add("− " + entry.RelativePath);
                }
                text.Add(folder.Path);
                text.Add(folder.SourceScope.IsPartial ? string.Join(", ", folder.SourceScope.IncludePatterns) : I18n.GetString("Recipes_All"));
                text.Add(I18n.Format("Recipes_Count", included, size.ToString("N0"), excluded));
                text.AddRange(examples);
                if (scanned > 5000) text.Add(I18n.GetString("Recipes_Limit"));
            }
            return new RecipePreview(string.Join(Environment.NewLine, text), overlap, roots);
        }, token);
    }

    private static bool Intersects(string a, string b)
    {
        if (!Path.IsPathFullyQualified(b)) return false;
        var left = Path.TrimEndingDirectorySeparator(a) + Path.DirectorySeparatorChar;
        var right = Path.TrimEndingDirectorySeparator(b) + Path.DirectorySeparatorChar;
        return left.StartsWith(right, StringComparison.OrdinalIgnoreCase) || right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
    }
}
