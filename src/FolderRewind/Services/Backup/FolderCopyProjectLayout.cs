using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FolderRewind.Services;

internal static class FolderCopyProjectLayout
{
    internal static bool SourcesOutsideOtherCopies(string projectId, IEnumerable<ManagedFolder> sources, IEnumerable<BackupConfig> projects)
    {
        var roots = projects.Where(p => p.StorageMode == BackupStorageMode.FolderCopy && p.Id != projectId && Path.IsPathFullyQualified(p.DestinationPath))
            .SelectMany(CopyWriteRoots).ToArray();
        return roots.Length == 0 || sources.All(s => BackupPathOverlapPolicy.Validate(s.Path, roots).IsSafe);
    }

    private static IEnumerable<string> CopyWriteRoots(BackupConfig project)
    {
        yield return Path.Combine(project.DestinationPath, FolderCopySession.ControlDirectoryName);
        foreach (var source in project.SourceFolders)
            if (BackupSetupCoordinator.TryGetCopySlot(source, out var name)) yield return Path.Combine(project.DestinationPath, name);
    }

    internal static string Validate(BackupConfig config, IEnumerable<BackupConfig> projects, bool initializing = false)
    {
        if (!Path.IsPathFullyQualified(config.DestinationPath)) return I18n.GetString("Setup_InvalidDestination");
        if (config.IsEncrypted || config.Cloud.Enabled) return I18n.GetString("FolderCopy_PlainFolder");
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in config.SourceFolders)
        {
            if (!BackupSetupCoordinator.TryGetCopySlot(folder, out var name)) return I18n.GetString("FolderCopy_InvalidSlot");
            var slot = Path.Combine(config.DestinationPath, name);
            if (!slots.Add(slot)) return I18n.GetString("Setup_DuplicateSource");
            if (initializing)
            {
                try
                {
                    if (File.Exists(slot) || Directory.Exists(slot) && Directory.EnumerateFileSystemEntries(slot).Any())
                        return I18n.Format("FolderCopy_SlotInUse", slot);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return I18n.Format("FolderCopy_TargetUnavailable", slot);
                }
            }
        }

        // 同一个父目录可承载多个独立来源；排他范围是实际输出槽和控制目录。
        var control = Path.Combine(config.DestinationPath, FolderCopySession.ControlDirectoryName);
        var writes = slots.Append(control).ToArray();
        if (!BackupPathOverlapPolicy.Validate(ConfigService.ConfigDirectory, writes).IsSafe
            || config.SourceFolders.Any(f => !BackupPathOverlapPolicy.Validate(f.Path, writes).IsSafe))
            return I18n.GetString("Setup_PathOverlap");
        foreach (var other in projects.Where(p => p.Id != config.Id))
        {
            if (other.SourceFolders.Any(f => Path.IsPathFullyQualified(f.Path) && !BackupPathOverlapPolicy.Validate(f.Path, writes).IsSafe))
                return I18n.GetString("Setup_PathOverlap");
            if (!Path.IsPathFullyQualified(other.DestinationPath)) continue;
            if (other.StorageMode == BackupStorageMode.FolderCopy)
            {
                foreach (var f in other.SourceFolders)
                    if (BackupSetupCoordinator.TryGetCopySlot(f, out var name)
                        && !BackupPathOverlapPolicy.Validate(Path.Combine(other.DestinationPath, name), writes).IsSafe)
                        return I18n.GetString("Setup_PathOverlap");
                var otherControl = Path.Combine(other.DestinationPath, FolderCopySession.ControlDirectoryName);
                if (!BackupPathOverlapPolicy.Validate(otherControl, slots.ToArray()).IsSafe)
                    return I18n.GetString("Setup_PathOverlap");
            }
            else if (!BackupPathOverlapPolicy.Validate(other.DestinationPath, writes).IsSafe)
                return I18n.GetString("Setup_PathOverlap");
        }
        return string.Empty;
    }
}
