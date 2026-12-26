using FolderRewind.Interop;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FolderRewind.Tests.KnotLink;

[TestClass]
public sealed class MinecraftTargetAdmissionTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fr-guard-" + Guid.NewGuid().ToString("N"));
    private readonly string _domain = Guid.NewGuid().ToString("D");
    [TestCleanup] public void Cleanup()
    {
        var junction = Path.Combine(_root, "redirected");
        if (Directory.Exists(junction)) Directory.Delete(junction);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void AnUncertainWriteOutlivesItsProcessAndRejectsAnotherDomainOrAncestor()
    {
        var guards = Path.Combine(_root, "guards");
        var saves = Directory.CreateDirectory(Path.Combine(_root, "saves")).FullName;
        var world = Directory.CreateDirectory(Path.Combine(saves, "World")).FullName;
        var op = Guid.NewGuid();
        var active = MinecraftTargetGuard.Acquire(guards, _domain, op, [world]);
        try
        {
            Assert.IsFalse(MinecraftTargetGuard.TryFinishHandoff(guards, _domain, op, [world]));
            active.Detach();
            Assert.ThrowsExactly<InteropError>(() => MinecraftTargetGuard.Acquire(guards, Guid.NewGuid().ToString("D"),
                Guid.NewGuid(), [saves]));
            Assert.IsFalse(MinecraftTargetGuard.TryFinishHandoff(guards, Guid.NewGuid().ToString("D"), op, [world]));
            Assert.IsFalse(MinecraftTargetGuard.TryFinishHandoff(guards, _domain, op, [saves]));
            var resumed = MinecraftTargetGuard.AcquireForReplay(guards, active.Identity);
            resumed.Release();
            MinecraftTargetGuard.Acquire(guards, _domain, Guid.NewGuid(), [saves]).Release();
        }
        finally { active.Detach(); }
    }

    [TestMethod]
    public void JunctionAndDosPublicationRootConflictAcrossProducts()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Junction fixture requires Windows.");
        var guards = Directory.CreateDirectory(Path.Combine(_root, "guards")).FullName;
        var saves = Directory.CreateDirectory(Path.Combine(_root, "saves")).FullName;
        var world = Directory.CreateDirectory(Path.Combine(saves, "World")).FullName;
        var link = Path.Combine(_root, "redirected");
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "/d", "/c", "mklink", "/J", link, saves }) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode);
        var real = MinecraftTargetGuard.Canonical(Path.Combine(link, "World"));
        Assert.IsFalse(real.StartsWith(@"\\?\", StringComparison.Ordinal));
        Assert.IsTrue(string.Equals(Path.GetFullPath(world), real, StringComparison.OrdinalIgnoreCase));
        var id = Guid.NewGuid().ToString("D");
        var peer = new System.Text.Json.Nodes.JsonObject
        {
            ["format"] = 1, ["domainId"] = Guid.NewGuid().ToString("D"), ["product"] = "minebackup",
            ["operationId"] = id, ["roots"] = new System.Text.Json.Nodes.JsonArray(link)
        };
        File.WriteAllText(Path.Combine(guards, id + ".json"), peer.ToJsonString());
        Assert.ThrowsExactly<InteropError>(() => MinecraftTargetGuard.Acquire(guards, _domain, Guid.NewGuid(), [world]));
    }

    [TestMethod]
    public void HandoffRequiresTheSamePublishedDirectoryObject()
    {
        var guards = Path.Combine(_root, "guards");
        var world = Directory.CreateDirectory(Path.Combine(_root, "World")).FullName;
        var old = Path.Combine(_root, "moved-world");
        var operation = Guid.NewGuid();
        var guard = MinecraftTargetGuard.Acquire(guards, _domain, operation, [world]);
        try
        {
            guard.PrepareOpen(world);
            guard.Detach();
            Directory.Move(world, old);
            Directory.CreateDirectory(world);
            Assert.IsFalse(MinecraftTargetGuard.TryFinishHandoff(guards, _domain, operation, [world]));
            Directory.Delete(world);
            Directory.Move(old, world);
            Assert.IsTrue(MinecraftTargetGuard.TryFinishHandoff(guards, _domain, operation, [world]));
        }
        finally { guard.Detach(); }
    }

    [TestMethod]
    public void OnlyAbandonedReadMarkersCanBeRetiredWithoutRecovery()
    {
        var guards = Path.Combine(_root, "guards");
        var world = Directory.CreateDirectory(Path.Combine(_root, "World")).FullName;
        var read = MinecraftTargetGuard.Acquire(guards, _domain, Guid.NewGuid(), [world], readOnly: true);
        try
        {
            MinecraftTargetGuard.Acquire(guards, _domain, Guid.NewGuid(), [world], readOnly: true).Release();
            Assert.ThrowsExactly<InteropError>(() => MinecraftTargetGuard.Acquire(guards, _domain, Guid.NewGuid(), [world]));
            read.Detach();
            MinecraftTargetGuard.Acquire(guards, _domain, Guid.NewGuid(), [world]).Release();
        }
        finally { read.Detach(); }
    }

    [TestMethod]
    public void StatusInspectionDoesNotReconcileActiveOperations()
    {
        var id = Guid.NewGuid().ToString("D");
        Assert.IsEmpty(MinecraftReceiptQuery.Read(_root, ""));
        Assert.IsFalse(Directory.Exists(_root));
        using var store = new MinecraftReceipts(_root);
        store.Reserve(id, new() { ["kind"] = "restore" }, () => new()
        {
            ["operationId"] = id, ["kind"] = "restore", ["state"] = "running", ["rev"] = 1L
        });
        Assert.AreEqual("running", MinecraftReceiptQuery.Read(_root, id[..8]).Single().Required("state"));
        Assert.AreEqual("running", store.Get(id).Required("state"));
        Assert.ThrowsExactly<ArgumentException>(() => MinecraftReceiptQuery.Read(_root, "%"));
    }

    [TestMethod]
    public async Task RecoveryReopensThePersistedTransactionScopeBeforeTouchingItsWorld()
    {
        await using var fixture = new HistoryMergeArchiveFixture();
        await fixture.SeedAsync();
        var guard = MinecraftTargetGuard.Acquire(Path.Combine(fixture.Root, "guards"), _domain, Guid.NewGuid(), [fixture.Target]);
        var source = new HistoryGuardedSource(fixture.Source, fixture.Target, "scope",
            WindowsRestoreFileSystem.Identity(Path.GetDirectoryName(fixture.Target)!),
            WindowsRestoreFileSystem.Identity(fixture.Target));
        var journal = new HistoryRestoreTransactionJournal(HistoryTransactionId.New(), HistoryRestoreTransactionPhase.Prepared,
            fixture.Before, fixture.Before, [], [], [], [], InteropGuard: new(guard.Identity, "owner", "kind", [source]));
        var store = new HistoryRestoreTransactionJournalStore(fixture.History, new FileSystemHistoryRestoreMutationBackend());
        store.Save(journal);
        guard.Detach();
        await Assert.ThrowsExactlyAsync<IOException>(() => store.RecoverIncompleteAsync(default));
        Guid? originalOperation = null;
        fixture.History.AdmitRestoreReplay = (old, _, _) =>
        {
            originalOperation = old.InteropGuard!.Claim.OperationId;
            Assert.AreEqual(fixture.Target, old.InteropGuard.Sources.Single().Target);
            throw new IOException("The original world is still in use.");
        };
        await Assert.ThrowsExactlyAsync<IOException>(() => store.RecoverIncompleteAsync(default));
        Assert.AreEqual(guard.Identity.OperationId, originalOperation);
        Assert.ThrowsExactly<InteropError>(() => MinecraftTargetGuard.Acquire(Path.Combine(fixture.Root, "guards"),
            _domain, Guid.NewGuid(), [fixture.Target]));
    }
}
