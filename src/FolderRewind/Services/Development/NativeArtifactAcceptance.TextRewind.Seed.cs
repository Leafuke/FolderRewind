#if TEXTREWIND_ACCEPTANCE
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Migration;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private static string TextReadme(string command, string run, string maintenance, string cleanup) => string.Join("\n",
        "# 项目笔记", "", "## 安装", command, "", "## 运行", run, "", "## 维护", maintenance, "", "## 卸载", cleanup, "");

    private static string SparseText(params int[] changed) => string.Join('\n',
        Enumerable.Range(1, 6000).Select(n => changed.Contains(n) ? $"edited {n}" : $"row {n}"));

    private static async Task SeedTextHistoryAsync(BackupConfig config, string root)
    {
        var folder = config.SourceFolders.Single();
        var sourceId = new SourceId(Guid.Parse(folder.Id));
        var source = folder.Path;
        var unknown = await SeedTextLegacyAsync(config, sourceId);
        var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config);
        const string baseCommand = "tool setup", oursCommand = "tool setup --local", theirsCommand = "tool setup --user";
        const string baseRun = "tool start", oursRun = "tool start --local", theirsRun = "tool start --safe";
        const string maintenance = "维护：每周检查", oursOnly = "维护：每月归档", cleanup = "清理：手动清理", theirsOnly = "清理：保留日志";
        const string baseJson = "{\"theme\":\"light\",  \"fontSize\":12, \"scale\":1.0}\n";
        const string basePreferences = "{\"plugins\":[\"core\"],  \"ui\":{\"theme\":\"light\"}, \"language\":\"en\", \"fontSize\":12, \"scale\":1.0}\n";
        const string oursPreferences = "{\"plugins\":[\"core\",\"spell\"],  \"ui\":{\"theme\":\"dark\"}, \"language\":\"zh\", \"fontSize\":12, \"scale\":1.0}\n";
        const string theirsPreferences = "{\"plugins\":[\"core\",\"sync\"],  \"ui\":{\"theme\":\"auto\"}, \"language\":\"en\", \"fontSize\":14, \"scale\":1.0}\n";
        const string expectedConflictJson = "{\"plugins\":[\"core\",\"spell\"],  \"ui\":{\"theme\":\"auto\"}, \"language\":\"zh\", \"fontSize\":14, \"scale\":1.0}\n";
        const string jsonConflictPath = "preferences.json";
        var preferences = Path.Combine(source, jsonConflictPath);
        var readme = Path.Combine(source, "README.md");
        var settings = Path.Combine(source, "settings.json");
        var sparse = Path.Combine(source, "sparse.txt");
        await File.WriteAllTextAsync(sparse, SparseText());
        const string formatPath = "format-merge.txt", fallbackPath = "settings.yaml";
        var formatMerge = Path.Combine(source, formatPath);
        var fallback = Path.Combine(source, fallbackPath);
        await File.WriteAllTextAsync(readme, TextReadme(baseCommand, baseRun, maintenance, cleanup));
        await File.WriteAllTextAsync(settings, baseJson);
        await File.WriteAllTextAsync(preferences, basePreferences);
        await File.WriteAllTextAsync(formatMerge, "start\nanchor\n");
        await File.WriteAllTextAsync(fallback, "name: base\n");
        await File.WriteAllTextAsync(Path.Combine(source, "format.txt"), "编码示例\n");
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "这个文件稍后删除。\n");
        Directory.CreateDirectory(Path.Combine(source, "logs"));
        await File.WriteAllTextAsync(Path.Combine(source, "logs", "a.txt"), "诊断日志\n");
        await File.WriteAllBytesAsync(Path.Combine(source, "binary.dat"), [0, 17, 33, 0, 255]);
        var unfiltered = await TextCaptureAsync(config, history);
        var saved = await ConfigService.UpdateAndSaveAsync(c => c.BackupConfigs.Single(x => x.Id == config.Id)
            .Filters.Blacklist.Add(new PathFilterRule("logs", PathFilterTarget.Directory)));
        if (!saved.Success) throw new IOException(saved.ErrorMessage);
        config = ConfigSnapshotMapper.Copy(ConfigService.CurrentConfig.BackupConfigs.Single());
        File.Delete(Path.Combine(source, "notes.txt"));
        var filtered = await TextCaptureAsync(config, history);

        async Task<BranchUpdate> ForkAsync(VersionId version, string name)
        {
            var checkpoint = (await history.Query.GetAllCheckpointsAsync()).Single(c => c.SourceId == sourceId && c.VersionId == version);
            return (await history.Branches.CreateFromCheckpointAsync(checkpoint.CheckpointId, name, sourceId: sourceId)).BranchUpdate;
        }
        async Task CheckoutAsync(BranchUpdateId update)
        {
            var result = await NativeHistoryApplicationService.CheckoutAsync(config, update);
            if (!result.Succeeded) throw new IOException("Checkout failed: " + result.Diagnostic);
        }
        async Task<BranchUpdateId> ActiveAsync() => (await history.WorkspaceStore.LoadAsync()).Value!.GetSourceState(sourceId).ActiveBranchUpdateId!.Value;

        var example = await ForkAsync(filtered.VersionId, "归档示例");
        await File.WriteAllTextAsync(Path.Combine(source, "用法说明.txt"), "目标分支独立说明\n");
        await TextCaptureAsync(config, history);
        var originalTip = await ActiveAsync();
        await CheckoutAsync(example.UpdateId);
        await File.WriteAllTextAsync(Path.Combine(source, "发布记录.txt"), "来源分支独立说明\n");
        var secondParent = await TextCaptureAsync(config, history);
        await CheckoutAsync(originalTip);
        var generic = await NativeHistoryApplicationService.StartMergeAsync(config, example.BranchId, default)
            ?? throw new IOException("Expected a divergent ordinary merge.");
        var applied = await NativeHistoryApplicationService.ApplyMergeAsync(config, generic, default);
        if (!applied.Succeeded) throw new IOException("Creating the two-parent fixture failed: " + applied.Diagnostic);
        var mergeVersion = (await history.WorkspaceStore.LoadAsync()).Value!.GetSourceState(sourceId).BaseVersionId!.Value;
        var feature = await ForkAsync(mergeVersion, "功能分支");
        await File.WriteAllTextAsync(readme, TextReadme(oursCommand, oursRun, oursOnly, cleanup));
        await File.WriteAllTextAsync(sparse, SparseText(200, 5900));
        await File.WriteAllTextAsync(settings, baseJson.Replace("light", "dark", StringComparison.Ordinal));
        await File.WriteAllTextAsync(preferences, oursPreferences);
        await File.WriteAllTextAsync(formatMerge, "OURS\r\nanchor", new UTF8Encoding(true));
        await File.WriteAllTextAsync(fallback, "name: target\n");
        var ours = await TextCaptureAsync(config, history);
        var oursTip = await ActiveAsync();
        var main = await history.Query.GetBranchUpdateAsync(oursTip) ?? throw new IOException("Missing active branch.");
        await CheckoutAsync(feature.UpdateId);
        await File.WriteAllTextAsync(readme, TextReadme(theirsCommand, theirsRun, maintenance, theirsOnly));
        await File.WriteAllTextAsync(sparse, SparseText(3000));
        await File.WriteAllTextAsync(settings, baseJson.Replace(":12", ":14", StringComparison.Ordinal));
        await File.WriteAllTextAsync(preferences, theirsPreferences);
        await File.WriteAllTextAsync(formatMerge, "THEIRS\ranchor\r", new UnicodeEncoding(false,true));
        await File.WriteAllTextAsync(fallback, "name: source\n");
        await File.WriteAllTextAsync(Path.Combine(source, "format.txt"), "编码示例\n", new UTF8Encoding(true));
        await File.WriteAllBytesAsync(Path.Combine(source, "binary.dat"), [0, 17, 34, 0, 128, 255, 1]);
        var theirs = await TextCaptureAsync(config, history);
        await CheckoutAsync(oursTip);

        var expectedOursFile = Path.Combine(root, "expected-ours.md");
        var expectedTheirsFile = Path.Combine(root, "expected-theirs.md");
        var manualFile = Path.Combine(root, "manual.md");
        var expectedMixedFile = Path.Combine(root, "expected-mixed.md");
        var expectedFormatFile = Path.Combine(root, "expected-format.txt");
        var manualConfigFile = Path.Combine(root, "manual-config.yaml");
        await File.WriteAllTextAsync(expectedOursFile, TextReadme(oursCommand, oursRun, oursOnly, theirsOnly));
        await File.WriteAllTextAsync(expectedTheirsFile, TextReadme(theirsCommand, theirsRun, oursOnly, theirsOnly));
        await File.WriteAllTextAsync(manualFile, "# 项目笔记\r\n\r\n手动解决后的安装和运行说明。", new UTF8Encoding(true));
        await File.WriteAllTextAsync(expectedMixedFile, TextReadme(oursCommand, theirsRun, oursOnly, theirsOnly));
        await File.WriteAllTextAsync(expectedFormatFile, "THEIRS\nanchor", new UTF8Encoding(true));
        await File.WriteAllTextAsync(manualConfigFile, "name: 手工配置\r\n", new UTF8Encoding(true));
        var data = new
        {
            configId = config.Id, configName = config.Name, sourceId = sourceId.ToString(), sourcePath = source,
            referenceVersionId = ours.VersionId.ToString(), selectedVersionId = theirs.VersionId.ToString(),
            selectedBranchName = feature.Name, sourceBranchName = feature.Name, sourceBranchId = feature.BranchId.ToString(),
            mergeVersionId = mergeVersion.ToString(), mergeVersionBranchName = main.Name, otherParentVersionId = secondParent.VersionId.ToString(),
            rangeReferenceVersionId = unfiltered.VersionId.ToString(), rangeComparedVersionId = filtered.VersionId.ToString(), unknownVersionId = unknown.ToString(),
            relativePath = "README.md", expectedOldLine = oursCommand, expectedNewLine = theirsCommand,
            oursOnlyLine = oursOnly, theirsOnlyLine = theirsOnly, expectedOursFile, expectedTheirsFile, manualFile, expectedMixedFile,
            formatPath, expectedFormatFile, fallbackPath, manualConfigFile,
            expectedJson = "{\"theme\":\"dark\",  \"fontSize\":14, \"scale\":1.0}\n", jsonPointer = "/theme",
            jsonConflictPath, jsonConflictPointer = "/plugins", secondJsonPointer = "/ui/theme", expectedConflictJson,
            pluginId = TextPluginId, initialTreeDigest = await TextTreeDigestAsync(source)
        };
        await File.WriteAllTextAsync(Path.Combine(root, "textrewind-ui.json"), JsonSerializer.Serialize(data, TextJson));
    }

    private static async Task<VersionId> SeedTextLegacyAsync(BackupConfig config, SourceId source)
    {
        var folder = config.SourceFolders.Single();
        var directory = Directory.CreateDirectory(Path.Combine(config.DestinationPath, "legacy")).FullName;
        const string name = "Notes_Full.zip";
        var archivePath = Path.Combine(directory, name);
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        await using (var output = archive.CreateEntry("README.md").Open())
            await output.WriteAsync("# Legacy notes\n"u8.ToArray());
        var entry = new LegacyHistoryEntrySnapshot(source, folder.Path, folder.DisplayName, name,
            new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), "Full", "旧版笔记", false, false, false, "", archivePath);
        var input = new LegacyHistoryMigrationInput(ConfigService.ConfigDirectory, new(config.Id),
            [new(source, folder.Path, folder.DisplayName, directory)], [entry]);
        var migration = await new LegacyHistoryMigrationService().MigrateAsync(input, async (version, token) =>
        {
            config.HistoryRepositoryBinding = new() { FormatVersion = version };
            var saved = await ConfigService.UpdateAndSaveAsync(c => c.BackupConfigs.Single(x => x.Id == config.Id)
                .HistoryRepositoryBinding = new() { FormatVersion = version }, cancellationToken: token);
            if (!saved.Success) throw new IOException(saved.ErrorMessage);
        });
        migration.Repository?.Dispose();
        if (!migration.IsReady) throw new IOException(migration.Diagnostic);
        return LegacyHistoryMigrationIdentityV1.Version(LegacyHistoryMigrationBuilder.OriginKey(input.ConfigId, entry));
    }
}
#endif
