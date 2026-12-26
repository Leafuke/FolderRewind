using System.Runtime.InteropServices;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Plugin.Runtime.Packaging;

public sealed partial class PluginPackageInstaller
{
    public ValueTask<ParsedPluginPackageManifest> VerifyInstalledAsync(
        PluginInstallState state, CancellationToken token = default)
        => VerifyPayloadAsync(state.PluginId, state.Versions.Single(v => v.Version == state.CurrentVersion), token);

    private async ValueTask<ParsedPluginPackageManifest> VerifyPayloadAsync(
        PluginId id, InstalledPluginVersion version, CancellationToken token)
    {
        var root = Path.Combine(PluginRoot(id), "versions", PluginSemanticVersion.RequireStrict(version.Version));
        if (version.PayloadSha256 is { } digest
            && digest != await PluginPayloadIntegrity.MeasureAsync(root, token).ConfigureAwait(false))
            throw new InvalidDataException("Installed plugin files do not match the verified package.");

        var manifest = PluginPackageManifestReader.Parse(
            await File.ReadAllBytesAsync(Path.Combine(root, "manifest.json"), token).ConfigureAwait(false));
        PluginManifestContractValidator.ValidateStatic(manifest.Contract, id);
        if (manifest.Contract.Version != version.Version)
            throw new InvalidDataException("The installed plugin version does not match its manifest.");
        if (!manifest.Architectures.Contains("any", StringComparer.Ordinal)
            && !manifest.Architectures.Contains(RuntimeInformation.ProcessArchitecture.ToString(), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The installed plugin cannot run on this architecture.");
        if (version.PayloadSha256 is null)
        {
            // Legacy installations have only a ZIP digest. Check their static entry points for
            // normal startup, but never mistake that check for integrity evidence for a downgrade.
            PluginStaticCandidateValidator.ValidatePayload(root, manifest);
        }
        return manifest;
    }

    public async ValueTask<PluginInstallState> RollbackAndLockAsync(
        PluginId pluginId, string expectedTransactionId,
        Func<ParsedPluginPackageManifest, CancellationToken, ValueTask<PluginPackageInstallValidationFacts>> validationFacts,
        CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var state = await RequireCurrentAsync(pluginId, expectedTransactionId, token).ConfigureAwait(false);
            var target = state.RollbackCandidate
                ?? throw new InvalidDataException("No verified earlier version is available.");
            var manifest = await VerifyPayloadAsync(pluginId, target, token).ConfigureAwait(false);
            var facts = await validationFacts(manifest, token).ConfigureAwait(false);
            var root = Path.Combine(PluginRoot(pluginId), "versions", target.Version);
            PluginStaticCandidateValidator.Validate(root, manifest, facts);
            // Reading backup compatibility evidence may have taken time. Recheck the exact
            // files at publication, including for disabled plugins that won't load an assembly.
            if (target.PayloadSha256 != await PluginPayloadIntegrity.MeasureAsync(root, token).ConfigureAwait(false))
                throw new InvalidDataException("The selected rollback files changed during validation.");
            token.ThrowIfCancellationRequested();
            return await PublishSwitchAsync(state with
            {
                CurrentVersion = target.Version,
                PreviousKnownGoodVersion = state.CurrentVersion,
                // Keep a manual channel manual, even when the older package was originally official.
                Provenance = state.Provenance == PluginInstallProvenance.Manual
                    ? state.Provenance : target.Provenance!.Value,
                VersionLocked = true,
                UnlockAfterActivation = false,
                LastTransactionId = "pin-" + Guid.NewGuid().ToString("N")
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<PluginInstallState> UnlockVersionAsync(
        PluginId pluginId, string expectedTransactionId, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var state = await RequireCurrentAsync(pluginId, expectedTransactionId, token).ConfigureAwait(false);
            if (!state.VersionLocked) return state;
            // The transaction id also identifies any pending old-version cleanup.
            token.ThrowIfCancellationRequested();
            return await PublishSwitchAsync(state with { VersionLocked = false, UnlockAfterActivation = false })
                .ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async ValueTask<PluginInstallState> RequireCurrentAsync(PluginId id, string transactionId, CancellationToken token)
    {
        var state = await ReadStateAsync(id, token).ConfigureAwait(false);
        if (state is null || state.LastTransactionId != transactionId)
            throw new InvalidOperationException("The installed version changed. Refresh the plugin list.");
        return state;
    }

    private async ValueTask<PluginInstallState> PublishSwitchAsync(PluginInstallState state)
    {
        var path = Path.Combine(PluginRoot(state.PluginId), "install-state.v1.json");
        try { await WriteAtomicallyAsync(path, state, CancellationToken.None).ConfigureAwait(false); }
        catch
        {
            var stored = await ReadStateAsync(state.PluginId, CancellationToken.None).ConfigureAwait(false);
            if (stored is null || stored.LastTransactionId != state.LastTransactionId
                || stored.CurrentVersion != state.CurrentVersion || stored.VersionLocked != state.VersionLocked
                || stored.UnlockAfterActivation != state.UnlockAfterActivation) throw;
        }
        return state;
    }
}
