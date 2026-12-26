using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Configuration;
using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class MinecraftRegionBackupPolicyTests
{
    [TestMethod]
    public void OrdinaryFoldersUseTheConfiguredScopeUnlessTheyHaveTheirOwnOverride()
    {
        var project = new BackupConfig { BackupScope = new() { OwnerId = "com.example.files", ScopeId = "selected" } };
        var folder = new ManagedFolder();
        Assert.IsTrue(BackupSourceScopePolicy.HasPluginRestriction(project, folder));
        folder.BackupScopeOverride = new();
        Assert.IsFalse(BackupSourceScopePolicy.HasPluginRestriction(project, folder));
        folder.SourceScope = new() { Mode = BackupSourceScopeMode.Include, IncludePatterns = ["docs/**"] };
        Assert.IsTrue(BackupSourceScopePolicy.IsPartial(project, folder));
    }

    [TestMethod]
    public void OnlyEnabledSelectedSourcesUseTheirSavedRegions()
    {
        var project = MinecraftProject();
        var selected = new ManagedFolder { MinecraftRegionSelection = MapSelection() };
        var unselected = new ManagedFolder();
        project.SourceFolders = [selected, unselected];

        Assert.IsNull(BackupSourceScopePolicy.SelectPluginScope(project, selected));
        project.MinecraftRegionBackupEnabled = true;
        Assert.AreSame(selected.MinecraftRegionSelection, BackupSourceScopePolicy.SelectPluginScope(project, selected));
        Assert.IsNull(BackupSourceScopePolicy.SelectPluginScope(project, unselected));

        project.MinecraftRegionBackupEnabled = false;
        Assert.IsFalse(BackupSourceScopePolicy.IsPartial(project, selected));
        Assert.IsNotNull(selected.MinecraftRegionSelection);
        project.MinecraftRegionBackupEnabled = true;
        selected.MinecraftRegionSelection = null;
        Assert.IsFalse(BackupSourceScopePolicy.IsPartial(project, selected));
    }

    [TestMethod]
    public void ExplicitOperationScopesTakePrecedenceWithoutChangingSavedPolicy()
    {
        var project = MinecraftProject();
        var folder = new ManagedFolder { MinecraftRegionSelection = MapSelection() };
        var oneShot = MapSelection();
        project.OperationBackupScopeOverride = oneShot;
        Assert.AreSame(oneShot, BackupSourceScopePolicy.SelectPluginScope(project, folder));
        Assert.IsFalse(MinecraftRegionBackupPolicy.UsesSavedSelection(project, folder));

        project.MinecraftRegionBackupEnabled = true;
        project.OperationBackupScopeOverride = new();
        Assert.IsFalse(BackupSourceScopePolicy.IsPartial(project, folder));
        folder.SourceScope = new() { Mode = BackupSourceScopeMode.Include, IncludePatterns = ["world/**"] };
        Assert.IsTrue(BackupSourceScopePolicy.IsPartial(project, folder));
        project.OperationBackupScopeOverride = null;
        Assert.AreSame(folder.MinecraftRegionSelection, BackupSourceScopePolicy.SelectPluginScope(project, folder));
    }

    [TestMethod]
    public void UpgradeResetsDormantCoordinatesAndSourceOverridesButNeverNewSelections()
    {
        var project = MinecraftProject();
        project.MinecraftRegionBackupEnabled = null;
        project.BackupScope.Parameters["areas"] = "0,0,511,511";
        var fileScope = new BackupSourceScope { Mode = BackupSourceScopeMode.Include, IncludePatterns = ["saves/**"] };
        var source = new ManagedFolder { BackupScopeOverride = MapSelection(), SourceScope = fileScope };
        project.SourceFolders.Add(source);
        var generic = new BackupConfig { BackupScope = MapSelection() };
        var app = new AppConfig { BackupConfigs = [project, generic] };
        var oldRevision = project.ConfigRevision;
        var when = DateTimeOffset.UnixEpoch.AddDays(1);

        Assert.IsTrue(ConfigPersistencePolicy.ResetLegacyMinecraftRegions(app, when));
        Assert.IsFalse(project.MinecraftRegionBackupEnabled ?? true);
        Assert.AreEqual(when, project.MinecraftRegionSelectionResetUtc);
        Assert.AreNotEqual(oldRevision, project.ConfigRevision);
        Assert.IsEmpty(project.BackupScope.Parameters);
        Assert.IsNull(source.BackupScopeOverride);
        Assert.AreSame(fileScope, source.SourceScope);
        Assert.IsTrue(generic.BackupScope.IsPluginScopeEnabled);
        Assert.IsNull(generic.MinecraftRegionSelectionResetUtc);

        var newSelection = source.MinecraftRegionSelection = MapSelection();
        Assert.IsFalse(ConfigPersistencePolicy.ResetLegacyMinecraftRegions(app, when.AddDays(1)));
        Assert.AreSame(newSelection, source.MinecraftRegionSelection);
        Assert.AreEqual(when, project.MinecraftRegionSelectionResetUtc);
    }

    [TestMethod]
    public void EmptyOldProjectHasNoMigrationNotice()
    {
        var project = MinecraftProject();
        project.MinecraftRegionBackupEnabled = null;
        project.SourceFolders.Add(new ManagedFolder { BackupScopeOverride = new() });
        var revision = project.ConfigRevision;
        Assert.IsTrue(ConfigPersistencePolicy.ResetLegacyMinecraftRegions(new() { BackupConfigs = [project] }, DateTimeOffset.UnixEpoch));
        Assert.IsFalse(project.MinecraftRegionBackupEnabled ?? true);
        Assert.IsNull(project.MinecraftRegionSelectionResetUtc);
        Assert.AreEqual(revision, project.ConfigRevision);
    }

    [TestMethod]
    public void SavedRegionRequiresMatchingParametersAndOneConfirmedWorld()
    {
        var scope = MapSelection();
        var selection = MinecraftRegionBackupPolicy.ReadSelection(scope)!;
        var label = new LocalizedText("World", new Dictionary<string, string>());
        var description = new SpatialPreviewDescription(
            [new("overworld", label, new(0, 0, 512, 512), 16, 512, null)], label, label, [])
            { Worlds = [new(".", label)] };

        Assert.IsTrue(MinecraftRegionBackupPolicy.MatchesWorld(selection, MinecraftRegionBackupPolicy.SelectionWorld(description)));
        var multiple = description with { Worlds = [.. description.Worlds, new("other", label)] };
        Assert.IsNull(MinecraftRegionBackupPolicy.SelectionWorld(multiple));
        Assert.IsFalse(MinecraftRegionBackupPolicy.MatchesWorld(selection, "other"));
        scope.Parameters["areas"] = "0,0,1023,1023";
        Assert.IsNull(MinecraftRegionBackupPolicy.ReadSelection(scope));
    }

    private static BackupConfig MinecraftProject() => new()
    {
        Kind = new() { OwnerId = ConfigSchema.MineRewindPluginId, KindId = ConfigSchema.MineRewindKindId },
        MinecraftRegionBackupEnabled = false
    };

    private static BackupScopeSettings MapSelection()
    {
        var scope = new BackupScopeSettings
        {
            OwnerId = ConfigSchema.MineRewindPluginId,
            ScopeId = ConfigSchema.MineRewindSelectedRegionsScopeId
        };
        scope.Parameters["areas"] = "0,0,511,511";
        scope.SpatialSelection = new(MinecraftRegionBackupPolicy.ParametersDigest(scope.Parameters),
            [new(".", "overworld", new(0, 0, 512, 512))]);
        return scope;
    }
}
