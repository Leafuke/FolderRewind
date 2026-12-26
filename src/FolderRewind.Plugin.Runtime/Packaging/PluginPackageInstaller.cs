using System.Text.Json;
using System.Text.Json.Serialization;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Plugin.Runtime.Packaging;

public enum PluginInstallProvenance
{
    Manual = 0,
    OfficialCatalog = 1,
    BundledOfficial = 2
}

public enum PluginInstallTransactionPhase
{
    Prepared = 0,
    CandidateSelected = 1,
    CandidateValidated = 2,
    [Obsolete("Read compatibility for Revision 15 journals.")]
    ActivationValidated = CandidateValidated,
    Committed = 3,
    RolledBack = 4
}

public sealed record InstalledPluginVersion(string Version, string Sha256, DateTimeOffset InstalledAtUtc)
{
    public string? PayloadSha256 { get; init; }
    public PluginInstallProvenance? Provenance { get; init; }
}
public sealed record PluginInstallState(
    int SchemaVersion,
    PluginId PluginId,
    string CurrentVersion,
    string PreviousKnownGoodVersion,
    PluginInstallProvenance Provenance,
    IReadOnlyList<InstalledPluginVersion> Versions,
    string LastTransactionId)
{
    public bool VersionLocked { get; init; }
    public bool UnlockAfterActivation { get; init; }
    [JsonIgnore]
    public InstalledPluginVersion? RollbackCandidate => Versions.SingleOrDefault(v =>
        v.Version == PreviousKnownGoodVersion && v.Provenance is not null && v.PayloadSha256?.Length == 64
        && PluginSemanticVersion.TryComparePrecedence(v.Version, CurrentVersion, out var order) && order < 0);
}
public sealed record PluginInstallTransactionJournal(
    string TransactionId,
    PluginId PluginId,
    string CandidateVersion,
    string PriorVersion,
    PluginInstallTransactionPhase Phase,
    string CandidatePath,
    DateTimeOffset UpdatedAtUtc)
{
    public bool RetainExistingVersions { get; init; }
}
public sealed record PluginInstallResult(
    PluginInstallState State,
    ParsedPluginPackageManifest Manifest,
    string InstalledPath,
    bool Updated)
{
    public bool Repaired { get; init; }
    public bool CleanupPending { get; init; }
}

public sealed partial class PluginPackageInstaller
{
    private readonly string _root;
    private readonly string _transactions;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public PluginPackageInstaller(string pluginsRoot)
    {
        _root = Path.GetFullPath(pluginsRoot);
        _transactions = Path.Combine(_root, ".transactions");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_transactions);
    }

    public async ValueTask<PluginInstallResult> InstallAsync(
        string packagePath,
        PluginInstallProvenance provenance,
        string? expectedSha256 = null,
        PluginPackageInstallValidationFacts? validationFacts = null,
        CancellationToken cancellationToken = default,
        bool retainExistingVersions = false,
        bool requireActivation = false)
    {
        // Hold the same read lease through validation and extraction, including manual packages.
        await using var packageLease = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var package = await PluginPackageValidator.ValidateAsync(
            packagePath,
            expectedSha256,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RecoverWithoutLockAsync(cancellationToken, onlyPlugin: package.Manifest.Contract.PluginId).ConfigureAwait(false);
            var facts = validationFacts ?? PluginPackageInstallValidationFacts.Empty(package.Manifest.Contract.PluginId);
            PluginStaticCandidateValidator.ValidateFacts(package.Manifest, facts);
            var pluginRoot = PluginRoot(package.Manifest.Contract.PluginId);
            var versionsRoot = Path.Combine(pluginRoot, "versions");
            var candidatePath = Path.Combine(versionsRoot, package.Manifest.Contract.Version);
            var statePath = Path.Combine(pluginRoot, "install-state.v1.json");
            var pluginId = package.Manifest.Contract.PluginId;
            var version = package.Manifest.Contract.Version;
            var prior = await ReadStateAsync(pluginId, cancellationToken).ConfigureAwait(false);
            var recorded = prior?.Versions.SingleOrDefault(value => value.Version == version);
            var sameVersion = prior?.CurrentVersion == version;
            var downgrade = prior is not null && PluginSemanticVersion.ComparePrecedence(version, prior.CurrentVersion) < 0;
            if (downgrade)
                throw new InvalidOperationException("Select a verified previous version in the plugin center to roll back.");
            if ((sameVersion || recorded is not null)
                && (recorded is null || !StringComparer.OrdinalIgnoreCase.Equals(recorded.Sha256, package.Sha256)))
                throw new InvalidDataException("The package does not match the recorded digest for this version.");
            if (sameVersion && !SameChannel(prior!.Provenance, provenance))
                throw new InvalidDataException("The repair package must match the original installation source.");
            if (sameVersion && recorded?.PayloadSha256 is { } digest && Directory.Exists(candidatePath)
                && digest == await PluginPayloadIntegrity.MeasureAsync(candidatePath, cancellationToken).ConfigureAwait(false))
            {
                PluginStaticCandidateValidator.Validate(candidatePath, package.Manifest, facts);
                return new PluginInstallResult(prior!, package.Manifest, candidatePath, Updated: false);
            }
            if (!sameVersion && recorded is null && Directory.Exists(candidatePath))
                throw new IOException("A different payload already occupies the candidate plugin version.");

            var transactionId = Guid.NewGuid().ToString("N");
            var transactionRoot = Path.Combine(_transactions, transactionId);
            var staging = Path.Combine(transactionRoot, "payload");
            var journalPath = Path.Combine(transactionRoot, "journal.json");
            var journal = new PluginInstallTransactionJournal(
                transactionId, pluginId, version, prior?.CurrentVersion ?? string.Empty,
                PluginInstallTransactionPhase.Prepared, candidatePath, DateTimeOffset.UtcNow)
            {
                RetainExistingVersions = retainExistingVersions
            };
            await WriteAtomicallyAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);

            PluginInstallState state;
            try
            {
                await PluginPackageValidator.ExtractAsync(package, staging, cancellationToken).ConfigureAwait(false);
                PluginStaticCandidateValidator.Validate(staging, package.Manifest, facts);
                var payloadHash = await PluginPayloadIntegrity.MeasureAsync(staging, cancellationToken).ConfigureAwait(false);
                var intact = recorded is not null && Directory.Exists(candidatePath)
                    && payloadHash == await PluginPayloadIntegrity.MeasureAsync(candidatePath, cancellationToken).ConfigureAwait(false);
                if (intact && sameVersion)
                {
                    // A matching original ZIP supplies the integrity evidence missing from older records.
                    var verified = prior! with
                    {
                        Versions = prior!.Versions.Select(v => v.Version == version
                            ? v with { PayloadSha256 = payloadHash, Provenance = prior.Provenance } : v).ToArray()
                    };
                    await WriteAtomicallyAsync(statePath, verified, cancellationToken).ConfigureAwait(false);
                    Directory.Delete(staging, recursive: true);
                    await MarkTerminalAsync(journalPath, journal, PluginInstallTransactionPhase.RolledBack).ConfigureAwait(false);
                    return new PluginInstallResult(verified, package.Manifest, candidatePath, Updated: false);
                }

                var installed = new InstalledPluginVersion(version, package.Sha256, DateTimeOffset.UtcNow)
                {
                    PayloadSha256 = payloadHash,
                    Provenance = sameVersion ? prior!.Provenance : provenance
                };
                var versions = (prior?.Versions ?? []).Where(value => value.Version != version).Append(installed).ToArray();
                var previous = prior?.UnlockAfterActivation == true ? prior.PreviousKnownGoodVersion : prior?.CurrentVersion;
                state = sameVersion
                    ? prior! with { Versions = versions, LastTransactionId = transactionId }
                    : new PluginInstallState(1, pluginId, version, previous ?? string.Empty,
                        provenance, versions, transactionId)
                    {
                        VersionLocked = prior?.VersionLocked == true && (requireActivation || retainExistingVersions),
                        UnlockAfterActivation = prior?.VersionLocked == true && (requireActivation || retainExistingVersions)
                    };

                journal = journal with { Phase = PluginInstallTransactionPhase.CandidateValidated, UpdatedAtUtc = DateTimeOffset.UtcNow };
                await WriteAtomicallyAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
                if (!intact)
                {
                    Directory.CreateDirectory(versionsRoot);
                    if (recorded is not null && Directory.Exists(candidatePath))
                        Directory.Move(candidatePath, Path.Combine(transactionRoot, "displaced"));
                    Directory.Move(staging, candidatePath);
                }
                await WriteAtomicallyAsync(statePath, state, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // File.Move may already have published the pointer before a read-back failed or was canceled.
                // If the pointer cannot be read, leave both payloads and the journal for recovery.
                var observed = await ReadStateAsync(pluginId, CancellationToken.None).ConfigureAwait(false);
                if (!IsCommitted(journal, observed))
                {
                    await RollbackCandidateAsync(journalPath, journal, observed).ConfigureAwait(false);
                    throw;
                }
                state = observed!;
            }

            var cleaned = await FinishCommittedAsync(journalPath, journal, state).ConfigureAwait(false);
            return new PluginInstallResult(state, package.Manifest, candidatePath, prior is not null && !sameVersion)
            {
                Repaired = sameVersion,
                CleanupPending = !cleaned
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask RecoverAsync(CancellationToken cancellationToken = default,
        Action<PluginId, Exception>? reportBlocked = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await RecoverWithoutLockAsync(cancellationToken, reportBlocked: reportBlocked).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async ValueTask<PluginInstallState?> ReadStateAsync(
        PluginId pluginId,
        CancellationToken cancellationToken = default)
    {
        var state = await ReadAsync<PluginInstallState>(Path.Combine(PluginRoot(pluginId), "install-state.v1.json"),
            cancellationToken).ConfigureAwait(false);
        if (state is null) return null;
        ValidateState(state, pluginId);
        return state;
    }

    public static void ValidateState(PluginInstallState state, PluginId pluginId)
    {
        if (state.PluginId != pluginId || state.SchemaVersion != 1 || state.Versions is null
            || state.Versions.Any(v => v is null)
            || state.Versions.DistinctBy(v => v.Version, StringComparer.OrdinalIgnoreCase).Count() != state.Versions.Count
            || state.Versions.Count(v => v.Version == state.CurrentVersion) != 1)
            throw new InvalidDataException("Invalid plugin install state.");
        PluginSemanticVersion.RequireStrict(state.CurrentVersion);
        if (!string.IsNullOrEmpty(state.PreviousKnownGoodVersion))
            PluginSemanticVersion.RequireStrict(state.PreviousKnownGoodVersion);
    }

    private static bool SameChannel(PluginInstallProvenance original, PluginInstallProvenance candidate)
        => original == candidate || (original != PluginInstallProvenance.Manual && candidate != PluginInstallProvenance.Manual);

    public async ValueTask<PluginInstallState> RollbackToPreviousKnownGoodAsync(
        PluginId pluginId,
        CancellationToken cancellationToken = default,
        string? expectedTransactionId = null,
        PluginInstallState? beforeSwitch = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pluginRoot = PluginRoot(pluginId);
            var state = await ReadStateAsync(pluginId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Plugin has no committed install state.");
            if (expectedTransactionId is not null && state.LastTransactionId != expectedTransactionId)
                throw new InvalidOperationException("A different transaction owns the current installation.");
            if (string.IsNullOrWhiteSpace(state.PreviousKnownGoodVersion))
                throw new InvalidOperationException("Plugin has no previous known-good version.");
            var previousPath = Path.Combine(pluginRoot, "versions", state.PreviousKnownGoodVersion);
            if (beforeSwitch is not null && (beforeSwitch.PluginId != pluginId
                || beforeSwitch.CurrentVersion != state.PreviousKnownGoodVersion))
                throw new InvalidOperationException("The prior state does not belong to this switch.");
            if (beforeSwitch is null && !Directory.Exists(previousPath))
                throw new InvalidDataException("Previous known-good payload is missing.");
            if (beforeSwitch is not null)
            {
                // Recovery of a failed activation may need to restore an already damaged installation.
                var restored = beforeSwitch with
                {
                    Versions = state.Versions,
                    PreviousKnownGoodVersion = state.CurrentVersion,
                    LastTransactionId = "rollback-" + Guid.NewGuid().ToString("N")
                };
                return await PublishSwitchAsync(restored).ConfigureAwait(false);
            }
            var rolledBack = state with
            {
                CurrentVersion = state.PreviousKnownGoodVersion,
                PreviousKnownGoodVersion = state.CurrentVersion,
                UnlockAfterActivation = false,
                Provenance = state.Versions.Single(v => v.Version == state.PreviousKnownGoodVersion).Provenance
                    ?? state.Provenance,
                LastTransactionId = "rollback-" + Guid.NewGuid().ToString("N")
            };
            return await PublishSwitchAsync(rolledBack).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask RemoveInstalledCodeAsync(
        PluginId pluginId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pluginRoot = PluginRoot(pluginId);
            if (!Directory.Exists(pluginRoot)) return;
            // Removing files in place could erase install-state (including a pin) before
            // encountering a locked DLL. A single same-volume rename commits removal.
            var quarantine = Path.Combine(_transactions, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(quarantine);
            Directory.Move(pluginRoot, Path.Combine(quarantine, "removed"));
            TryClearRemovedCode(quarantine);
        }
        finally { _gate.Release(); }
    }

    private static void TryClearRemovedCode(string transactionRoot)
    {
        try { Directory.Delete(Path.Combine(transactionRoot, "removed"), recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A mapped DLL may still be open. Recovery retries only the quarantined copy.
        }
    }

    private async ValueTask RecoverWithoutLockAsync(CancellationToken cancellationToken,
        PluginId? onlyPlugin = null, Action<PluginId, Exception>? reportBlocked = null)
    {
        foreach (var directory in Directory.EnumerateDirectories(_transactions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(Path.Combine(directory, "removed")) && Guid.TryParseExact(Path.GetFileName(directory), "N", out _))
                TryClearRemovedCode(directory);
            var path = Path.Combine(directory, "journal.json");
            var journal = await ReadAsync<PluginInstallTransactionJournal>(path, cancellationToken).ConfigureAwait(false);
            if (journal is null || onlyPlugin.HasValue && journal.PluginId != onlyPlugin.Value) continue;
            if (journal.Phase is PluginInstallTransactionPhase.Committed or PluginInstallTransactionPhase.RolledBack) continue;
            try
            {
                var state = await ReadStateAsync(journal.PluginId, cancellationToken).ConfigureAwait(false);
                if (state is null && !Directory.Exists(PluginRoot(journal.PluginId)) && journal.PriorVersion.Length != 0)
                    continue; // A completed uninstall may outlive a pending cleanup journal.
                if (IsCommitted(journal, state))
                    await FinishCommittedAsync(path, journal, state!).ConfigureAwait(false);
                else
                    await RollbackCandidateAsync(path, journal, state).ConfigureAwait(false);
            }
            catch (Exception error) when (reportBlocked is not null && error is not OperationCanceledException)
            {
                reportBlocked(journal.PluginId, error);
            }
        }
    }

    private static bool IsCommitted(PluginInstallTransactionJournal journal, PluginInstallState? state)
        => state is not null && state.CurrentVersion == journal.CandidateVersion
           && state.LastTransactionId == journal.TransactionId;

    private async ValueTask RollbackCandidateAsync(
        string journalPath, PluginInstallTransactionJournal journal, PluginInstallState? state)
    {
        if (state is null && !string.IsNullOrEmpty(journal.PriorVersion))
            throw new InvalidDataException("Missing prior plugin install state. Recovery is required.");
        var transactionRoot = Path.GetDirectoryName(journalPath)!;
        var staging = Path.Combine(transactionRoot, "payload");
        var displaced = Path.Combine(transactionRoot, "displaced");
        var candidate = Path.Combine(PluginRoot(journal.PluginId), "versions",
            PluginSemanticVersion.RequireStrict(journal.CandidateVersion));
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(journal.CandidatePath), candidate))
            throw new InvalidDataException("Unexpected candidate path in plugin install journal.");

        // Never remove a version retained by a later transaction, including its rollback target.
        if (Directory.Exists(displaced) && state?.CurrentVersion == journal.PriorVersion)
        {
            if (Directory.Exists(candidate)) Directory.Delete(candidate, recursive: true);
            Directory.Move(displaced, candidate);
        }
        else if (state?.Versions.Any(v => v.Version == journal.CandidateVersion) != true && Directory.Exists(candidate))
        {
            Directory.Delete(candidate, recursive: true);
        }
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        await MarkTerminalAsync(journalPath, journal, PluginInstallTransactionPhase.RolledBack).ConfigureAwait(false);
    }

    private async ValueTask<bool> FinishCommittedAsync(
        string journalPath, PluginInstallTransactionJournal journal, PluginInstallState state)
    {
        try
        {
            var transactionRoot = Path.GetDirectoryName(journalPath)!;
            foreach (var name in new[] { "payload", "displaced" })
            {
                var directory = Path.Combine(transactionRoot, name);
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
            if (!journal.RetainExistingVersions && state.Versions.Count > 2)
                await RemoveOlderVersionsAsync(PluginRoot(state.PluginId), state, CancellationToken.None).ConfigureAwait(false);
            await MarkTerminalAsync(journalPath, journal, PluginInstallTransactionPhase.Committed).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // The state is authoritative. An unfinished journal retries cleanup on the next recovery.
            return false;
        }
    }

    private ValueTask MarkTerminalAsync(string path, PluginInstallTransactionJournal journal, PluginInstallTransactionPhase phase)
        => WriteAtomicallyAsync(path, journal with { Phase = phase, UpdatedAtUtc = DateTimeOffset.UtcNow }, CancellationToken.None);

    private async ValueTask RemoveOlderVersionsAsync(
        string pluginRoot,
        PluginInstallState state,
        CancellationToken cancellationToken)
    {
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            state.CurrentVersion,
            state.PreviousKnownGoodVersion
        };
        var versionsRoot = Path.Combine(pluginRoot, "versions");
        if (!Directory.Exists(versionsRoot)) return;
        foreach (var version in state.Versions.Where(v => !retained.Contains(v.Version)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.Combine(versionsRoot, PluginSemanticVersion.RequireStrict(version.Version));
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        var normalized = state with { Versions = state.Versions.Where(value => retained.Contains(value.Version)).ToArray() };
        await WriteAtomicallyAsync(Path.Combine(pluginRoot, "install-state.v1.json"), normalized, cancellationToken)
            .ConfigureAwait(false);
    }

    private string PluginRoot(PluginId pluginId) => Path.Combine(_root, pluginId.Value);

    private async ValueTask<T?> ReadAsync<T>(string path, CancellationToken cancellationToken)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true); }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        await using (stream)
            return await JsonSerializer.DeserializeAsync<T>(stream, _json, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("Empty plugin install metadata.");
    }

    private async ValueTask WriteAtomicallyAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
        {
            await JsonSerializer.SerializeAsync(stream, value, _json, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
        await using var verify = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        if (await JsonSerializer.DeserializeAsync<T>(verify, _json, cancellationToken).ConfigureAwait(false) is null)
            throw new InvalidDataException("Plugin install metadata read-back failed.");
    }
}
