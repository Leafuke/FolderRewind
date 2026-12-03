using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Interop;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static partial class NativeHistoryApplicationService
{
    internal static bool IsInteropWorld(BackupConfig config) =>
        config.Kind.OwnerId == "com.folderrewind.minerewind" && config.Kind.KindId == "minecraft-saves";

    private static string GuardDomain() => MinecraftInteropService.Current?.DomainId ?? new Guid(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(ConfigService.ConfigDirectory).ToUpperInvariant()))
            .AsSpan(0, 16)).ToString("D");

    private static bool IsLocalTarget(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return true;
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return false;
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full[4..];
        return !full.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Network;
    }

    internal static MinecraftTargetGuard? AcquireInteropGuard(BackupConfig config, Guid id, IReadOnlyList<string> roots, bool readOnly = false)
    {
        if (roots.Count == 0 || !IsInteropWorld(config) && !Directory.Exists(MinecraftInteropService.GuardDirectory))
            return null;
        // Remote filesystems are outside the local interoperability contract. Local aliases are resolved by the guard.
        var local = roots.Where(IsLocalTarget).ToArray();
        if (local.Length != roots.Count && IsInteropWorld(config)) throw new IOException(I18n.GetString("Interop_TargetRecoveryBlocked"));
        return local.Length == 0 ? null : MinecraftTargetGuard.Acquire(MinecraftInteropService.GuardDirectory, GuardDomain(), id, local, readOnly);
    }

    private static HistoryRestoreTargetAdmission? AdmitInteropDestination(BackupConfig config,
        IReadOnlyList<HistoryRestoreSourceBinding> bindings)
    {
        var paths = bindings.Select(s => s.TargetDirectory).ToArray();
        var outer = NativeHistoryRestoreOrchestrator.Current?.Guard;
        var guard = outer ?? AcquireInteropGuard(config, Guid.NewGuid(), paths);
        if (guard is null) return null;
        try
        {
            var localBindings = bindings.Where(b => IsLocalTarget(b.TargetDirectory)).ToArray();
            if (!guard.Covers(localBindings.Select(b => b.TargetDirectory))) throw new IOException(I18n.GetString("Interop_TargetRecoveryBlocked"));
            var sources = localBindings.Select(binding =>
            {
                var target = MinecraftTargetGuard.Canonical(binding.TargetDirectory);
                return new HistoryGuardedSource(binding.SourceId, target, binding.Boundary.Fingerprint,
                    WindowsRestoreFileSystem.Identity(Path.GetDirectoryName(target)!),
                    WindowsRestoreFileSystem.TryIdentity(target));
            }).ToArray();
            return new(guard, outer is not null, new(guard.Identity, config.Kind.OwnerId, config.Kind.KindId, sources));
        }
        catch { if (outer is null) guard.Release(); throw; }
    }

    internal static void AttachInteropReplay(BackupConfig config, HistoryRuntime runtime)
    {
        runtime.AdmitRestoreReplay = (journal, immediate, ct) => AdmitInteropReplayAsync(config, runtime, journal, immediate, ct);
    }

    private static async Task<HistoryRestoreReplayAdmission?> AdmitInteropReplayAsync(BackupConfig config, HistoryRuntime runtime,
        HistoryRestoreTransactionJournal journal, HistoryRestoreTargetAdmission? immediate, CancellationToken token)
    {
        if (journal.FileSystemPlan is null && journal.RollbackSnapshots.IsEmpty && journal.InteropGuard is null)
            return null; // Abandoned preparation only has staging cleanup.
        var proof = journal.InteropGuard;
        var message = I18n.GetString("Interop_TargetRecoveryBlocked");
        if (proof is not null && (proof.KindOwner != config.Kind.OwnerId || proof.Kind != config.Kind.KindId
            || proof.Claim is null || proof.Claim.OperationId == Guid.Empty || proof.Sources is not { Length: > 0 }))
            throw new IOException(message);
        var locations = journal.Workspaces.IsDefaultOrEmpty
            ? journal.RollbackSnapshots.Select(s => (s.SourceId, s.TargetDirectory)).ToArray()
            : journal.Workspaces.Select(s => (s.Location.SourceId, s.Location.Target)).ToArray();
        if (locations.Length == 0 && proof is not null) locations = proof.Sources.Select(s => (s.Source, s.Target)).ToArray();
        if (!IsInteropWorld(config)) locations = locations.Where(s => IsLocalTarget(s.Item2)).ToArray();
        if (locations.Length == 0 && proof is null) return null;
        var paths = locations.Select(s => MinecraftTargetGuard.Canonical(s.Item2)).ToArray();
        if (proof is not null && (locations.Length != proof.Sources.Length ||
            locations.Any(l => !proof.Sources.Any(s => s.Source == l.Item1 && string.Equals(s.Target,
                MinecraftTargetGuard.Canonical(l.Item2), StringComparison.OrdinalIgnoreCase)))))
            throw new IOException(message);
        if (immediate?.Transaction == journal.TransactionId && proof is not null && proof.Claim.OperationId == immediate.Evidence?.Claim.OperationId &&
            immediate.Guard.Covers(paths))
        {
            // Immediate rollback retains its outer lease; verify the original world's read-only callback again.
            if (journal.StoppedSource is null) await NativeHistoryRestoreOrchestrator.RevalidateMutationSafetyAsync(token).ConfigureAwait(false);
            return new(new(immediate.Guard, borrowed: true), []);
        }

        var guard = proof is not null ? MinecraftTargetGuard.AcquireForReplay(MinecraftInteropService.GuardDirectory, proof.Claim)
            : IsInteropWorld(config) || Directory.Exists(MinecraftInteropService.GuardDirectory)
                ? MinecraftTargetGuard.AcquireLegacyRecovery(MinecraftInteropService.GuardDirectory, GuardDomain(), journal.TransactionId.Value, paths)
                : null;
        if (guard is null) return null;
        var admission = new HistoryRestoreTargetAdmission(guard, borrowed: false);
        var stopped = new List<IAsyncDisposable>();
        // Existing evidence already represents a potentially interrupted write. A failed observation must retain its marker.
        if (proof is not null) admission.Starting();
        try
        {
            if (!guard.Covers(paths)) throw new IOException(message);
            var sourceList = PluginV3ModelMapper.ToSnapshot(config);
            foreach (var (source, journalPath) in locations)
            {
                var actual = MinecraftTargetGuard.Canonical(journalPath);
                var prior = proof?.Sources.Single(s => s.Source == source);
                var location = journal.Workspaces.IsDefault ? null :
                    journal.Workspaces.SingleOrDefault(s => s.Location.SourceId == source)?.Location;
                // The immutable native plan verifies every legitimate moved/published successor. Legacy in-place
                // rollback has no such evidence and must retain its original root and parent identities.
                var parent = prior?.ParentIdentity ?? location?.ParentIdentity;
                if (parent is not null && WindowsRestoreFileSystem.TryIdentity(Path.GetDirectoryName(actual)!) != parent)
                    throw new IOException(message);
                if (prior is not null && journal.FileSystemPlan is null && WindowsRestoreFileSystem.TryIdentity(actual) != prior.TargetIdentity)
                    throw new IOException(message);
                if (!IsInteropWorld(config) || journal.StoppedSource is not null) continue;
                var folder = config.SourceFolders.SingleOrDefault(f => Source(f) == source) ?? throw new IOException(message);
                var binding = await BindingAsync(config, folder, token).ConfigureAwait(false);
                var originalRoot = prior?.TargetIdentity ?? location?.TargetIdentity;
                var actualRoot = WindowsRestoreFileSystem.TryIdentity(actual);
                if (actualRoot is not { Directory: true } || parent is null ||
                    !string.Equals(MinecraftTargetGuard.Canonical(binding.TargetDirectory), actual, StringComparison.OrdinalIgnoreCase) ||
                    prior is not null && prior.Boundary != binding.Boundary.Fingerprint)
                    throw new IOException(message);
                if (actualRoot != originalRoot)
                {
                    var expectedPlan = Path.Combine(new HistoryRestoreTransactionJournalStore(runtime, new FileSystemHistoryRestoreMutationBackend())
                        .TransactionDirectory(journal.TransactionId), "restore-plan.json");
                    if (journal.FileSystemPlan is not { } manifest || !string.Equals(Path.GetFullPath(manifest.Path), expectedPlan, StringComparison.OrdinalIgnoreCase))
                        throw new IOException(message);
                    var plan = HistoryRestoreFileSystemPlanStore.Load(manifest, journal.TransactionId);
                    if (!plan.Actions.Any(a => a.Source == source && a.Identity == actualRoot &&
                        string.Equals(a.To, actual, StringComparison.OrdinalIgnoreCase))) throw new IOException(message);
                }
                stopped.Add(await HistoryStoppedSourceProtection.AcquireAsync(PluginV3RuntimeService.Runtime, Guid.NewGuid(),
                    sourceList, binding, StoppedSourceOperation.Replay, token,
                    new DirectoryObjectIdentity(actualRoot.Volume, actualRoot.Low, actualRoot.High, true)).ConfigureAwait(false));
            }
            // An old journal originally had no shared marker. Its recovery can be abandoned safely before writes;
            // journal validation/rollback failures must not permit a different writer to treat it as settled.
            admission.Starting();
            return new(admission, stopped);
        }
        catch
        {
            await new HistoryRestoreReplayAdmission(admission, stopped).DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
