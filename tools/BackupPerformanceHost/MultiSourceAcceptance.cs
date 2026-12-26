#if !FOLDERREWIND_BENCHMARK_ONLY
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Services;
using static FolderRewind.PerformanceHost.Program;

namespace FolderRewind.PerformanceHost;

public partial class BenchApplication
{
    // One process per sample keeps the high-water mark and the isolated configuration independent.
    // BackupPerformanceHost.exe <new-root> 4 Balanced multi-source <1..500> <one|all>
    private static async Task RunMultiSourceAsync(int count, bool all, string sevenZip)
    {
        ConfigService.CurrentConfig.GlobalSettings.EnableNotices = false;
        ConfigService.CurrentConfig.GlobalSettings.FileSizeWarningThresholdKB = 0;
        var config = new BackupConfig { Name = "multi-source", DestinationPath = Path.Combine(Root, "archives") };
        config.Archive.Mode = BackupMode.Full;
        config.Archive.CompressionLevel = 1;
        config.Archive.BackupVerificationLevel = Policy == "Strict"
            ? BackupArchiveVerificationLevel.Strict : BackupArchiveVerificationLevel.Balanced;
        var contents = new Dictionary<SourceId, string>();
        for (int index = 1; index <= count; index++)
        {
            var id = new Guid(index, 0, 0, new byte[8]);
            var name = $"source-{index:D4}";
            var directory = Directory.CreateDirectory(Path.Combine(Root, "inputs", name));
            var data = $"synthetic input {index:D4}";
            contents.Add(new SourceId(id), data);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "data.txt"), data);
            config.SourceFolders.Add(new ManagedFolder { Id = id.ToString("D"), Path = directory.FullName, DisplayName = name });
        }
        ConfigService.CurrentConfig.BackupConfigs.Add(config);
        if (!(await ConfigService.SaveAsync()).Success) throw new IOException("Could not save test project.");
        var selected = config.SourceFolders[^1];
        var initialAllocation = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        var result = all
            ? await BackupService.BackupConfigAsync(config, BackupInvocationOptions.ForInternal())
            : await BackupService.BackupFolderAsync(config, selected, BackupInvocationOptions.ForInternal());
        if (!result.IsSuccessful || !result.CreatedNewArchive)
            throw new InvalidOperationException("Multi-source backup failed: " + result.Outcome);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - initialAllocation;
        using var process = Process.GetCurrentProcess();
        var peakWorkingSetBytes = process.PeakWorkingSet64;
        var summaries = HistoryOperationDiagnostics.GetRecent();
        var diagnostics = summaries.Single(s => s.Operation == "backup");
        var host = summaries.Single(s => s.InclusivePhases.ContainsKey("backup-coordination-prepare"));
        if (diagnostics.Counters.GetValueOrDefault("backup-configured-sources") != count)
            throw new InvalidDataException("Preflight did not check every configured source.");
        if (diagnostics.Counters.GetValueOrDefault("backup-capture-contexts") != (all ? count : 1)
            || diagnostics.Counters.GetValueOrDefault("runtime-config-clones") != 1
            || diagnostics.Counters.GetValueOrDefault("runtime-config-cloned-folders") != count
            || diagnostics.Counters.GetValueOrDefault("plugin-config-snapshots") != 1
            || diagnostics.Counters.GetValueOrDefault("plugin-config-snapshot-folders") != count)
            throw new InvalidDataException("Source planning repeated a whole-project projection or retained an unrelated capture context.");
        var history = NativeHistoryCoreGateway.GetRequiredRuntime(config.Id);
        var versions = await history.Query.GetAllVersionsAsync();
        var expected = all ? contents.Keys.ToHashSet() : [new SourceId(Guid.Parse(selected.Id))];
        if (versions.Count != expected.Count || !expected.SetEquals(versions.Select(v => v.SourceId))
            || versions.Select(v => v.CreatedByRunId).Distinct().Count() != 1 || !await PayloadsIntactAsync(config))
            throw new InvalidDataException("Unexpected committed history or payloads.");
        var replicas = (await history.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries.ToDictionary(r => r.RepresentationId);
        var representations = (await history.Query.GetAllRepresentationsAsync()).ToDictionary(r => r.VersionId);
        foreach (var version in versions)
        {
            var path = replicas[representations[version.VersionId].RepresentationId].Locator.AbsolutePath!;
            await VerifyExtractedTextAsync(sevenZip, path, "data.txt", contents[version.SourceId]);
        }

        await File.WriteAllTextAsync(Path.Combine(Root, "multi-source.json"), JsonSerializer.Serialize(new
        {
            count, all, Policy, elapsed, allocatedBytes, peakWorkingSetBytes,
            inputSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", contents.Values)))),
            timing = BackupTimingService.GetRecent(config.Id).Single(), host, diagnostics,
            versions = versions.OrderBy(v => v.SourceId.Value).Select(v => new { v.SourceId, v.EffectiveSourceBoundaryFingerprint })
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task VerifyExtractedTextAsync(string sevenZip, string path, string file, string expected)
    {
        var start = new ProcessStartInfo(sevenZip)
        {
            ArgumentList = { "x", "-so", path, file },
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        };
        using var child = Process.Start(start) ?? throw new IOException("Could not start 7-Zip.");
        var actual = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();
        if (child.ExitCode != 0 || actual != expected) throw new InvalidDataException("Extracted payload differs from its source.");
    }
}
#endif
