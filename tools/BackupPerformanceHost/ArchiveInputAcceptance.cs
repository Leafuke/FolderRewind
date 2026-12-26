#if !FOLDERREWIND_BENCHMARK_ONLY
using System.Diagnostics;
using System.Text.Json;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using static FolderRewind.PerformanceHost.Program;

namespace FolderRewind.PerformanceHost;

// Inspect the actual contents, including empty paths and excluded files that also match append rules.
internal static class ArchiveInputAcceptance
{
    internal static async Task RunAsync(string sevenZip)
    {
        ConfigService.CurrentConfig.GlobalSettings.EnableNotices = false;
        var results = new List<object>();
        const string password = "isolated-archive-test";
        foreach (var whitelist in new[] { false, true })
        {
            var name = whitelist ? "encrypted-whitelist" : "blacklist";
            var source = Directory.CreateDirectory(Path.Combine(Root, name, "source")).FullName;
            var config = new BackupConfig { Name = name, DestinationPath = Path.Combine(Root, name, "archives"), IsEncrypted = whitelist };
            var folder = new ManagedFolder { Path = source, DisplayName = name };
            config.SourceFolders.Add(folder);
            config.Archive.Mode = BackupMode.Smart;
            config.Archive.MaxSmartBackupsPerFull = 0;
            config.Archive.FileTypeHandlingEnabled = true;
            config.Archive.FileTypeRules.Add(new() { Pattern = "*.bin", CompressionLevel = 0 });
            config.Archive.FileTypeRules.Add(new() { Pattern = "kept.*", CompressionLevel = 1 });
            config.Archive.AdditionalSevenZipArguments = "-bb0";
            if (whitelist)
            {
                config.Filters.BackupFilterMode = BackupFilterMode.Whitelist;
                config.Filters.BackupWhitelist.Add(new("kept.bin", PathFilterTarget.File));
                config.Filters.BackupWhitelist.Add(new("ordinary.txt", PathFilterTarget.File));
                EncryptionService.StorePassword(config.Id, password);
            }
            else
            {
                config.Filters.Blacklist.Add(new("excluded.bin", PathFilterTarget.File));
                Directory.CreateDirectory(Path.Combine(source, "empty"));
            }

            var kept = Path.Combine(source, "kept.bin");
            var ordinary = Path.Combine(source, "ordinary.txt");
            await File.WriteAllTextAsync(kept, "first");
            await File.WriteAllTextAsync(ordinary, "ordinary");
            await File.WriteAllTextAsync(Path.Combine(source, "excluded.bin"), "excluded");
            ConfigService.CurrentConfig.BackupConfigs.Add(config);
            if (!(await ConfigService.SaveAsync()).Success) throw new IOException("Could not persist archive fixture.");
            await CaptureAsync("full", ["kept.bin", "ordinary.txt"]);
            await File.AppendAllTextAsync(kept, "-changed");
            await CaptureAsync("rules-only", ["kept.bin"]);
            File.Delete(ordinary);
            await CaptureAsync("deletion", ["__FolderRewind_Internal/__DeletedOnly.marker"]);

            async Task CaptureAsync(string phase, string[] expected)
            {
                var previous = Directory.Exists(config.DestinationPath) ? Archives().ToHashSet() : [];
                var result = await BackupService.BackupFolderAsync(config, folder, BackupInvocationOptions.ForInternal());
                if (!result.IsSuccessful || !result.CreatedNewArchive)
                    throw new IOException($"Failed {name}/{phase}: {result.Outcome} " + string.Join("; ", BackupService.ActiveTasks.Select(t => t.ErrorMessage)));
                var archive = Archives().Except(previous).Single();
                var output = Path.Combine(Root, name, phase);
                var start = new ProcessStartInfo(sevenZip)
                {
                    ArgumentList = { "x", "-y", "-o" + output, archive },
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
                };
                if (whitelist) start.ArgumentList.Add("-p" + password);
                using var child = Process.Start(start) ?? throw new IOException("7-Zip could not start.");
                await child.StandardOutput.ReadToEndAsync();
                await child.WaitForExitAsync();
                var actual = Directory.GetFiles(output, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(output, file).Replace('\\', '/')).Order().ToArray();
                if (child.ExitCode != 0 || !actual.SequenceEqual(expected.Order())
                    || !whitelist && phase == "full" && !Directory.Exists(Path.Combine(output, "empty")))
                    throw new InvalidDataException($"Unexpected {name}/{phase} contents: " + string.Join(", ", actual));
                if (phase != "deletion")
                    foreach (var path in actual)
                        if (await File.ReadAllTextAsync(Path.Combine(output, path)) != await File.ReadAllTextAsync(Path.Combine(source, path)))
                            throw new InvalidDataException("Archived file content changed.");
                results.Add(new { name, phase, actual });
            }
            IEnumerable<string> Archives() => Directory.EnumerateFiles(config.DestinationPath, "*.7z", SearchOption.AllDirectories);
        }
        await File.WriteAllTextAsync(Path.Combine(Root, "archive-inputs.json"), JsonSerializer.Serialize(results));
    }
}
#endif
