using System.Collections.Generic;

namespace FolderRewind.Models;

public enum BackupSetupStage { Content, Location, Review, Result }
public enum BackupSetupScenario { None, Folder, Minecraft, OtherGame }
public sealed class BackupSetupSession
{
    public int SchemaVersion { get; set; } = 1;
    public string GenerationId { get; set; } = "";
    public string? ConfigId { get; set; }
    public BackupSetupStage Stage { get; set; }
    public string Name { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public List<string> SourcePaths { get; set; } = [];
    public BackupStorageMode StorageMode { get; set; }
    public Dictionary<string, string> CopyFolderNames { get; set; } = [];
    public BackupSetupInputRules? InputRules { get; set; }
    public string PresetShareId { get; set; } = string.Empty;
    public ConfigKindReference Kind { get; set; } = new();
    public bool IsEncrypted { get; set; }
    public string IconGlyph { get; set; } = "\uE8B7";
    public GameDiscoveryNavigationParameter? DiscoveryReentry { get; set; }
    public List<BackupSetupDraftSelection> Selections { get; set; } = [];
}

// 保存从现有项目沿用的读取边界，恢复草稿时不得把部分范围扩大为整个来源。
public sealed record BackupSetupInputRules(FilterSettings Filters, BackupScopeSettings Scope,
    PersistedConsistencyIntent ConsistencyIntent, string RequiredPluginId, List<BackupSetupSourceRules> Sources,
    bool? MinecraftRegionBackupEnabled = null);
public sealed record BackupSetupSourceRules(string Path, string DisplayName, BackupSourceScope Scope,
    BackupScopeSettings? ScopeOverride, BackupScopeSettings? MinecraftRegionSelection = null, string? CoverImagePath = null);

// Only host-owned choices are persisted. Provider payloads, cloud settings, credentials, and previous readiness are excluded.
public sealed class BackupSetupDraftSelection
{
    public DiscoverySetIdentity Identity { get; set; } = new();
    public string? ConfigId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public BackupStorageMode StorageMode { get; set; }
    public Dictionary<string, string> CopyFolderNames { get; set; } = [];
    public ConfigKindReference Kind { get; set; } = new();
    public bool IsEncrypted { get; set; }
    public string IconGlyph { get; set; } = "\uE8B7";
}

// 非持久输入可携带预设已生成的完整草稿，不伪造发现身份。
public sealed record BackupSetupNavigationParameter(BackupConfig? Draft = null, string? PresetShareId = null,
    IReadOnlyList<BackupConfig>? Drafts = null, GameDiscoveryNavigationParameter? DiscoveryReentry = null,
    BackupSetupScenario Scenario = BackupSetupScenario.None, string? DraftGeneration = null, bool PreserveInputRules = false)
{
    internal Services.RecipeCommit? Recipe { get; init; }
}
