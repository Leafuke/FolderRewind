#if NATIVE_ARTIFACT_ACCEPTANCE
using FolderRewind.History.Application;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

// 在独立 MSI 验收实例中走正式入口，第二次启动时验证副本清单和项目配置。
internal static class FolderCopyAcceptance
{
    internal static async Task<int> RunAsync(string root)
    {
        if (!AppRuntimeInfo.IsMsiDistribution || !Path.IsPathFullyQualified(root)
            || !File.Exists(Path.Combine(root, "folder-copy-acceptance.owner"))) return 2;
        Environment.SetEnvironmentVariable("FOLDERREWIND_TEST_DATA_ROOT", Path.Combine(root, "appdata"));
        var log = Path.Combine(root, "checks.log");
        try
        {
            ConfigService.Initialize();
            var source = Path.Combine(root, "source", "Minecraft");
            var parent = Path.Combine(root, "backup");
            var target = Path.Combine(parent, "Minecraft");
            var cover = Path.Combine(source, "icon.png");
            var note = Path.Combine(source, "options.txt");
            var output = Path.Combine(target, "options.txt");
            var settings = ConfigService.CurrentConfig;
            if (settings.BackupConfigs.Count == 0)
            {
                Directory.CreateDirectory(source);
                await File.WriteAllTextAsync(note, "first");
                await File.WriteAllBytesAsync(cover, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
                var config = new BackupConfig { Name = "文件夹副本验证", StorageMode = BackupStorageMode.FolderCopy, DestinationPath = parent };
                config.SourceFolders.Add(new ManagedFolder { Path = source, DisplayName = "显示名与目录不同" });
                await BackupSetupCoordinator.CommitAsync([config]);
                Check(config.SourceFolders.Single().CopyFolderName == "Minecraft" && config.DestinationPath == parent, "stable output slot");
                var first = await BackupService.BackupConfigAsync(config);
                Check(first.CopyChanged && first.IsSuccessful && !first.CreatedNewArchive && await File.ReadAllTextAsync(output) == "first", "first copy");
                foreach (var mode in new[] { BackupStorageMode.FolderCopy, BackupStorageMode.VersionHistory })
                {
                    var downstream = new BackupConfig { Name = "同槽来源", DestinationPath = Path.Combine(root, "second"), StorageMode = mode };
                    downstream.SourceFolders.Add(new ManagedFolder { Path = target });
                    Check(await BackupSetupCoordinator.ValidateNewProjectsAsync([downstream]) == I18n.GetString("Setup_PathOverlap"),
                        "reject existing copy as a source of " + mode);
                }
                var alternate = FolderCopyPresentation.NewProjectWithSameSources(config);
                var customCover = Path.Combine(root, "custom.png");
                File.Copy(cover, customCover);
                alternate.SourceFolders.Single().CoverImagePath = customCover;
                var copy = FolderCopyPresentation.NewProjectWithSameSources(alternate);
                Check(copy.StorageMode == BackupStorageMode.FolderCopy && copy.SourceFolders.Single().CoverImagePath == customCover,
                    "same-source copy project inherits explicit cover");
                alternate.Filters.Blacklist.Add(new PathFilterRule("scratch.bin", PathFilterTarget.File));
                alternate.SourceFolders[0].SourceScope = new() { Mode = BackupSourceScopeMode.Include, IncludePatterns = { "options.txt" } };
                var wizard = new ViewModels.BackupSetupViewModel();
                wizard.Initialize(new BackupSetupNavigationParameter(alternate, PreserveInputRules: true));
                await wizard.SaveForLaterAsync();
                var resumed = new ViewModels.BackupSetupViewModel();
                resumed.Initialize(null);
                resumed.Resume();
                Check(resumed.Draft.SourceFolders.Single().CoverImagePath == customCover, "resumed same-source draft retains explicit cover");
                Check(resumed.Draft.Filters.Blacklist.Any(r => r.Pattern == "scratch.bin")
                    && resumed.Draft.SourceFolders.Single().SourceScope.IncludePatterns.SequenceEqual(["options.txt"])
                    && resumed.Draft.SourceFolders.Single().SourceScope.Mode == BackupSourceScopeMode.Include, "resumed source boundaries");
            }
            else
            {
                var config = settings.BackupConfigs.Single();
                Check(config.StorageMode == BackupStorageMode.FolderCopy && config.SourceFolders.Single().CopyFolderName == "Minecraft", "persisted mode");
                var folder = config.SourceFolders.Single();
                Check(folder.CoverImagePath == string.Empty && folder.DefaultCoverImagePath == cover && File.Exists(folder.DefaultCoverImagePath),
                    "saved copy project with no configured cover resolves the source icon");
                var unchanged = await BackupService.BackupConfigAsync(config);
                Check(unchanged.Outcome == OperationOutcome.NoChanges && unchanged.CanStopForNoChanges, "unchanged after restart");
                await File.WriteAllTextAsync(note, "source was updated");
                var updated = await BackupService.BackupConfigAsync(config, BackupInvocationOptions.ForAutomatic());
                Check(updated.CopyChanged && updated.NextNoChangeCount(5) == 0 && await File.ReadAllTextAsync(output) == "source was updated", "automatic update");
                await File.WriteAllTextAsync(output, "external change");
                var verification = await BackupService.VerifyFolderCopyAsync(config);
                Check(verification.Outcome != OperationOutcome.NoChanges && await File.ReadAllTextAsync(output) == "external change", "verification preserves external edit");
                File.Delete(note);
                await BackupService.BackupConfigAsync(config);
                Check(await File.ReadAllTextAsync(output) == "external change", "source deletion keeps copy");
            }
            await NativeHistoryCoreGateway.InitializeAsync(settings, ConfigService.ConfigDirectory);
            Check(!Directory.Exists(Path.Combine(ConfigService.ConfigDirectory, "history")), "no history repository after warmup");
            return 0;
        }
        catch (Exception error)
        {
            await File.AppendAllTextAsync(log, error + Environment.NewLine + string.Join(Environment.NewLine, LogService.GetEntriesSnapshot().Select(LogService.FormatEntry)));
            return 1;
        }

        void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidDataException(name);
            File.AppendAllText(log, "PASS " + name + Environment.NewLine);
        }
    }
}
#endif
