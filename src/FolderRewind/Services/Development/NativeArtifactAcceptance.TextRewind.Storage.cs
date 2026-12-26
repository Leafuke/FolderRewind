#if TEXTREWIND_ACCEPTANCE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Services.Plugins.V3;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private static async Task RunTextStorageAsync(BackupConfig config, string root, TextRequest request)
    {
        var folder = config.SourceFolders.Single();
        var source = folder.Path;
        var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config);
        var store = NativeArtifactHostService.Store(config);
        var results = Path.Combine(root, "storage-results.json");
        var checks = new List<string>();
        if (File.Exists(results))
        {
            using var previous = JsonDocument.Parse(await File.ReadAllBytesAsync(results));
            checks.AddRange(previous.RootElement.GetProperty("checks").EnumerateArray().Select(c => c.GetString()!));
        }
        async Task Passed(string scenario)
        {
            checks.Add(scenario);
            await File.WriteAllTextAsync(results, JsonSerializer.Serialize(new
            {
                PreviewSha256 = request.BaselineSha256, FinalSha256 = request.PackageSha256, Encrypted = config.IsEncrypted, Checks = checks
            }, TextJson));
        }
        async Task Verify(VersionRepresentation version, string name, string expected)
        {
            var target = Path.Combine(root, "restored-" + name);
            await MaterializeTextAsync(config, history, version, target);
            if (await TextTreeDigestAsync(target) != expected) throw new InvalidDataException(name + " restore mismatch.");
        }
        static ArtifactId RootOf(VersionRepresentation version) => new(Guid.Parse(version.RepresentationSpecificMetadata["artifactRootId"]));

        var originalWitness = Path.Combine(root, "original-digest");
        if (request.Phase == "storage-seed")
        {
            await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "source version 1");
            await File.WriteAllBytesAsync(Path.Combine(source, "photo.bin"), [0, 1, 17, 0, 128, 255]);
            File.Copy(Path.Combine(source, "photo.bin"), Path.Combine(source, "same-bytes.bin"));
            await File.WriteAllBytesAsync(Path.Combine(source, "empty.txt"), []);
            await File.WriteAllTextAsync(Path.Combine(source, "delete.txt"), "delete me");
            Directory.CreateDirectory(Path.Combine(source, "empty-directory"));
            var digest = await TextTreeDigestAsync(source);
            await File.WriteAllTextAsync(originalWitness, digest);
            var beforePlugin = await TextCaptureAsync(config, history);
            if (beforePlugin.Kind != RepresentationKind.CoreFull) throw new InvalidDataException("Expected ordinary pre-plugin archive.");
            await InstallTextPackageAsync(request.BaselinePackage, request.BaselineSha256);
            await SetTextStorageAsync(config, PersistedArtifactTransformFailureBehavior.RequireTransform);
            var old = await TextCaptureAsync(config, history);
            if (old.Kind != RepresentationKind.PluginArtifact) throw new InvalidDataException("Preview package did not create Artifact storage.");
            await Verify(old, "preview", digest);
            await Passed("ordinary pre-install archive and byte-exact preview Full");
            return;
        }
        var original = await File.ReadAllTextAsync(originalWitness);
        var versions = await history.Query.GetAllRepresentationsAsync();
        var ordinary = versions.Single(v => v.Kind == RepresentationKind.CoreFull);
        var first = versions.Single(v => v.Kind == RepresentationKind.PluginArtifact);
        var plugin = new PluginId(TextPluginId);
        if (request.Phase == "storage-upgrade")
        {
            await InstallTextPackageAsync(request.Package, request.PackageSha256, allowRestart: true);
            await Passed("upgrade installed; activate and verify after process restart");
            return;
        }
        await PluginV3PackageService.InitializeAsync();
        if (request.Phase == "storage-reinstall")
        {
            var unavailable = await NativeHistoryApplicationService.PreviewVersionRestoreAsync(config, folder, first.VersionId, default);
            if (unavailable.Assessment.Readiness == HistoryReadiness.Ready) throw new InvalidDataException("Missing Materializer was reported ready.");
            var missing = await NativeHistoryApplicationService.RestoreVersionAsync(config, folder, first.VersionId, BackupService.RestoreMode.Clean, default);
            if (missing.Succeeded || await TextTreeDigestAsync(source) != original) throw new InvalidDataException("Unavailable provider changed the target.");
            await InstallTextPackageAsync(request.Package, request.PackageSha256, allowRestart: true);
            await Passed("missing provider protects target; compatible package reinstalled");
            return;
        }
        var active = PluginV3RuntimeService.Runtime.GetActiveManifest(plugin);
        if (active is null || !string.Equals(PluginV3PackageService.GetActivePackageSha256(plugin, active.Version), request.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The persisted install did not activate the expected package after restart.");
        if (request.Phase == "storage-uninstall")
        {
            await Verify(first, "upgrade", original);
            await Verify(ordinary, "preinstalled", original);
            var uninstall = await PluginV3PackageService.UninstallAsync(plugin, deleteData: false, confirmation: null);
            if (uninstall.Outcome is not (OperationOutcome.Success or OperationOutcome.SuccessWithWarnings))
                throw new IOException("Uninstall failed: " + uninstall.Diagnostic);
            await Passed("upgraded package restores previous native format and ordinary history; uninstall preserves data");
            return;
        }
        await Verify(first, "reinstall", original);
        await Passed("uninstall protects current target; reinstall restores preview history");

        var sid = new SourceId(Guid.Parse(folder.Id));
        var checkpoint = (await history.Query.GetAllCheckpointsAsync()).Single(c => c.VersionId == first.VersionId);
        var feature = await history.Branches.CreateFromCheckpointAsync(checkpoint.CheckpointId, "保留分支", sourceId: sid);
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "changed text content");
        await File.WriteAllTextAsync(Path.Combine(source, "extra.txt"), "new document");
        File.Delete(Path.Combine(source, "delete.txt"));
        var intermediate = await TextCaptureAsync(config, history);
        await Verify(intermediate, "smart", await TextTreeDigestAsync(source));
        await File.AppendAllTextAsync(Path.Combine(source, "notes.txt"), "\nmain tip");
        var mainTip = await TextCaptureAsync(config, history);
        var expectedMain = await TextTreeDigestAsync(source);
        var switched = await NativeHistoryApplicationService.CheckoutAsync(config, feature.BranchUpdate.UpdateId);
        if (!switched.Succeeded || await TextTreeDigestAsync(source) != original) throw new IOException("Branch checkout failed: " + switched.Diagnostic);
        await File.WriteAllTextAsync(Path.Combine(source, "branch.txt"), "feature-only content");
        var sideTip = await TextCaptureAsync(config, history);
        var expectedSide = await TextTreeDigestAsync(source);
        var ledger = await store.Ledger.LoadAsync();
        var mainIds = ArtifactLedgerValidator.BuildClosure(ledger, [RootOf(mainTip)]).Reachable;
        var sideIds = ArtifactLedgerValidator.BuildClosure(ledger, [RootOf(sideTip)]).Reachable;
        if (!mainIds.Intersect(sideIds).Any()) throw new InvalidDataException("Test branches have no shared data pack.");
        var intermediateNode = ledger.Artifacts.Single(n => n.ArtifactId == RootOf(intermediate));
        var deletion = new NativeArtifactVersionDeletion(history, store);
        var prepared = await deletion.PrepareAsync(intermediate.VersionId, intermediate.RepresentationId, store.PayloadPath(intermediateNode),
            config.DestinationPath, hideRecord: false, releaseVersion: true, default);
        var deleted = await deletion.CommitAsync(prepared, default);
        if (!deleted.Committed || deleted.RecoveryRequired) throw new IOException("Retention failed: " + deleted.Diagnostic);
        await Verify(mainTip, "retained-main", expectedMain);
        await Verify(sideTip, "retained-side", expectedSide);
        await Passed("Smart add/modify/delete and multi-branch shared pack survives release and collection");

        var previousIds = (await store.Ledger.LoadAsync()).Artifacts.Select(n => n.ArtifactId).ToHashSet();
        var standalone = await TextCaptureAsync(config, history, checkpoint: true);
        ledger = await store.Ledger.LoadAsync();
        var selfContained = ArtifactLedgerValidator.BuildClosure(ledger, [RootOf(standalone)]).Reachable;
        if (selfContained.Any(previousIds.Contains)) throw new InvalidDataException("Checkpoint retained a pre-existing node.");
        var offline = Directory.CreateDirectory(Path.Combine(root, "offline")).FullName;
        var moved = new List<(string Original, string Offline)>();
        var offlineSource = Path.Combine(offline, "source");
        Directory.Move(source, offlineSource);
        try
        {
            foreach (var node in ledger.Artifacts.Where(n => !selfContained.Contains(n.ArtifactId)))
            {
                var file = store.PayloadPath(node);
                if (!File.Exists(file)) continue;
                var isolated = Path.Combine(offline, node.ArtifactId.Value.ToString("N") + ".7z");
                File.Move(file, isolated); moved.Add((file, isolated));
            }
            await Verify(standalone, "offline-checkpoint", expectedSide);
        }
        finally
        {
            foreach (var file in moved) File.Move(file.Offline, file.Original);
            Directory.Move(offlineSource, source);
        }
        await Passed("explicit checkpoint restores with previous payloads and source offline");

        var published = (await history.Query.GetAllVersionsAsync()).Count;
        await File.WriteAllTextAsync(Path.Combine(source, "retry.txt"), "independent fallback content");
        Observation = phase =>
        {
            if (phase == "text-before-transform") throw new ArtifactCaptureTransformException("Isolated conversion fault.");
        };
        try
        {
            var rejected = await BackupService.BackupConfigAsync(config);
            if (rejected.IsSuccessful || (await history.Query.GetAllVersionsAsync()).Count != published)
                throw new InvalidDataException("Required conversion failure advanced History.");
            await SetTextStorageAsync(config, PersistedArtifactTransformFailureBehavior.KeepPrimaryWithWarnings);
            var unavailableCheckpoint = await CreateTextCheckpointAsync(config);
            if (unavailableCheckpoint.IsSuccessful || (await history.Query.GetAllVersionsAsync()).Count != published)
                throw new InvalidDataException("Explicit checkpoint silently fell back.");
            var fallback = await TextCaptureAsync(config, history);
            if (fallback.Kind != RepresentationKind.CoreFull) throw new InvalidDataException("Expected a verified independent fallback.");
            var fallbackVersion = await history.Query.GetVersionAsync(fallback.VersionId);
            if (fallbackVersion?.Diagnostics.Any(d => d.Code == "plugin.artifact_primary_kept") != true)
                throw new InvalidDataException("Fallback diagnostic is missing.");
            await Verify(fallback, "fallback", await TextTreeDigestAsync(source));
        }
        finally { Observation = null; }
        await Passed("required and explicit-checkpoint failure do not advance History; permitted fallback emits warning and restores");

        var damaged = store.PayloadPath(ledger.Artifacts.Single(n => n.ArtifactId == RootOf(standalone)));
        var preserved = Path.Combine(offline, "damaged-root.bin");
        var targetBefore = await TextTreeDigestAsync(source);
        async Task RequireProtectedTarget(string condition)
        {
            var failure = await NativeHistoryApplicationService.RestoreVersionAsync(config, folder, standalone.VersionId, BackupService.RestoreMode.Clean, default);
            if (failure.Succeeded || string.IsNullOrWhiteSpace(failure.Diagnostic) || targetBefore != await TextTreeDigestAsync(source))
                throw new InvalidDataException(condition + " was not diagnosed before restoring the target.");
        }
        File.Move(damaged, preserved);
        try
        {
            await RequireProtectedTarget("Missing payload");
            await File.WriteAllBytesAsync(damaged, [0, 1, 2, 3]);
            await RequireProtectedTarget("Damaged payload");
        }
        finally { File.Move(preserved, damaged, true); }
        var ledgerPath = Path.Combine(store.Root, ".folderrewind", "artifact-ledger.v2.json");
        var savedLedger = Path.Combine(offline, "original-ledger.json");
        File.Move(ledgerPath, savedLedger);
        try
        {
            await File.WriteAllTextAsync(ledgerPath, "{");
            await RequireProtectedTarget("Corrupt ledger");
        }
        finally { File.Move(savedLedger, ledgerPath, true); }
        await Verify(standalone, "after-corruption", expectedSide);
        await Passed("missing or damaged payload and corrupt ledger protect working files; recovered checkpoint remains exact");
    }

    private static async Task RunTextCrashAsync(BackupConfig config, string root, TextRequest request)
    {
        var source = config.SourceFolders.Single().Path;
        var firstPath = Path.Combine(root, "first-digest");
        var nextPath = Path.Combine(root, "next-digest");
        if (request.Phase == "crash-seed")
        {
            await InstallTextPackageAsync(request.Package, request.PackageSha256);
            await SetTextStorageAsync(config, PersistedArtifactTransformFailureBehavior.RequireTransform);
            await File.WriteAllTextAsync(Path.Combine(source, "stable.txt"), "preserve these bytes");
            var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config);
            await TextCaptureAsync(config, runtime);
            await File.WriteAllTextAsync(firstPath, await TextTreeDigestAsync(source));
            return;
        }
        await PluginV3PackageService.InitializeAsync();
        var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config);
        if (request.Phase == "crash-capture")
        {
            if (string.IsNullOrWhiteSpace(request.CrashAt)) throw new InvalidDataException("Missing crash point.");
            await File.WriteAllTextAsync(Path.Combine(source, "changed.txt"), "survives committed capture");
            await File.WriteAllTextAsync(nextPath, await TextTreeDigestAsync(source));
            Observation = stage =>
            {
                if (stage != request.CrashAt) return;
                File.WriteAllText(Path.Combine(root, "crash-reached"), stage);
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            };
            await TextCaptureAsync(config, history);
            throw new InvalidDataException("Expected crash point was not reached.");
        }
        // Use the ordinary startup path so the History journal replays the replica catalog
        // and workspace as well as reconciling the pending native Artifact transaction.
        var restoreService = await NativeHistoryApplicationService.CreateRestoreServiceAsync(config);
        await restoreService.RecoverIncompleteAsync();
        var expectedFirst = await File.ReadAllTextAsync(firstPath);
        var expectedNext = await File.ReadAllTextAsync(nextPath);
        var representations = await history.Query.GetAllRepresentationsAsync();
        var published = request.CrashAt is "HistoryPackCommitted:after" or "LocalStateApplied:after";
        if (representations.Count != (published ? 2 : 1))
            throw new InvalidDataException("Recovered history does not match its durable commit boundary.");
        var recovered = new List<string>();
        foreach (var version in representations)
        {
            var target = Path.Combine(root, "recovered-" + version.VersionId);
            await MaterializeTextAsync(config, history, version, target);
            recovered.Add(await TextTreeDigestAsync(target));
        }
        var expected = published ? new[] { expectedFirst, expectedNext } : new[] { expectedFirst };
        if (!recovered.ToHashSet(StringComparer.Ordinal).SetEquals(expected)
            || NativeArtifactHostService.Store(config).Pending().Count != 0)
            throw new InvalidDataException("Crash recovery lost committed bytes or left an unresolved intent.");
        await File.WriteAllTextAsync(Path.Combine(root, "crash-results.json"), JsonSerializer.Serialize(new { request.CrashAt, Recovered = recovered }, TextJson));
    }
}
#endif
