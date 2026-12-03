using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class FolderCopyPresentation
{
    internal static string StorageModeName(BackupStorageMode mode) => I18n.GetString(mode switch
    {
        BackupStorageMode.VersionHistory => "FolderCopy_VersionMode.Content",
        BackupStorageMode.FolderCopy => "FolderCopy_CopyMode.Content",
        _ => "FolderCopy_UnknownMode"
    });

    internal static string TargetPath(BackupConfig project, ManagedFolder source)
    {
        if (project.StorageMode != BackupStorageMode.FolderCopy || !Path.IsPathFullyQualified(project.DestinationPath)
            || !BackupSetupCoordinator.TryGetCopySlot(source, out var name))
            return string.Empty;
        try { return Path.Combine(Path.GetFullPath(project.DestinationPath), name); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return string.Empty; }
    }

    internal static async Task OpenAsync(BackupConfig project, ManagedFolder source, CancellationToken token)
    {
        var path = TargetPath(project, source);
        if (!await Task.Run(() => Directory.Exists(path), token))
            throw new IOException(I18n.Format("FolderCopy_TargetUnavailable", path));
        token.ThrowIfCancellationRequested();
        if (!ShellPathService.TryOpenPath(path, out var error)) throw new IOException(error);
    }

    internal static BackupConfig NewProjectWithSameSources(BackupConfig current)
    {
        var reviewed = BackupConfigCloneService.CloneForRuntimeMutation(current, I18n.GetString("Common_Failed"));
        var mode = current.StorageMode == BackupStorageMode.FolderCopy ? BackupStorageMode.VersionHistory : BackupStorageMode.FolderCopy;
        var draft = new BackupConfig
        {
            StorageMode = mode,
            Name = I18n.Format("FolderCopy_AlternateProjectName", reviewed.Name, StorageModeName(mode)),
            IconGlyph = reviewed.IconGlyph,
            Kind = reviewed.Kind,
            RequiredPluginId = reviewed.RequiredPluginId,
            ConsistencyIntent = reviewed.ConsistencyIntent,
            Filters = reviewed.Filters,
            BackupScope = reviewed.BackupScope,
            MinecraftRegionBackupEnabled = reviewed.MinecraftRegionBackupEnabled,
            SourceFolders = new ObservableCollection<ManagedFolder>(reviewed.SourceFolders.Select(source => new ManagedFolder
            {
                Path = source.Path,
                DisplayName = source.DisplayName,
                CoverImagePath = source.CoverImagePath,
                SourceScope = source.SourceScope,
                BackupScopeOverride = source.BackupScopeOverride,
                MinecraftRegionSelection = source.MinecraftRegionSelection
            }))
        };
        draft.DestinationPath = ConfigService.BuildDefaultDestinationPath(draft.Name);
        return draft;
    }

    internal static ManagedFolder? FindLockedSource(BackupConfig project, FolderCopyLockedFile locked)
    {
        if (project.StorageMode != BackupStorageMode.FolderCopy || string.IsNullOrWhiteSpace(locked.SourceRoot))
            return null;
        return project.SourceFolders.FirstOrDefault(source => source.Id == locked.SourceId && PathsMatch(source.Path, locked.SourceRoot));
    }

    internal static bool PathsMatch(string? first, string? second) => !string.IsNullOrWhiteSpace(first)
        && !string.IsNullOrWhiteSpace(second) && StringComparer.OrdinalIgnoreCase.Equals(
            FolderNameConflictService.NormalizeDestinationPath(first), FolderNameConflictService.NormalizeDestinationPath(second));

    internal static PathFilterRule? ExactLockedFileRule(BackupConfig project, ManagedFolder source, string relativePath)
    {
        try
        {
            var path = ArtifactPathRules.ResolveUnderRoot(source.Path, relativePath);
            // An absolute file rule is literal on Windows and applies only to sources that contain it.
            // Avoid suggesting it automatically if the same physical path lies under another source.
            if (path.Length > PathRuleMatcher.MaxRuleLength || path != path.Trim() || path.Contains('*') || path.Contains('?')
                || project.SourceFolders.Any(other => other.Id != source.Id
                    && PathFilterPattern.Parse(new PathFilterRule(path, PathFilterTarget.File), other.Path).Applicable))
                return null;
            var rule = new PathFilterRule(path, PathFilterTarget.File);
            PathRuleMatcher.ValidateRules([rule]);
            return rule;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or PathRuleValidationException)
        {
            return null;
        }
    }

    internal static bool NeedsWorldDataWarning(BackupConfig project, string relativePath)
    {
        if (project.Kind.OwnerId != "com.folderrewind.minerewind" && project.RequiredPluginId != "com.folderrewind.minerewind")
            return false;
        return Path.GetFileName(relativePath).Equals("level.dat", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(relativePath).Equals(".mca", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(relativePath).Equals(".mcc", StringComparison.OrdinalIgnoreCase);
    }
}
