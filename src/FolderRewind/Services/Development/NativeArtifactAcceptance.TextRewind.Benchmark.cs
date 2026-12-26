#if TEXTREWIND_ACCEPTANCE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private sealed record TextMeasurement(int Step, bool Checkpoint, double CaptureMs, long AddedStorageBytes,
        long RestoreDependencyBytes, double? RestoreMs, string? TreeDigest);

    private static async Task RunTextBenchmarkAsync(BackupConfig config, string root, TextRequest request)
    {
        if (request.Iterations is < 21 or > 30 || request.CheckpointInterval is not (0 or 5 or 20))
            throw new ArgumentOutOfRangeException(nameof(request));
        var source = config.SourceFolders.Single().Path;
        await CreateSmallTextCorpusAsync(source);
        if (request.CheckpointInterval > 0)
        {
            await InstallTextPackageAsync(request.Package, request.PackageSha256);
            await SetTextStorageAsync(config, PersistedArtifactTransformFailureBehavior.RequireTransform);
        }
        var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config);
        var measurements = new List<TextMeasurement>();
        for (var step = 0; step <= request.Iterations; step++)
        {
            if (step > 0) await MutateSmallTextCorpusAsync(source, step);
            var checkpoint = step > 0 && request.CheckpointInterval > 0 && step % request.CheckpointInterval == 0;
            var timer = Stopwatch.StartNew();
            var captured = await TextCaptureAsync(config, history, checkpoint);
            var captureMs = timer.Elapsed.TotalMilliseconds;
            if ((captured.Kind == RepresentationKind.PluginArtifact) != (request.CheckpointInterval > 0))
                throw new InvalidDataException("Benchmark used an unexpected representation.");
            var metadata = (await history.Query.GetVersionMetadataSnapshotsAsync(captured.VersionId))
                .Single(s => BackupSizeMetadata.IsCaptureStatistics(s.ProducerPluginId, s.SchemaId));
            var added = BackupSizeMetadata.ReadCapture(metadata).AddedStoredBytes ?? throw new InvalidDataException("No added storage evidence.");
            var graph = (await history.Query.GetAllRepresentationsAsync()).ToDictionary(r => r.RepresentationId);
            var required = BackupSizeMetadata.DependencyBytes(captured, graph) ?? throw new InvalidDataException("No dependency size evidence.");
            string? digest = null;
            double? restoreMs = null;
            if (step is 0 or 5 or 20 || step == request.Iterations)
            {
                var output = Path.Combine(root, $"restored-{step:D2}");
                timer.Restart();
                await MaterializeTextAsync(config, history, captured, output);
                restoreMs = timer.Elapsed.TotalMilliseconds;
                digest = await TextTreeDigestAsync(output);
                if (digest != await TextTreeDigestAsync(source)) throw new InvalidDataException("Benchmark restore differs from its source.");
            }
            measurements.Add(new(step, checkpoint, captureMs, added, required, restoreMs, digest));
            await File.WriteAllTextAsync(Path.Combine(root, "benchmark-results.json"), JsonSerializer.Serialize(new
            {
                FileCount = 1000, InitialBytes = 100_000_000, Seed = 7159, request.CheckpointInterval, request.Iterations,
                config.Archive.CompressionLevel, config.IsEncrypted, PackageSha256 = request.CheckpointInterval > 0 ? request.PackageSha256 : null,
                VerifiedRestoreSteps = measurements.Where(m => m.TreeDigest != null).Select(m => m.Step),
                TotalAddedStorageBytes = measurements.Sum(m => m.AddedStorageBytes), Rows = measurements
            }, TextJson));
        }
    }

    private static string CorpusFile(string source, int index) =>
        Path.Combine(source, $"module-{index % 20:D2}", $"notes-{index:D4}.md");

    private static async Task CreateSmallTextCorpusAsync(string source)
    {
        var random = new Random(7159);
        var buffer = new byte[100_000];
        for (var file = 0; file < 1000; file++)
        {
            var path = CorpusFile(source, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var offset = 0;
            while (offset < buffer.Length)
            {
                var line = Encoding.UTF8.GetBytes($"Module {file:D4}: documentation entry {random.Next(10000):D4}, setting {random.Next(100):D2}.\n");
                var count = Math.Min(line.Length, buffer.Length - offset);
                line.AsSpan(0, count).CopyTo(buffer.AsSpan(offset)); offset += count;
            }
            await File.WriteAllBytesAsync(path, buffer);
        }
    }

    private static async Task MutateSmallTextCorpusAsync(string source, int step)
    {
        var count = step is 10 or 20 ? 100 : 10;
        for (var i = 0; i < count; i++)
        {
            var path = CorpusFile(source, (step * 31 + i * 7) % 1000);
            await File.AppendAllTextAsync(path, $"\nUpdate {step:D2}/{i:D3}\n");
        }
        if (step == 3) await File.WriteAllTextAsync(Path.Combine(source, "temporary-note.txt"), "new file\n");
        if (step == 8) File.Delete(Path.Combine(source, "temporary-note.txt"));
    }
}
#endif
