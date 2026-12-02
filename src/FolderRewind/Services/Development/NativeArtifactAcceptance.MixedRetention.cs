#if NATIVE_ARTIFACT_ACCEPTANCE
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.Models;
using FolderRewind.Services.Plugins.V3;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private static async Task<int> RunMixedRetentionAsync(BackupConfig config, string root, string phase)
    {
        var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config);
        var source = config.SourceFolders.Single().Path;
        var policy = config.ArtifactTransformPolicy;
        using var limits = HistoryMaintenanceExecution.Enter();
        if (phase == "capture")
        {
            foreach (bool interrupt in new[] { false, true })
            {
                config.ArtifactTransformPolicy = null;
                config.Archive.Mode = BackupMode.Full;
                config.Archive.SkipIfUnchanged = false;
                await CaptureChangedAsync("ordinary-" + interrupt);
                var old = await LatestAsync();
                if (old.Kind != RepresentationKind.CoreFull) throw new InvalidDataException("Expected an ordinary full archive.");
                var oldPath = (await history.LocalReplicaCatalogStore.LoadAsync()).Value!.Entries.Single(e => e.RepresentationId == old.RepresentationId).Locator.AbsolutePath;
                config.ArtifactTransformPolicy = policy;
                config.Archive.Mode = BackupMode.Smart;
                await CaptureChangedAsync("native-base-" + interrupt);
                await CaptureChangedAsync("native-tip-" + interrupt);
                var tip = await LatestAsync();
                if (!NativePluginArtifactBackend.IsSupported(tip)) throw new InvalidDataException("Expected a Native restore point.");
                config.Archive.KeepCount = 1;
                using (var locked = interrupt ? new FileStream(oldPath, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
                {
                    await using var lease = await NativeHistoryConfigurationOperationGate.EnterHistoryAsync(history.ConfigId, default, maintenance: true);
                    var report = await NativeHistoryApplicationService.RunAutomaticCleanupAsync(config, new Progress<string>(), default);
                    if (report is null || File.Exists(oldPath) != interrupt || report.Sources.Sum(s => s.CreatedBytes) != 0
                        || !interrupt && report.HasWarnings || interrupt && !HistoryChainRewriteJournalStore.HasPending(history.Repository.Paths.LocalStateRoot))
                        throw new InvalidDataException(JsonSerializer.Serialize(report));
                }
                await RestoreAsync(tip, "capture-" + interrupt);
                if (interrupt) await File.WriteAllTextAsync(Path.Combine(root, "retained-fallback-path"), oldPath);
            }
        }
        else if (phase == "retention-recovery")
        {
            var oldPath = await File.ReadAllTextAsync(Path.Combine(root, "retained-fallback-path"));
            var tip = await LatestAsync();
            var id = new Plugin.Abstractions.ArtifactId(Guid.Parse(tip.RepresentationSpecificMetadata["artifactRootId"]));
            var store = NativeArtifactHostService.Store(config);
            string dependency;
            await using (var read = await store.OpenLazyAsync(id, default))
                dependency = store.PayloadPath(read.Nodes.First(n => n.ArtifactId != id));
            var journal = new HistoryChainRewriteJournalStore(history);
            var catalog = (await history.LocalReplicaCatalogStore.LoadAsync()).Value!;
            var registered = catalog.Entries.Single(e => e.RepresentationId == tip.RepresentationId);
            await history.LocalReplicaCatalogStore.SaveAsync(new(history.ConfigId, catalog.CatalogRevision + 1,
                catalog.Entries.Remove(registered)), catalog.CatalogRevision);
            try
            {
                async Task<IRepresentationEnvironment> Environment(System.Threading.CancellationToken token)
                    => await NativeHistoryApplicationService.BuildEnvironmentAsync(history, token);
                var engine = HistoryRepresentationRuntimeFactory.Create(config, history, new SevenZipHistoryArchiveBackend(config));
                await NativeArtifactRetention.CollectAsync(history,
                    new(history, engine, Environment, new FileSystemHistoryLocalPayloadStore()), store, 0, default);
                if (!File.Exists(registered.Locator.AbsolutePath) || !File.Exists(dependency))
                    throw new IOException("Orphan collection reclaimed an object required by the pending journal.");
                await CheckBlockedAsync();
            }
            finally
            {
                await history.LocalReplicaCatalogStore.SaveAsync(new(history.ConfigId, catalog.CatalogRevision + 2,
                    catalog.Entries), catalog.CatalogRevision + 1);
            }
            var ledgerPath = Path.Combine(store.Root, ".folderrewind", "artifact-ledger.v2.json");
            var ledgerBytes = await File.ReadAllBytesAsync(ledgerPath);
            try
            {
                var changed = System.Text.Json.Nodes.JsonNode.Parse(ledgerBytes)!.AsObject();
                var node = changed["artifacts"]!.AsArray().Select(n => n!.AsObject())
                    .Single(n => Guid.Parse(n["artifactId"]!["value"]!.GetValue<string>()) == id.Value);
                node["dependencies"]!.AsArray().Clear();
                await File.WriteAllTextAsync(ledgerPath, changed.ToJsonString());
                await CheckBlockedAsync();
            }
            finally { await File.WriteAllBytesAsync(ledgerPath, ledgerBytes); }
            foreach (var path in new[] { dependency, Path.Combine(Path.GetDirectoryName(dependency)!, "envelope.json") })
            {
                var original = await File.ReadAllBytesAsync(path);
                try
                {
                    File.Delete(path);
                    await CheckBlockedAsync();
                    var changed = original.ToArray();
                    changed[^1] ^= 1;
                    await File.WriteAllBytesAsync(path, changed);
                    await CheckBlockedAsync();
                }
                finally { await File.WriteAllBytesAsync(path, original); }
            }
            if (!await journal.RecoverAsync() || File.Exists(oldPath)) throw new IOException("Verified reclamation did not finish.");
            await RestoreAsync(tip, "recovered");
            async Task CheckBlockedAsync()
            {
                if (await journal.RecoverAsync() || !journal.WitnessVerificationFailed || !File.Exists(oldPath))
                    throw new IOException("Reclamation did not preserve its fallback.");
            }
        }
        else throw new ArgumentOutOfRangeException(nameof(phase));
        await File.WriteAllTextAsync(Path.Combine(root, "mixed-" + phase + "-result.json"), "{\"Success\":true}");
        return 0;

        async Task CaptureChangedAsync(string marker)
        {
            await File.WriteAllTextAsync(Path.Combine(source, "retention-fixture.txt"), marker);
            if (!(await BackupService.BackupConfigAsync(config)).CreatedNewArchive)
                throw new IOException("Capture failed at " + marker);
        }
        async Task<VersionRepresentation> LatestAsync()
        {
            var current = (await history.WorkspaceStore.LoadAsync()).Value!.SourceBaselines.Single().BaseVersionId;
            return (await history.Query.GetAllRepresentationsAsync()).Single(r => r.VersionId == current);
        }
        async Task RestoreAsync(VersionRepresentation version, string name)
        {
            var restored = Path.Combine(root, "restore-" + name);
            var engine = HistoryRepresentationRuntimeFactory.Create(config, history, new SevenZipHistoryArchiveBackend(config));
            await engine.MaterializeAsync(version.RepresentationId, await history.Query.GetAllRepresentationsAsync(),
                await NativeHistoryApplicationService.BuildEnvironmentAsync(history, default), MaterializationFidelity.Exact, restored);
            await VerifyCapturedTreeAsync(history, version, source, restored);
        }
    }
}
#endif
