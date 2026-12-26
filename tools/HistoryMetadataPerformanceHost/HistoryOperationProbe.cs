using System.Security.Cryptography;
using System.Text.Json;
using FolderRewind.History.Application;
using FolderRewind.History.Capture;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using FolderRewind.Services;

// <output> --commit <existing packs> <new sources> or <output> --replay <jobs>.
// Identical synthetic history on each run. Setup, pack loading for Replay and checks are outside timing.
internal static class HistoryOperationProbe
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static Guid Id(int kind, int ordinal) => new(ordinal, (short)kind, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    internal static async Task MeasureAsync(string output, int count, int? sources)
    {
        if (count is < 2 or > 5000 || sources is < 1 or > 500) throw new ArgumentOutOfRangeException();
        var root = Directory.CreateDirectory(Path.Combine(output, "run-" + Guid.NewGuid().ToString("N"))).FullName;
        var config = new HistoryConfigId("operation-probe");
        var paths = new HistoryRepositoryPaths(Path.Combine(root, "repository"));
        var codec = new HistoryPackCodec();
        var snapshots = new List<object>();
        var workspace = new HistoryWorkspace(config, 0, []);
        var provenance = HistoryProvenance.Native("fixture");
        var target = new CloudJobTarget("fixture", "profile", "binding", "fixture:backup", config.Value);
        var jobs = new List<HistoryCloudJob>();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        IEnumerable<ReadOnlyMemory<byte>> Seed(HistoryRuntime history, string? admission)
        {
            var source = new SourceId(Id(1, 0));
            for (int i = 0; i < count; i++)
            {
                var time = Start.AddSeconds(i);
                var runId = new RunId(Id(2, i));
                var version = new SourceVersion(new(Id(3, i)), config, source, [], time, runId, CaptureScope.FullSource,
                    CaptureOutcome.Captured, [], new("source", @"C:\fixture"), null, provenance);
                var rep = new VersionRepresentation(new(Id(4, i)), version.VersionId, RepresentationKind.CoreFull,
                    "fixture", [], MaterializationFidelity.Exact, null, null, null);
                var run = new BackupRun(runId, config, time, time, BackupInvocationKind.Manual, BackupRunOutcome.Completed,
                    [new BackupRunSourceResult(source, BackupRunSourceOutcome.Captured, version.VersionId, [])], []);
                var pack = new HistoryCommitPack(new(Id(5, i)), new(Id(6, i)), time,
                    [codec.CreateObject(version), codec.CreateObject(rep), codec.CreateObject(run)]);
                if (admission is not null)
                {
                    history.Repository.Journals.Save(new(pack.TransactionId, pack.PackId, HistoryTransactionPhase.Complete, [], []));
                    jobs.Add(new(Id(7, i).ToString("N"), config.Value, admission, pack.PackId, pack.TransactionId, target,
                        [rep.RepresentationId], [], CloudJobPhase.Succeeded, CloudProtectionDisposition.Released, 1, time, "", time, true));
                }
                var bytes = codec.Encode(pack);
                digest.AppendData(bytes);
                yield return bytes;
            }
        }

        await using (var seed = new HistoryRuntime(new FileHistoryRepository(config, paths)))
        {
            await seed.InitializeReadableAsync();
            await seed.WorkspaceStore.SaveAsync(workspace, HistoryWorkspaceStore.MissingRevision);
            await seed.LocalReplicaCatalogStore.SaveAsync(new(config, 0, []), LocalReplicaCatalogStore.MissingRevision);
            if (sources is null) seed.CloudJobs.ConfigureAdmission(target);
            await seed.Repository.ImportAsync(Seed(seed, seed.CloudJobs.Read().Admissions.SingleOrDefault()?.Id));
        }
        await using var runtime = new HistoryRuntime(new FileHistoryRepository(config, paths));
        await Measure("reopen", () => runtime.InitializeReadableAsync());
        if (sources is { } size)
        {
            var captures = Enumerable.Range(0, size).Select(i => Capture(root, i)).ToArray();
            var snapshot = new HistoryConfigSnapshot(config, captures.Select(c =>
                new HistoryConfigSourceSnapshot(c.SourceId, new("source", root))));
            var request = new HistoryCommitRequest(snapshot, new(RunId.New(), Start, Start, BackupInvocationKind.Manual, provenance),
                workspace, captures, affectedSourceIds: captures.Select(c => c.SourceId));
            HistoryCommitBatch? batch = null;
            await Measure("commit", async () => batch = await runtime.Commit.CommitAsync(request));
            if (batch!.NewVersions.Length != size || batch.NewBranchUpdates.Length != size || !batch.IndexRefreshSucceeded
                || (await runtime.Query.GetAllVersionsAsync()).Count != count + size)
                throw new InvalidDataException("Unexpected batch facts.");
        }
        else
        {
            var packs = await runtime.Repository.ReadAllPacksAsync();
            await using var gate = await runtime.MutationGate.EnterAsync();
            var journal = runtime.CloudJobs;
            var initial = journal.Read();
            foreach (var gaps in new[] { false, true })
            {
                // Only seed our new fixture. Production Replay must preserve every existing JobId.
                var saved = initial with { Jobs = gaps ? [.. jobs.Skip(1).Take(count - 2)] : [.. jobs] };
                await File.WriteAllBytesAsync(journal.JournalPath, JsonSerializer.SerializeToUtf8Bytes(saved));
                await Measure(gaps ? "recover-endpoints" : "no-gaps", () => { journal.Replay(packs); return Task.CompletedTask; });
                var actual = journal.Read().Jobs.ToDictionary(j => j.PackId);
                if (actual.Count != count || saved.Jobs.Any(j => actual[j.PackId].JobId != j.JobId)
                    || jobs.Any(j => !actual[j.PackId].Representations.SequenceEqual(j.Representations))
                    || actual.Values.Count(j => j.Protection == CloudProtectionDisposition.Held) != (gaps ? 2 : 0))
                    throw new InvalidDataException("Replay lost evidence or created duplicate jobs.");
            }
        }
        var result = JsonSerializer.Serialize(new { count, sources, packSha256 = Convert.ToHexString(digest.GetHashAndReset()), snapshots });
        await File.WriteAllTextAsync(Path.Combine(root, "operations.json"), result);
        Console.WriteLine(result);

        async Task Measure(string stage, Func<Task> action)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            var diagnostic = HistoryOperationDiagnostics.Begin(stage);
            using (diagnostic) await action();
            snapshots.Add(new { stage, allocated = GC.GetTotalAllocatedBytes(true) - before,
                elapsedMs = diagnostic.Summary!.Elapsed.TotalMilliseconds, diagnostic.Summary.Counters });
        }
    }

    private static SourceCaptureResult Capture(string root, int i)
    {
        var file = Path.Combine(root, $"source-{i}.fixture");
        File.WriteAllBytes(file, [42]);
        var id = new RepresentationId(Id(8, i));
        return new(new(Id(9, i)), SourceCaptureOutcome.Captured, CaptureScope.FullSource, "fixture", null,
            new(id, RepresentationKind.CoreFull, "fixture", [], MaterializationFidelity.Exact, null, "fixture", null),
            new(LocalReplicaId.New(), id, LocalReplicaLocator.ControlledAbsolute(file), CapturePayloadState.VerifiedFinal, Start),
            new(file, CapturePayloadState.VerifiedFinal, 1, null), 0, null, null, []);
    }
}
