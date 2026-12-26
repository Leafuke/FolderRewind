namespace FolderRewind.Models;

public sealed record ConfigSettingsNavigationParameter(
    string ConfigId, string Group = "General", FolderCopyLockedFile? LockedFile = null);

public sealed record FolderCopyLockedFile(string SourceId, string SourceRoot, string RelativePath);
