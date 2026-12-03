#if NATIVE_ARTIFACT_ACCEPTANCE
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private const string SelectedFile = "region/r.0.0.mca";
    private const string OtherFile = "region/r.1.0.mca";
    private const string FilteredFile = "excluded.txt";

    private static async Task<int> RunMinecraftRegionUpgradeAsync(Request request, BackupConfig config, string root)
    {
        var source = config.SourceFolders.Single();
        Require(File.Exists(Path.Combine(source.Path, SelectedFile)) && File.Exists(Path.Combine(source.Path, OtherFile))
            && File.Exists(Path.Combine(source.Path, FilteredFile)), "Expected two region files and a file for the filter check.");

        if (request.Phase == "capture")
        {
            config.ArtifactTransformPolicy = null;
            config.Archive.Mode = BackupMode.Smart;
            config.Filters.Blacklist.Add(new PathFilterRule(FilteredFile, PathFilterTarget.File));
            config.MinecraftRegionBackupEnabled = true;
            source.MinecraftRegionSelection = await CreateRegionSelectionAsync(config, source);
            Require((await ConfigService.SaveAsync()).Success, "Could not save the selected region fixture.");
            Require((await BackupService.BackupConfigAsync(config)).CreatedNewArchive, "Selected-region capture failed.");
            await VerifyRegionArchiveAsync(config, root, index: 0, full: false, "before-upgrade");

            var legacy = ConfigSnapshotMapper.Copy(ConfigService.CurrentConfig);
            var oldProject = legacy.BackupConfigs.Single();
            oldProject.MinecraftRegionBackupEnabled = null;
            oldProject.BackupScope.Parameters["areas"] = "0,0,511,511";
            var oldSource = oldProject.SourceFolders.Single();
            oldSource.BackupScopeOverride = oldSource.MinecraftRegionSelection;
            oldSource.MinecraftRegionSelection = null;
            AtomicFileService.Write(ConfigService.ConfigFilePath, stream => JsonSerializer.Serialize(stream, legacy, AppJsonContext.Default.AppConfig));
        }
        else
        {
            Require(config.MinecraftRegionBackupEnabled == false && config.MinecraftRegionSelectionResetUtc.HasValue
                && config.BackupScope.Parameters.Count == 0 && source.BackupScopeOverride is null
                && source.MinecraftRegionSelection is null, "Old region settings were not reset during startup.");
            Require((await BackupService.BackupConfigAsync(config, BackupInvocationOptions.ForAutomatic())).CreatedNewArchive,
                "The first automatic backup after upgrade did not create an archive.");
            await VerifyRegionArchiveAsync(config, root, index: 1, full: true, "after-upgrade");
            await VerifyRegionArchiveAsync(config, root, index: 0, full: false, "old-version-after-upgrade");

            var options = new Dictionary<string, string>
                { ["backup_scope"] = "selected-regions", ["scope_dimensions"] = "overworld", ["scope_areas"] = "0,0,511,511" };
            Require(KnotLinkService.TryCreateBackupOperationConfig(new("BACKUP", "", options, options), config, out var operation, out var error), error);
            operation = BackupConfigCloneService.CloneForRuntimeMutation(operation, "Could not clone the operation configuration.");
            var resolved = await HistorySourceBoundaryResolver.ResolveAsync(operation, operation.SourceFolders.Single());
            Require(!resolved.IsBlocked && resolved.EffectiveFolder.SourceScope.IncludePatterns.Contains(SelectedFile)
                && !resolved.EffectiveFolder.SourceScope.IncludePatterns.Contains(OtherFile)
                && config.OperationBackupScopeOverride is null, "Explicit regional override did not survive an operation clone.");

            var copy = FolderCopyPresentation.NewProjectWithSameSources(config);
            copy.DestinationPath = Path.Combine(root, "folder-copy");
            var copiedSource = copy.SourceFolders.Single();
            copy.MinecraftRegionBackupEnabled = true;
            copiedSource.MinecraftRegionSelection = await CreateRegionSelectionAsync(copy, copiedSource);
            await BackupSetupCoordinator.CommitAsync([copy]);
            Require((await BackupService.BackupConfigAsync(copy)).IsSuccessful, "Folder copy of the selected region failed.");
            var copyPath = FolderCopyPresentation.TargetPath(copy, copiedSource);
            Require(File.Exists(Path.Combine(copyPath, SelectedFile)) && !File.Exists(Path.Combine(copyPath, OtherFile)), "Folder copy ignored the selected region.");
            copy.MinecraftRegionBackupEnabled = false;
            Require((await ConfigService.SaveAsync()).Success, "Could not pause the folder-copy selection.");
            Require((await BackupService.BackupConfigAsync(copy)).IsSuccessful, "Folder copy of the full scope failed.");
            Require(File.Exists(Path.Combine(copyPath, OtherFile)) && !File.Exists(Path.Combine(copyPath, FilteredFile)), "Full-scope folder copy did not apply the expected file rules.");
        }
        await File.WriteAllTextAsync(Path.Combine(root, request.Phase + "-result.json"), "{\"Success\":true}");
        return 0;
    }

    private static async Task<int> ConfirmMinecraftScopesAfterRestartAsync(string root)
    {
        var projects = ConfigService.CurrentConfig.BackupConfigs;
        var migrated = projects.Single(project => project.StorageMode == BackupStorageMode.VersionHistory);
        var copy = projects.Single(project => project.StorageMode == BackupStorageMode.FolderCopy);
        Require(migrated.MinecraftRegionBackupEnabled == false && migrated.MinecraftRegionSelectionResetUtc.HasValue
            && migrated.SourceFolders.Single().MinecraftRegionSelection is null, "The migrated project did not retain its reset state.");
        Require(copy.MinecraftRegionBackupEnabled == false && copy.MinecraftRegionSelectionResetUtc is null
            && MinecraftRegionBackupPolicy.ReadSelection(copy.SourceFolders.Single().MinecraftRegionSelection) is not null,
            "Restart discarded the new inactive selection.");
        await File.WriteAllTextAsync(Path.Combine(root, "migration-confirm-result.json"), "{\"Success\":true}");
        return 0;
    }

    private static async Task<BackupScopeSettings> CreateRegionSelectionAsync(BackupConfig config, ManagedFolder source)
    {
        var snapshot = PluginV3ModelMapper.ToSnapshot(config);
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialScopeSelectionCapability>(new(config.Kind.OwnerId), c => c.Kind == snapshot.Kind)
            ?? throw new InvalidOperationException("MineRewind spatial selection capability is unavailable.");
        var preview = new SpatialPreviewSource(snapshot, snapshot.Folders.Single(folder => folder.FolderId == Guid.Parse(source.Id)), Guid.NewGuid());
        var result = await lease.Capability.ResolveSelectionAsync(new(preview, [new(".", "minecraft:overworld", new(0, 0, 512, 512))]), lease.Context);
        return new BackupScopeSettings
        {
            OwnerId = result.ScopeId.OwnerId.Value,
            ScopeId = result.ScopeId.ScopeId,
            Parameters = result.Parameters.ToDictionary(pair => pair.Key, pair => pair.Value),
            SpatialSelection = new(MinecraftRegionBackupPolicy.ParametersDigest(result.Parameters), result.EffectiveSelections.ToImmutableArray())
        };
    }

    private static async Task VerifyRegionArchiveAsync(BackupConfig config, string root, int index, bool full, string name)
    {
        var history = await NativeHistoryCoreGateway.EnsureReadableAsync(config);
        var versions = await history.Query.GetAllVersionsAsync();
        var version = versions.OrderBy(version => version.CreatedAtUtc).ElementAt(index);
        var representations = await history.Query.GetAllRepresentationsAsync();
        var representation = representations.Single(item => item.VersionId == version.VersionId);
        var destination = Path.Combine(root, name);
        var engine = HistoryRepresentationRuntimeFactory.Create(config, history, new SevenZipHistoryArchiveBackend(config));
        await engine.MaterializeAsync(representation.RepresentationId, representations,
            await NativeHistoryApplicationService.BuildEnvironmentAsync(history, default), MaterializationFidelity.Exact, destination);
        Require(File.Exists(Path.Combine(destination, SelectedFile)) && File.Exists(Path.Combine(destination, OtherFile)) == full
            && !File.Exists(Path.Combine(destination, FilteredFile)), "Unexpected archive contents in " + name);
    }

    private static void Require(bool condition, string problem)
    {
        if (!condition) throw new InvalidDataException(problem);
    }
}
#endif
