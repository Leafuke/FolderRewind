using System;

namespace FolderRewind.Models;

public sealed class ConfigSaveResult
{
    public bool Success { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
    public Exception? Exception { get; init; }
    public ConfigProjectSaveFailure? ProjectFailure { get; init; }
}

public enum ConfigProjectSaveFailureKind
{
    ProjectMissing,
    StaleRevision,
    InvalidName,
    ConflictingName,
    InvalidBackupRoot,
    ConflictingBackupRoot,
    SourcePathOverlap
}

public sealed record ConfigProjectSaveFailure(ConfigProjectSaveFailureKind Kind, string ProjectId,
    string? ProjectName, string? ProjectRevision, string? BackupRoot = null,
    string? ConflictingProjectId = null, string? ConflictingProjectName = null);
