using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
using FolderRewind.Plugin.Runtime.Loading;
using FolderRewind.Plugin.Runtime.Packaging;

namespace FolderRewind.Plugin.Runtime.Tests;

[TestClass]
public sealed class PluginPackageInstallerTests
{
    [TestMethod]
    public void NewInstallIsDisabledEvenWhenAStaleEnabledIntentExists()
    {
        Assert.IsFalse(PluginInstallIntentPolicy.ResolveAfterInstall(
            isUpdate: false,
            existingEnabledIntent: true));
        Assert.IsTrue(PluginInstallIntentPolicy.ResolveAfterInstall(
            isUpdate: true,
            existingEnabledIntent: true));
        Assert.IsFalse(PluginInstallIntentPolicy.ResolveAfterInstall(
            isUpdate: true,
            existingEnabledIntent: false));
    }

    [TestMethod]
    public void EnabledIntentTransitionIsIdempotentForAnAlreadyActivePlugin()
    {
        var noOp = PluginRuntimeIntentPolicy.Decide(
            requestedEnabled: true,
            currentEnabledIntent: true,
            currentRuntimeState: PluginRuntimeState.Active);

        Assert.IsFalse(noOp.PersistIntent);
        Assert.AreEqual(PluginRuntimeIntentAction.None, noOp.RuntimeAction);

        var retry = PluginRuntimeIntentPolicy.Decide(
            requestedEnabled: true,
            currentEnabledIntent: true,
            currentRuntimeState: PluginRuntimeState.Failed);

        Assert.IsFalse(retry.PersistIntent);
        Assert.AreEqual(PluginRuntimeIntentAction.Activate, retry.RuntimeAction);
    }

    [TestMethod]
    public void EnabledIntentTransitionSeparatesPersistenceFromRuntimeWork()
    {
        var alreadyDisabled = PluginRuntimeIntentPolicy.Decide(
            requestedEnabled: false,
            currentEnabledIntent: false,
            currentRuntimeState: PluginRuntimeState.Inactive);

        Assert.IsFalse(alreadyDisabled.PersistIntent);
        Assert.AreEqual(PluginRuntimeIntentAction.None, alreadyDisabled.RuntimeAction);

        var disableInactive = PluginRuntimeIntentPolicy.Decide(
            requestedEnabled: false,
            currentEnabledIntent: true,
            currentRuntimeState: PluginRuntimeState.Inactive);

        Assert.IsTrue(disableInactive.PersistIntent);
        Assert.AreEqual(PluginRuntimeIntentAction.None, disableInactive.RuntimeAction);

        var enableInactive = PluginRuntimeIntentPolicy.Decide(
            requestedEnabled: true,
            currentEnabledIntent: false,
            currentRuntimeState: PluginRuntimeState.Inactive);

        Assert.IsTrue(enableInactive.PersistIntent);
        Assert.AreEqual(PluginRuntimeIntentAction.Activate, enableInactive.RuntimeAction);

        var deferredEnable = PluginRuntimeIntentPolicy.Decide(
            requestedEnabled: true,
            currentEnabledIntent: false,
            currentRuntimeState: PluginRuntimeState.Inactive,
            currentRequiresRestart: true);
        Assert.IsTrue(deferredEnable.PersistIntent);
        Assert.AreEqual(PluginRuntimeIntentAction.None, deferredEnable.RuntimeAction);
        Assert.IsTrue(deferredEnable.ActivationDeferred);
    }

    [TestMethod]
    public async Task LegacyFlatPayloadMovesToRecoverableNonExecutableQuarantine()
    {
        using var root = PackageTemporaryDirectory.Create("M5-LegacyQuarantine");
        var pluginRoot = Path.Combine(root.Path, "plugins", "com.example.package");
        Directory.CreateDirectory(Path.Combine(pluginRoot, "versions", "1.0.0"));
        await File.WriteAllTextAsync(Path.Combine(pluginRoot, "install-state.v1.json"), "v3");
        await File.WriteAllTextAsync(Path.Combine(pluginRoot, "manifest.json"), "legacy");
        await File.WriteAllTextAsync(Path.Combine(pluginRoot, "Plugin.dll"), "legacy-code");

        var result = await LegacyPluginQuarantineService.QuarantineFlatPayloadAsync(
            new PluginId("com.example.package"),
            pluginRoot,
            Path.Combine(root.Path, "legacy-quarantine"));

        Assert.IsTrue(result.Quarantined);
        Assert.IsTrue(Directory.Exists(Path.Combine(pluginRoot, "versions", "1.0.0")));
        Assert.IsTrue(File.Exists(Path.Combine(pluginRoot, "install-state.v1.json")));
        Assert.IsFalse(File.Exists(Path.Combine(pluginRoot, "Plugin.dll")));
        Assert.IsTrue(File.Exists(Path.Combine(result.QuarantinePath, "Plugin.dll")));
        var receipt = await File.ReadAllTextAsync(Path.Combine(result.QuarantinePath, "quarantine-receipt.json"));
        StringAssert.Contains(receipt, "\"executable\": false");
    }

    [TestMethod]
    public async Task CanceledLegacyQuarantineLeavesFlatPayloadUntouched()
    {
        using var root = PackageTemporaryDirectory.Create("M5-LegacyQuarantineCanceled");
        var pluginRoot = Path.Combine(root.Path, "plugins", "com.example.package");
        Directory.CreateDirectory(pluginRoot);
        await File.WriteAllTextAsync(Path.Combine(pluginRoot, "manifest.json"), "legacy");
        await File.WriteAllTextAsync(Path.Combine(pluginRoot, "Plugin.dll"), "legacy-code");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            LegacyPluginQuarantineService.QuarantineFlatPayloadAsync(
                new PluginId("com.example.package"),
                pluginRoot,
                Path.Combine(root.Path, "legacy-quarantine"),
                cancellation.Token).AsTask());

        Assert.IsTrue(File.Exists(Path.Combine(pluginRoot, "manifest.json")));
        Assert.IsTrue(File.Exists(Path.Combine(pluginRoot, "Plugin.dll")));
    }

    [TestMethod]
    public async Task MigrationStateIsAtomicAndReadBackVerified()
    {
        using var root = PackageTemporaryDirectory.Create("M5-MigrationState");
        var pluginId = new PluginId("com.example.package");
        var store = new PluginMigrationStateStore(Path.Combine(root.Path, ".migration"));
        var started = DateTimeOffset.UtcNow;
        var inProgress = new PluginMigrationState(
            1,
            pluginId,
            PluginMigrationStatus.InProgress,
            "InstallingPackage",
            started,
            started,
            PreservedEnabledIntent: true);
        await store.WriteAsync(inProgress);

        var completed = inProgress with
        {
            Status = PluginMigrationStatus.Completed,
            Phase = "Completed",
            UpdatedAtUtc = started.AddSeconds(1),
            InstalledVersion = "1.9.0",
            QuarantinePath = "legacy-quarantine/com.example.package"
        };
        await store.WriteAsync(completed);

        Assert.AreEqual(completed, await store.ReadAsync(pluginId));
        Assert.AreEqual(1, Directory.EnumerateFiles(Path.Combine(root.Path, ".migration")).Count());
    }

    [TestMethod]
    public async Task ValidatorRejectsTraversalCollisionBombAndBundledAbstractionsBeforeExtraction()
    {
        using var root = PackageTemporaryDirectory.Create("M5-PackageReject");
        var traversal = CreatePackage(root.Path, "traversal", "1.0.0", archive => Add(archive, "../escape.dll", "x"));
        var collision = CreatePackage(root.Path, "collision", "1.0.0", archive =>
        {
            Add(archive, "Data.bin", "a");
            Add(archive, "data.BIN", "b");
        });
        var bundled = CreatePackage(root.Path, "bundled", "1.0.0", archive =>
            Add(archive, "lib/FolderRewind.Plugin.Abstractions.dll", "contract"));
        var bomb = CreatePackage(root.Path, "bomb", "1.0.0", archive =>
            Add(archive, "zeros.bin", new string('0', 100_000)));

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PluginPackageValidator.ValidateAsync(traversal).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PluginPackageValidator.ValidateAsync(collision).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PluginPackageValidator.ValidateAsync(bundled).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PluginPackageValidator.ValidateAsync(
            bomb,
            limits: new PluginPackageLimits(100, 1_000_000, 1_000_000, 2, 100_000)).AsTask());
        Assert.IsFalse(File.Exists(Path.Combine(root.Path, "escape.dll")));
    }

    [TestMethod]
    public async Task InstallAndUpdateRetainCurrentAndPreviousKnownGood()
    {
        using var root = PackageTemporaryDirectory.Create("M5-VersionedInstall");
        var package1 = CreatePackage(root.Path, "v1", "1.0.0");
        var package2 = CreatePackage(root.Path, "v2", "1.1.0");
        var installer = new PluginPackageInstaller(Path.Combine(root.Path, "plugins"));

        var first = await installer.InstallAsync(package1, PluginInstallProvenance.Manual);
        var second = await installer.InstallAsync(package2, PluginInstallProvenance.OfficialCatalog);

        Assert.AreEqual("1.1.0", second.State.CurrentVersion);
        Assert.AreEqual("1.0.0", second.State.PreviousKnownGoodVersion);
        Assert.IsTrue(Directory.Exists(first.InstalledPath));
        Assert.IsTrue(Directory.Exists(second.InstalledPath));
        var state = await installer.ReadStateAsync(new PluginId("com.example.package"));
        Assert.AreEqual("1.1.0", state!.CurrentVersion);
        Assert.HasCount(2, state.Versions);
    }

    [TestMethod]
    public async Task CommittedUpdateSurvivesLockedOldPayloadAndRecoveryRetriesCleanup()
    {
        using var root = PackageTemporaryDirectory.Create("InstallCommittedCleanup");
        var plugins = Path.Combine(root.Path, "plugins");
        var installer = new PluginPackageInstaller(plugins);
        var first = await installer.InstallAsync(CreatePackage(root.Path, "v1", "1.0.0"), PluginInstallProvenance.Manual);
        var second = await installer.InstallAsync(CreatePackage(root.Path, "v2", "2.0.0"), PluginInstallProvenance.Manual);
        var thirdPackage = CreatePackage(root.Path, "v3", "3.0.0");
        PluginInstallResult third;
        using (File.OpenRead(Path.Combine(first.InstalledPath, first.Manifest.Contract.EntryAssembly)))
        {
            third = await installer.InstallAsync(thirdPackage, PluginInstallProvenance.Manual);
            Assert.IsTrue(File.Exists(Path.Combine(third.InstalledPath, third.Manifest.Contract.EntryAssembly)));
            Assert.AreEqual("3.0.0", (await installer.ReadStateAsync(first.State.PluginId))!.CurrentVersion);
        }

        for (var index = 0; index < 2; index++)
        {
            installer = new PluginPackageInstaller(plugins);
            await installer.RecoverAsync();
            var state = await installer.ReadStateAsync(first.State.PluginId);
            Assert.AreEqual(third.State.LastTransactionId, state!.LastTransactionId);
            Assert.AreEqual("2.0.0", state.PreviousKnownGoodVersion);
            Assert.HasCount(2, state.Versions);
            Assert.IsFalse(Directory.Exists(first.InstalledPath));
            Assert.IsTrue(Directory.Exists(second.InstalledPath));
            Assert.IsTrue(File.Exists(Path.Combine(third.InstalledPath, third.Manifest.Contract.EntryAssembly)));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SamePackageIsIdempotentOnlyForAnIntactCurrentVersion(bool missingDirectory)
    {
        using var root = PackageTemporaryDirectory.Create("InstallSameVersion");
        var installer = new PluginPackageInstaller(Path.Combine(root.Path, "plugins"));
        var package = CreatePackage(root.Path, "v2", "2.0.0");
        var first = await installer.InstallAsync(CreatePackage(root.Path, "v1", "1.0.0"), PluginInstallProvenance.Manual);
        var current = await installer.InstallAsync(package, PluginInstallProvenance.Manual);
        var same = await installer.InstallAsync(package, PluginInstallProvenance.Manual);
        Assert.IsFalse(same.Updated);
        Assert.AreEqual(current.State.LastTransactionId, same.State.LastTransactionId);
        var entry = Path.Combine(current.InstalledPath, current.Manifest.Contract.EntryAssembly);
        var expected = await File.ReadAllBytesAsync(entry);
        if (missingDirectory) Directory.Delete(current.InstalledPath, recursive: true);
        else await File.WriteAllBytesAsync(entry, new byte[expected.Length]);

        var repaired = await installer.InstallAsync(package, PluginInstallProvenance.Manual);
        Assert.IsTrue(repaired.Repaired);
        CollectionAssert.AreEqual(expected, await File.ReadAllBytesAsync(entry));
        Assert.AreEqual(first.State.CurrentVersion, repaired.State.PreviousKnownGoodVersion);
        Assert.IsFalse(repaired.Updated);
    }

    [TestMethod]
    public async Task InterruptedCommitReadBackPreservesPayloadUntilPointerCanBeVerified()
    {
        using var root = PackageTemporaryDirectory.Create("InstallCommitReadBack");
        var plugins = Path.Combine(root.Path, "plugins");
        var installer = new PluginPackageInstaller(plugins);
        var installed = await installer.InstallAsync(CreatePackage(root.Path, "v1", "1.0.0"), PluginInstallProvenance.Manual);
        var state = installed.State;
        var journal = Path.Combine(plugins, ".transactions", state.LastTransactionId, "journal.json");
        // Simulate cancellation after the state file was replaced, before the commit was acknowledged.
        var interrupted = new PluginInstallTransactionJournal(state.LastTransactionId, state.PluginId,
            state.CurrentVersion, "", PluginInstallTransactionPhase.CandidateValidated, installed.InstalledPath, DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(journal, JsonSerializer.Serialize(interrupted));
        var pointer = Path.Combine(plugins, state.PluginId.Value, "install-state.v1.json");
        using (File.Open(pointer, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => installer.RecoverAsync().AsTask());
            var blocked = new List<PluginId>();
            await installer.RecoverAsync(reportBlocked: (id, _) => blocked.Add(id));
            CollectionAssert.AreEqual(new[] { state.PluginId }, blocked);
            Assert.IsTrue(Directory.Exists(installed.InstalledPath));
            Assert.IsTrue(File.Exists(journal));
        }
        await installer.RecoverAsync();
        await installer.RecoverAsync();
        StringAssert.Contains(await File.ReadAllTextAsync(journal), "Committed");
        Assert.IsTrue(Directory.Exists(installed.InstalledPath));
        Assert.AreEqual(state.LastTransactionId, (await installer.ReadStateAsync(state.PluginId))!.LastTransactionId);
    }

    [TestMethod]
    public async Task RollbackMustBelongToTheFailedSwitchAndRestoresPriorChannel()
    {
        using var root = PackageTemporaryDirectory.Create("InstallRollbackOwner");
        var installer = new PluginPackageInstaller(Path.Combine(root.Path, "plugins"));
        var first = await installer.InstallAsync(CreatePackage(root.Path, "v1", "1.0.0"), PluginInstallProvenance.OfficialCatalog);
        var second = await installer.InstallAsync(CreatePackage(root.Path, "v2", "2.0.0"), PluginInstallProvenance.Manual);
        var id = second.State.PluginId;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            installer.RollbackToPreviousKnownGoodAsync(id, expectedTransactionId: first.State.LastTransactionId).AsTask());
        Assert.AreEqual("2.0.0", (await installer.ReadStateAsync(id))!.CurrentVersion);
        var restored = await installer.RollbackToPreviousKnownGoodAsync(id, expectedTransactionId: second.State.LastTransactionId);
        Assert.AreEqual("1.0.0", restored.CurrentVersion);
        Assert.AreEqual(PluginInstallProvenance.OfficialCatalog, restored.Provenance);
    }

    [TestMethod]
    public async Task VerifiedRollbackPinsOnePluginUntilExplicitUnlockOrConfirmedUpdate()
    {
        using var root = PackageTemporaryDirectory.Create("InstallVersionPin");
        var plugins = Path.Combine(root.Path, "plugins");
        var installer = new PluginPackageInstaller(plugins);
        var v1 = CreatePackage(root.Path, "v1", "1.0.0");
        var v2 = CreatePackage(root.Path, "v2", "2.0.0");
        var first = await installer.InstallAsync(v1, PluginInstallProvenance.OfficialCatalog);
        var second = await installer.InstallAsync(v2, PluginInstallProvenance.OfficialCatalog);
        var id = second.State.PluginId;
        var rolledBack = await installer.RollbackAndLockAsync(id, second.State.LastTransactionId, EmptyFacts);
        Assert.IsTrue(rolledBack.VersionLocked);
        Assert.AreEqual("1.0.0", rolledBack.CurrentVersion);
        for (var i = 0; i < 2; i++)
        {
            installer = new PluginPackageInstaller(plugins);
            await installer.RecoverAsync();
            Assert.IsNull(await PluginBundledPackageUpdater.UpdateAsync(installer, id, v2,
                second.State.Versions.Single(v => v.Version == "2.0.0").Sha256, EmptyFacts));
            Assert.IsTrue((await installer.ReadStateAsync(id))!.VersionLocked);
            Assert.AreEqual("1.0.0", (await installer.ReadStateAsync(id))!.CurrentVersion);
        }

        var same = await installer.InstallAsync(v1, PluginInstallProvenance.OfficialCatalog);
        Assert.IsTrue(same.State.VersionLocked);
        File.Delete(Path.Combine(first.InstalledPath, "manifest.json"));
        var repaired = await PluginBundledPackageUpdater.UpdateAsync(installer, id, v1,
            first.State.Versions.Single().Sha256, EmptyFacts);
        Assert.IsTrue(repaired!.Repaired);
        Assert.IsTrue(repaired.State.VersionLocked);
        Assert.AreEqual(PluginInstallProvenance.OfficialCatalog, repaired.State.Provenance);
        var next = await installer.InstallAsync(v2, PluginInstallProvenance.OfficialCatalog, requireActivation: true);
        Assert.IsTrue(next.State.VersionLocked);
        Assert.IsTrue(next.State.UnlockAfterActivation);
        var restored = await installer.RollbackToPreviousKnownGoodAsync(id, default, next.State.LastTransactionId, repaired.State);
        Assert.IsTrue(restored.VersionLocked);
        Assert.IsFalse(restored.UnlockAfterActivation);
        Assert.AreEqual("1.0.0", restored.CurrentVersion);
        var pending = await installer.InstallAsync(v2, PluginInstallProvenance.OfficialCatalog, retainExistingVersions: true);
        installer = new PluginPackageInstaller(plugins);
        await installer.RecoverAsync();
        Assert.IsTrue((await installer.ReadStateAsync(id))!.VersionLocked);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => installer.UnlockVersionAsync(id, rolledBack.LastTransactionId).AsTask());
        var confirmed = await installer.UnlockVersionAsync(id, pending.State.LastTransactionId);
        Assert.IsFalse(confirmed.VersionLocked);
        Assert.IsFalse(confirmed.UnlockAfterActivation);
        Assert.AreEqual("2.0.0", confirmed.CurrentVersion);
    }

    [TestMethod]
    public async Task MultipleDeferredUpdatesKeepTheLastConfirmedPinAndCanceledUninstallKeepsIt()
    {
        using var root = PackageTemporaryDirectory.Create("InstallQueuedPin");
        var installer = new PluginPackageInstaller(Path.Combine(root.Path, "plugins"));
        var v1 = CreatePackage(root.Path, "v1", "1.0.0");
        var v2 = CreatePackage(root.Path, "v2", "2.0.0");
        var v3 = CreatePackage(root.Path, "v3", "3.0.0");
        var first = await installer.InstallAsync(v1, PluginInstallProvenance.Manual);
        var second = await installer.InstallAsync(v2, PluginInstallProvenance.Manual);
        var id = first.State.PluginId;
        await installer.RollbackAndLockAsync(id, second.State.LastTransactionId, EmptyFacts);
        await installer.InstallAsync(v2, PluginInstallProvenance.Manual, retainExistingVersions: true);
        var pending = await installer.InstallAsync(v3, PluginInstallProvenance.Manual, retainExistingVersions: true);
        Assert.AreEqual("1.0.0", pending.State.PreviousKnownGoodVersion);
        Assert.IsTrue(pending.State.VersionLocked);
        var restored = await installer.RollbackAndLockAsync(id, pending.State.LastTransactionId, EmptyFacts);
        Assert.AreEqual("1.0.0", restored.CurrentVersion);
        Assert.IsFalse(restored.UnlockAfterActivation);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => installer.RemoveInstalledCodeAsync(id, canceled.Token).AsTask());
        Assert.IsTrue((await installer.ReadStateAsync(id))!.VersionLocked);
        await installer.RemoveInstalledCodeAsync(id);
        await installer.RecoverAsync();
        Assert.IsNull(await installer.ReadStateAsync(id));
    }

    [TestMethod]
    public async Task MissingOrModifiedOldFilesAndIncompatibleSettingsOrHistoryBlockRollback()
    {
        using var root = PackageTemporaryDirectory.Create("InstallRollbackChecks");
        var plugins = Path.Combine(root.Path, "plugins");
        var installer = new PluginPackageInstaller(plugins);
        var first = await installer.InstallAsync(CreatePackage(root.Path, "v1", "1.0.0"), PluginInstallProvenance.Manual);
        var second = await installer.InstallAsync(CreatePackage(root.Path, "v2", "2.0.0"), PluginInstallProvenance.Manual);
        var id = second.State.PluginId;
        var transaction = second.State.LastTransactionId;
        var empty = PluginPackageInstallValidationFacts.Empty(id);
        var badSettings = empty with
        {
            PersistedSettings = new(id, new Dictionary<string, JsonElement> { ["required"] = JsonSerializer.SerializeToElement(5) })
        };
        var badHistory = empty with
        {
            ReachableOwnedArtifacts = [new(new(Guid.NewGuid()), new(new(id.Value), "missing"),
                1, ArtifactCompleteness.Complete, new(id, "strategy"))]
        };
        foreach (var invalid in new[] { badSettings, badHistory })
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                installer.RollbackAndLockAsync(id, transaction, (_, _) => ValueTask.FromResult(invalid)).AsTask());
        var dependency = Path.Combine(first.InstalledPath, "Fixture.PluginBase.dll");
        var bytes = await File.ReadAllBytesAsync(dependency);
        var schema = Path.Combine(first.InstalledPath, "settings.schema.json");
        var originalSchema = await File.ReadAllBytesAsync(schema);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            installer.RollbackAndLockAsync(id, transaction, async (_, token) =>
            {
                // The settings JSON is still valid, but its bytes changed during compatibility validation.
                await File.AppendAllTextAsync(schema, " ", token);
                return empty;
            }).AsTask());
        await File.WriteAllBytesAsync(schema, originalSchema);
        await File.WriteAllBytesAsync(dependency, new byte[bytes.Length]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installer.RollbackAndLockAsync(id, transaction, EmptyFacts).AsTask());
        File.Delete(dependency);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installer.RollbackAndLockAsync(id, transaction, EmptyFacts).AsTask());
        var unchanged = await installer.ReadStateAsync(id);
        Assert.AreEqual(transaction, unchanged!.LastTransactionId);
        Assert.IsFalse(unchanged.VersionLocked);
    }

    [TestMethod]
    public async Task LegacyInstallCanStartButPreviousDirectoryAloneIsNotRollbackEvidence()
    {
        using var root = PackageTemporaryDirectory.Create("InstallRollbackLegacy");
        var plugins = Path.Combine(root.Path, "plugins");
        var installer = new PluginPackageInstaller(plugins);
        await installer.InstallAsync(CreatePackage(root.Path, "v1", "1.0.0"), PluginInstallProvenance.Manual);
        var originalPackage = CreatePackage(root.Path, "v2", "2.0.0");
        var current = (await installer.InstallAsync(originalPackage, PluginInstallProvenance.Manual)).State;
        var path = Path.Combine(plugins, current.PluginId.Value, "install-state.v1.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            current.SchemaVersion, current.PluginId, current.CurrentVersion, current.PreviousKnownGoodVersion, current.Provenance,
            current.LastTransactionId, Versions = current.Versions.Select(v => new { v.Version, v.Sha256, v.InstalledAtUtc })
        }));
        var state = (await installer.ReadStateAsync(current.PluginId))!;
        Assert.IsFalse(state.VersionLocked);
        Assert.IsNull(state.RollbackCandidate);
        Assert.AreEqual("2.0.0", (await installer.VerifyInstalledAsync(state)).Contract.Version);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            installer.RollbackAndLockAsync(current.PluginId, current.LastTransactionId, EmptyFacts).AsTask());
        var verified = await installer.InstallAsync(originalPackage, PluginInstallProvenance.Manual);
        Assert.IsFalse(verified.Updated);
        Assert.AreEqual(current.LastTransactionId, verified.State.LastTransactionId);
        var next = await installer.InstallAsync(CreatePackage(root.Path, "v3", "3.0.0"), PluginInstallProvenance.Manual);
        Assert.AreEqual("2.0.0", next.State.RollbackCandidate!.Version);
    }

    private static ValueTask<PluginPackageInstallValidationFacts> EmptyFacts(ParsedPluginPackageManifest manifest, CancellationToken _)
        => ValueTask.FromResult(PluginPackageInstallValidationFacts.Empty(manifest.Contract.PluginId));

    [TestMethod]
    public async Task ConsecutiveNextStartInstallsDoNotPruneExistingVersionDirectories()
    {
        using var root = PackageTemporaryDirectory.Create("M5-NextStartVersions");
        var package1 = CreatePackage(root.Path, "v1", "1.0.0");
        var package2 = CreatePackage(root.Path, "v2", "1.1.0");
        var package3 = CreatePackage(root.Path, "v3", "1.2.0");
        var plugins = Path.Combine(root.Path, "plugins");
        var installer = new PluginPackageInstaller(plugins);

        await installer.InstallAsync(package1, PluginInstallProvenance.Manual);
        await installer.InstallAsync(
            package2,
            PluginInstallProvenance.Manual,
            retainExistingVersions: true);
        await installer.InstallAsync(
            package3,
            PluginInstallProvenance.Manual,
            retainExistingVersions: true);

        var versionsRoot = Path.Combine(plugins, "com.example.package", "versions");
        CollectionAssert.AreEquivalent(
            new[] { "1.0.0", "1.1.0", "1.2.0" },
            Directory.EnumerateDirectories(versionsRoot).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public async Task OwnedArtifactCompatibilityIsCheckedBeforeCandidateIsWritten()
    {
        using var root = PackageTemporaryDirectory.Create("M5-OwnedArtifacts");
        var package = CreatePackage(root.Path, "candidate", "2.0.0");
        var plugins = Path.Combine(root.Path, "plugins");
        var installer = new PluginPackageInstaller(plugins);

        var pluginId = new PluginId("com.example.package");
        var facts = PluginPackageInstallValidationFacts.Empty(pluginId) with
        {
            ReachableOwnedArtifacts =
            [
                new ReachableOwnedArtifactRequirement(
                    new ArtifactId(Guid.NewGuid()),
                    new ArtifactFormatRef(new OwnerId(pluginId.Value), "missing-format"),
                    1,
                    ArtifactCompleteness.Complete,
                    new RestoreStrategyId(pluginId, "missing-strategy"))
            ]
        };

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installer.InstallAsync(
            package,
            PluginInstallProvenance.Manual,
            validationFacts: facts).AsTask());

        Assert.IsFalse(Directory.Exists(Path.Combine(plugins, "com.example.package")));
    }

    [TestMethod]
    public async Task RuntimeSwitchFailureCanRollbackPointerToPreviousKnownGood()
    {
        using var root = PackageTemporaryDirectory.Create("M5-PointerRollback");
        var package1 = CreatePackage(root.Path, "v1", "1.0.0");
        var package2 = CreatePackage(root.Path, "v2", "2.0.0");
        var installer = new PluginPackageInstaller(Path.Combine(root.Path, "plugins"));
        await installer.InstallAsync(package1, PluginInstallProvenance.Manual);
        await installer.InstallAsync(package2, PluginInstallProvenance.Manual);

        var rolledBack = await installer.RollbackToPreviousKnownGoodAsync(new PluginId("com.example.package"));

        Assert.AreEqual("1.0.0", rolledBack.CurrentVersion);
        Assert.AreEqual("2.0.0", rolledBack.PreviousKnownGoodVersion);
    }

    [TestMethod]
    public async Task CodeOnlyRemovalDoesNotTouchExternalPluginData()
    {
        using var root = PackageTemporaryDirectory.Create("M5-CodeOnlyUninstall");
        var package = CreatePackage(root.Path, "v1", "1.0.0");
        var plugins = Path.Combine(root.Path, "plugins");
        var data = Path.Combine(root.Path, "plugin-data", "com.example.package");
        Directory.CreateDirectory(data);
        await File.WriteAllTextAsync(Path.Combine(data, "state.bin"), "preserved");
        var installer = new PluginPackageInstaller(plugins);
        await installer.InstallAsync(package, PluginInstallProvenance.Manual);

        await installer.RemoveInstalledCodeAsync(new PluginId("com.example.package"));

        Assert.IsFalse(Directory.Exists(Path.Combine(plugins, "com.example.package")));
        Assert.IsTrue(File.Exists(Path.Combine(data, "state.bin")));
    }

    [TestMethod]
    public async Task FailedStaticCandidateValidationRestoresKnownGoodAndRemovesCandidate()
    {
        using var root = PackageTemporaryDirectory.Create("M5-ActivationRollback");
        var package1 = CreatePackage(root.Path, "v1", "1.0.0");
        var package2 = CreatePackage(root.Path, "v2", "2.0.0");
        var installer = new PluginPackageInstaller(Path.Combine(root.Path, "plugins"));
        await installer.InstallAsync(package1, PluginInstallProvenance.Manual);

        var invalidSettings = PluginPackageInstallValidationFacts.Empty(new PluginId("com.example.package")) with
        {
            PersistedSettings = new PluginSettingsSnapshot(
                new PluginId("com.example.package"),
                new Dictionary<string, JsonElement>
                {
                    ["required"] = JsonDocument.Parse("false").RootElement.Clone()
                })
        };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installer.InstallAsync(
            package2,
            PluginInstallProvenance.Manual,
            validationFacts: invalidSettings).AsTask());

        var state = await installer.ReadStateAsync(new PluginId("com.example.package"));
        Assert.AreEqual("1.0.0", state!.CurrentVersion);
        Assert.IsFalse(Directory.Exists(Path.Combine(root.Path, "plugins", "com.example.package", "versions", "2.0.0")));
    }

    [TestMethod]
    public async Task InstallAcceptsContractInheritedFromDependencyWithoutConstructingPlugin()
    {
        using var root = PackageTemporaryDirectory.Create("M5-StaticNoExecution");
        var package = CreatePackage(root.Path, "candidate", "1.0.0");
        var plugins = Path.Combine(root.Path, "plugins");
        var marker = Path.Combine(root.Path, "constructed.marker");
        var original = Environment.GetEnvironmentVariable("FOLDERREWIND_PLUGIN_TEST_MARKER");
        Environment.SetEnvironmentVariable("FOLDERREWIND_PLUGIN_TEST_MARKER", marker);
        try
        {
            var result = await new PluginPackageInstaller(plugins).InstallAsync(
                package,
                PluginInstallProvenance.Manual);

            Assert.IsFalse(File.Exists(marker), "Static install validation must not construct the plugin.");
            using var loaded = PluginAssemblyLoader.Load(new PluginLoadRequest(
                result.State.PluginId,
                result.InstalledPath,
                result.Manifest.Contract.EntryAssembly,
                result.Manifest.Contract.EntryType,
                result.Manifest.Contract.RequiredApi));
            Assert.IsTrue(File.Exists(marker), "The marker should appear only when the plugin is explicitly loaded.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERREWIND_PLUGIN_TEST_MARKER", original);
        }
    }

    [TestMethod]
    public async Task TransitiveHostImplementationReferenceIsRejectedWithReferrer()
    {
        using var root = PackageTemporaryDirectory.Create("M5-HostReference");
        var package = CreatePackage(root.Path, "host-reference", "1.0.0", archive =>
            Add(archive, "PrivateBridge.dll", File.ReadAllBytes(RuntimeReferencingBridgeAssembly())));

        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => new PluginPackageInstaller(Path.Combine(root.Path, "plugins"))
                .InstallAsync(package, PluginInstallProvenance.Manual).AsTask());

        StringAssert.Contains(error.Message, "Host implementation");
        StringAssert.Contains(error.Message, "PrivateBridge.dll");
        StringAssert.Contains(error.Message, "FolderRewind.Plugin.Runtime");
    }

    [TestMethod]
    public void ConfigKindMustBeOwnedByDeclaringPlugin()
    {
        var manifest = Manifest(
            "com.example.owner",
            "com.example.someone-else",
            "saves");

        var error = Assert.ThrowsExactly<InvalidDataException>(() =>
            PluginManifestContractValidator.ValidateStatic(
                manifest,
                new PluginId("com.example.owner")));

        StringAssert.Contains(error.Message, "Config Kinds");
    }

    [TestMethod]
    public void ConfigKindInventoryRejectsCorruptDuplicatesButAllowsSelfUpdate()
    {
        var candidate = Manifest("com.example.candidate", "com.example.candidate", "saves");
        var duplicateOne = Manifest("com.example.installed", "com.example.installed", "worlds");
        var duplicateTwo = Manifest("com.example.installed", "com.example.installed", "worlds");

        Assert.ThrowsExactly<InvalidDataException>(() =>
            PluginManifestContractValidator.ValidateConfigKindInventory(
                candidate,
                [duplicateOne, duplicateTwo]));
        PluginManifestContractValidator.ValidateConfigKindInventory(candidate, [candidate]);
    }

    [TestMethod]
    public async Task RecoveryDeletesUncommittedCandidateAndMarksJournalRolledBack()
    {
        using var root = PackageTemporaryDirectory.Create("M5-InstallRecovery");
        var plugins = Path.Combine(root.Path, "plugins");
        var candidate = Path.Combine(plugins, "com.example.package", "versions", "9.0.0");
        Directory.CreateDirectory(candidate);
        var transaction = Path.Combine(plugins, ".transactions", "crash");
        Directory.CreateDirectory(transaction);
        var journal = new PluginInstallTransactionJournal(
            "crash",
            new PluginId("com.example.package"),
            "9.0.0",
            string.Empty,
            PluginInstallTransactionPhase.CandidateSelected,
            candidate,
            DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(
            Path.Combine(transaction, "journal.json"),
            JsonSerializer.Serialize(journal));

        await new PluginPackageInstaller(plugins).RecoverAsync();

        Assert.IsFalse(Directory.Exists(candidate));
        var json = await File.ReadAllTextAsync(Path.Combine(transaction, "journal.json"));
        Assert.IsTrue(json.Contains("RolledBack", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task TrustedHashMismatchDoesNotCreateInstallState()
    {
        using var root = PackageTemporaryDirectory.Create("M5-Hash");
        var package = CreatePackage(root.Path, "hash", "1.0.0");
        var plugins = Path.Combine(root.Path, "plugins");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new PluginPackageInstaller(plugins)
            .InstallAsync(package, PluginInstallProvenance.OfficialCatalog, new string('0', 64)).AsTask());

        Assert.IsFalse(Directory.Exists(Path.Combine(plugins, "com.example.package")));
    }

    private static string CreatePackage(
        string directory,
        string name,
        string version,
        Action<ZipArchive>? customize = null)
    {
        var path = Path.Combine(directory, name + ".frplugin");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        Add(archive, "manifest.json", $$"""
            {
              "manifestVersion": 3,
              "pluginId": "com.example.package",
              "version": "{{version}}",
              "name": "Package",
              "description": "Fixture",
              "pluginApi": { "major": 3, "minor": 0 },
              "entryAssembly": "Fixture.PluginOne.dll",
              "entryType": "Fixture.PluginOne.EntryPlugin",
              "settingsSchema": "settings.schema.json",
              "architectures": ["any"],
              "configKinds": [],
              "requestedHostServices": [],
              "capabilities": [],
              "artifactFormats": [],
              "artifactTransformers": [],
              "restoreStrategies": [],
              "hasBackupCompletionObserver": false
            }
            """);
        Add(archive, "settings.schema.json", """
            {
              "schemaVersion": 1,
              "settings": [
                { "key": "required", "type": "string", "required": true, "default": "value" }
              ]
            }
            """);
        Add(archive, "Fixture.PluginOne.dll", File.ReadAllBytes(FixturePluginAssembly()));
        Add(archive, "Fixture.PluginBase.dll", File.ReadAllBytes(FixturePluginBaseAssembly()));
        customize?.Invoke(archive);
        return path;
    }

    private static void Add(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.SmallestSize);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes);
    }

    private static void Add(ZipArchive archive, string path, byte[] bytes)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.SmallestSize);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static string FixturePluginAssembly()
        => Path.Combine(
            FindRepositoryRoot(),
            "tests",
            "FolderRewind.Plugin.Runtime.Tests",
            "Fixtures",
            "PluginOne",
            "bin",
            new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release",
            "net10.0",
            "Fixture.PluginOne.dll");

    private static string RuntimeReferencingBridgeAssembly()
        => Path.Combine(
            FindRepositoryRoot(),
            "tests",
            "FolderRewind.Plugin.Runtime.Tests",
            "Fixtures",
            "HostBridge",
            "bin",
            new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release",
            "net10.0",
            "Fixture.HostBridge.dll");

    private static string FixturePluginBaseAssembly()
        => Path.Combine(
            FindRepositoryRoot(),
            "tests",
            "FolderRewind.Plugin.Runtime.Tests",
            "Fixtures",
            "PluginBase",
            "bin",
            new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release",
            "net10.0",
            "Fixture.PluginBase.dll");

    private static PluginManifestContract Manifest(string pluginId, string kindOwner, string kindId)
        => PluginPackageManifestReader.Parse(Encoding.UTF8.GetBytes($$"""
            {
              "manifestVersion": 3,
              "pluginId": "{{pluginId}}",
              "version": "1.0.0",
              "name": "Fixture",
              "description": "Fixture",
              "pluginApi": { "major": 3, "minor": 0 },
              "entryAssembly": "Fixture.PluginOne.dll",
              "entryType": "Fixture.PluginOne.EntryPlugin",
              "settingsSchema": "settings.schema.json",
              "architectures": ["any"],
              "configKinds": [
                {
                  "ownerId": "{{kindOwner}}",
                  "kindId": "{{kindId}}",
                  "displayName": "Fixture",
                  "description": "Fixture",
                  "backupFallback": "block",
                  "restoreCoordination": "required"
                }
              ],
              "requestedHostServices": [],
              "capabilities": [],
              "artifactFormats": [],
              "artifactTransformers": [],
              "restoreStrategies": [],
              "hasBackupCompletionObserver": false
            }
            """)).Contract;

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "FolderRewind.Plugin.Runtime"))
                && Directory.Exists(Path.Combine(directory.FullName, "src", "FolderRewind")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("FolderRewind repository root was not found.");
    }

    private sealed class PackageTemporaryDirectory : IDisposable
    {
        private PackageTemporaryDirectory(string path) => Path = path;
        public string Path { get; }
        public static PackageTemporaryDirectory Create(string name)
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new PackageTemporaryDirectory(path);
        }
        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
