#if TEXTREWIND_ACCEPTANCE
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Merge;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Packaging;
using FolderRewind.Services.Plugins.V3;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private const string TextPluginId = "com.folderrewind.textrewind";
    private const string TextFixtureMarker = "textrewind-acceptance-v1";
    private static readonly JsonSerializerOptions TextJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private sealed record TextRequest(string Workspace, string Phase, string SevenZip, string? Package = null,
        string? PackageSha256 = null, string? BaselinePackage = null, string? BaselineSha256 = null,
        int CheckpointInterval = 0, int Iterations = 21, bool Encrypted = false, string? CrashAt = null);

    internal static async Task<int> RunTextRewindAsync(string requestPath)
    {
        var request = JsonSerializer.Deserialize<TextRequest>(await File.ReadAllTextAsync(requestPath), TextJson)!;
        if (!AppRuntimeInfo.IsMsiDistribution || !Path.IsPathFullyQualified(request.Workspace)) return 2;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Workspace));
        var marker = Path.Combine(root, "acceptance-owner");
        var fresh = request.Phase is "seed" or "benchmark" or "storage-seed" or "crash-seed";
        if (fresh)
        {
            if (Directory.Exists(root)) return 2;
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(marker, TextFixtureMarker);
        }
        else if (!File.Exists(marker) || await File.ReadAllTextAsync(marker) != TextFixtureMarker) return 2;
        Environment.SetEnvironmentVariable("FOLDERREWIND_TEST_DATA_ROOT", Path.Combine(root, "appdata"));
        KnotLink.MinecraftInteropService.ConfigureGameFixtureEndpoint(Path.Combine(root, "interop"));
        try
        {
            ConfigService.Initialize();
            if (!ConfigService.ConfigDirectory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Isolated config root is required.");
            var config = fresh ? await CreateTextConfigAsync(root, request) : ConfigSnapshotMapper.Copy(ConfigService.CurrentConfig.BackupConfigs.Single());
            if (!SameTextPath(config.SourceFolders.Single().Path, Path.Combine(root, "source"))
                || !SameTextPath(config.DestinationPath, Path.Combine(root, "backup")))
                throw new IOException("The fixture must own the source and destination.");
            switch (request.Phase)
            {
                case "seed":
                    await SeedTextHistoryAsync(config, root);
                    break;
                case "semantics":
                    await InstallTextPackageAsync(request.Package, request.PackageSha256);
                    await RunTextSemanticsAsync(config, root, CancellationToken.None);
                    break;
                case "benchmark":
                    await RunTextBenchmarkAsync(config, root, request);
                    break;
                case "storage-seed":
                case "storage-upgrade":
                case "storage-uninstall":
                case "storage-reinstall":
                case "storage":
                    await RunTextStorageAsync(config, root, request);
                    break;
                case "crash-seed":
                case "crash-capture":
                case "crash-recover":
                    await RunTextCrashAsync(config, root, request);
                    break;
                default: throw new InvalidDataException("Unknown phase: " + request.Phase);
            }
            await File.WriteAllTextAsync(Path.Combine(root, request.Phase + "-passed.json"),
                JsonSerializer.Serialize(new { request.Phase, Config = config.Id, FinishedUtc = DateTimeOffset.UtcNow }, TextJson));
            return 0;
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(root, request.Phase + "-error.txt"),
                ex + Environment.NewLine + string.Join(Environment.NewLine, LogService.GetEntriesSnapshot().Select(LogService.FormatEntry)));
            return 1;
        }
    }

    private static bool SameTextPath(string first, string second) =>
        StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)));

    private static async Task<BackupConfig> CreateTextConfigAsync(string root, TextRequest request)
    {
        var config = new BackupConfig { Name = "文本项目", DestinationPath = Path.Combine(root, "backup"), IsEncrypted = request.Encrypted };
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        config.SourceFolders.Add(new ManagedFolder { Path = source, DisplayName = "项目笔记" });
        config.Archive.Mode = BackupMode.Smart;
        config.Archive.CompressionLevel = 1;
        config.Archive.KeepCount = 0;
        var result = await ConfigService.UpdateAndSaveAsync(c =>
        {
            c.BackupConfigs.Add(config);
            c.GlobalSettings.SevenZipPath = request.SevenZip;
            c.GlobalSettings.Language = "zh-CN";
            c.GlobalSettings.ThemeIndex = 1;
            c.GlobalSettings.EnableNotifications = false;
            c.GlobalSettings.Plugins.AutoCheckUpdates = false;
        });
        if (!result.Success) throw new IOException(result.ErrorMessage);
        if (request.Encrypted) EncryptionService.StorePassword(config.Id, "text-fixture-only");
        return ConfigSnapshotMapper.Copy(ConfigService.CurrentConfig.BackupConfigs.Single());
    }

    private static async Task InstallTextPackageAsync(string? path, string? sha, bool allowRestart = false)
    {
        if (string.IsNullOrWhiteSpace(path) || sha is null || sha.Length != 64 || !sha.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("An exact TextRewind package and SHA-256 are required.");
        var installed = await PluginV3PackageService.InstallAsync(path, PluginInstallProvenance.Manual, sha);
        if (!installed.Success || installed.InstalledPackage?.Manifest.Contract.PluginId.Value != TextPluginId)
            throw new InvalidDataException("Install failed: " + PluginV3PackageService.FormatInstallOutcome(installed));
        var id = new PluginId(TextPluginId);
        var enabled = await PluginV3PackageService.SetEnabledAsync(id, true);
        if (allowRestart && (installed.RequiresRestart || enabled.RequiresRestart))
        {
            var state = await new PluginPackageInstaller(PluginV3PackageService.PluginsRoot).ReadStateAsync(id);
            if (state?.Versions.Single(v => v.Version == state.CurrentVersion).Sha256.Equals(sha, StringComparison.OrdinalIgnoreCase) == true)
                return;
        }
        if (!enabled.Success || PluginV3RuntimeService.Runtime.GetActiveManifest(id) is not { } manifest
            || !string.Equals(PluginV3PackageService.GetActivePackageSha256(id, manifest.Version), sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installed package did not activate with its exact SHA: " + JsonSerializer.Serialize(enabled.Diagnostics));
    }

    private static async Task SetTextStorageAsync(BackupConfig config, PersistedArtifactTransformFailureBehavior behavior)
    {
        var policy = new ArtifactTransformPolicySettings
        {
            Transformer = new() { PluginId = TextPluginId, TransformerId = "content-bundle" },
            ExperimentalEnabled = true, FailureBehavior = behavior
        };
        policy.Parameters["representation"] = JsonSerializer.SerializeToElement("incremental-v1");
        var saved = await ConfigService.UpdateAndSaveAsync(c => c.BackupConfigs.Single(p => p.Id == config.Id).ArtifactTransformPolicy = policy);
        if (!saved.Success) throw new IOException(saved.ErrorMessage);
        config.ArtifactTransformPolicy = policy;
        if (ExperimentalArtifactPolicyService.UnavailableReason(config) is { } why)
            throw new InvalidOperationException("Text storage is unavailable: " + why);
    }

    private static async Task<VersionRepresentation> TextCaptureAsync(BackupConfig config, HistoryRuntime history, bool checkpoint = false)
    {
        var result = checkpoint ? await CreateTextCheckpointAsync(config) : await BackupService.BackupConfigAsync(config);
        if (!result.IsSuccessful || !result.CreatedNewArchive) throw new IOException("Capture failed: " + JsonSerializer.Serialize(result));
        var version = (await history.WorkspaceStore.LoadAsync()).Value!.SourceBaselines.Single().BaseVersionId!.Value;
        return (await history.Query.GetAllRepresentationsAsync()).Single(r => r.VersionId == version);
    }

    private static Task<BackupOperationResult> CreateTextCheckpointAsync(BackupConfig config)
        => BackupService.CreateSemanticCheckpointAsync(ConfigService.CurrentConfig.BackupConfigs.Single(item => item.Id == config.Id), default);

    private static RepresentationRuntime TextRestoreEngine(BackupConfig config, HistoryRuntime history)
    {
        var archives = new SevenZipHistoryArchiveBackend(config);
        return new([new CoreArchiveRepresentationHandler(archives), new SmartDeltaRepresentationHandler(archives),
            NativeArtifactHostService.Handler(config, history)]);
    }

    private static async Task MaterializeTextAsync(BackupConfig config, HistoryRuntime history, VersionRepresentation r, string target)
    {
        await TextRestoreEngine(config, history).MaterializeAsync(r.RepresentationId, await history.Query.GetAllRepresentationsAsync(),
            await NativeHistoryApplicationService.BuildEnvironmentAsync(history, default), MaterializationFidelity.Exact, target);
    }

    private static async Task<string> TextTreeDigestAsync(string directory) =>
        (await MergeTreeManifest.ReadAsync(directory, _ => true, default)).Digest;
}
#endif
