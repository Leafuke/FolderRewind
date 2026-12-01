using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class NativeHistoryConfigLease
{
    internal static string Signature(BackupConfig config)
    {
        // Existing history handoff records contain the original serialized signature.
        var basis = new
        {
            config.Id, config.ConfigRevision, config.DestinationPath, config.IsEncrypted, config.Kind,
            config.Filters, config.BackupScope, config.Archive, config.ArtifactTransformPolicy,
            Sources = config.SourceFolders.Select(f => new { f.Id, f.Path, f.SourceScope, f.ProviderStates }).OrderBy(f => f.Id)
        };
        return config.StorageMode == BackupStorageMode.VersionHistory ? JsonSerializer.Serialize(basis) : JsonSerializer.Serialize(new
        {
            basis, config.StorageMode,
            Slots = config.SourceFolders.Select(f => new { f.Id, f.CopyFolderName, f.BackupScopeOverride }).OrderBy(f => f.Id)
        });
    }
    internal static async ValueTask<IAsyncDisposable> EnterAsync(BackupConfig expected, string signature, CancellationToken token)
    {
        var operation = await NativeHistoryConfigurationOperationGate.EnterAsync(expected.Id, token).ConfigureAwait(false);
        try { return Freeze(expected, signature, operation); }
        catch { await operation.DisposeAsync().ConfigureAwait(false); throw; }
    }
    internal static ValueTask<IAsyncDisposable> EnterInsideOperationAsync(BackupConfig expected, string signature,
        NativeHistoryConfigurationOperationGate.Lease operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); operation.Require(new(expected.Id));
        return ValueTask.FromResult(Freeze(expected, signature, null));
    }
    private static IAsyncDisposable Freeze(BackupConfig expected, string signature, IAsyncDisposable? operation)
    {
        IDisposable? frozen = null;
        try
        {
            lock (ConfigMutationProtection.Sync)
            {
                var app = ConfigService.CurrentConfig;
                var config = app.BackupConfigs.SingleOrDefault(c => c.Id == expected.Id)
                    ?? throw new InvalidOperationException("Configuration is no longer registered.");
                var objects = new List<object> { app, app.BackupConfigs, config, config.Kind, config.SourceFolders,
                    config.Filters, config.Filters.Blacklist, config.Filters.BackupWhitelist, config.Filters.RestoreWhitelist,
                    config.Archive, config.Archive.FileTypeRules,
                    config.BackupScope, config.BackupScope.Parameters };
                objects.AddRange(config.Archive.FileTypeRules);
                if (config.ArtifactTransformPolicy is { } policy)
                {
                    objects.Add(policy);
                    if (policy.Transformer is not null) objects.Add(policy.Transformer);
                    if (policy.Parameters is not null) objects.Add(policy.Parameters);
                }
                foreach (var folder in config.SourceFolders)
                {
                    objects.AddRange([folder, folder.SourceScope, folder.SourceScope.IncludePatterns, folder.ProviderStates]);
                    if (folder.BackupScopeOverride is { } sourceScope) objects.AddRange([sourceScope, sourceScope.Parameters]);
                    if (folder.MinecraftRegionSelection is { } selection) objects.AddRange([selection, selection.Parameters]);
                    objects.AddRange(folder.ProviderStates.Values);
                }
                frozen = ConfigMutationProtection.Freeze(objects);
                if (Signature(config) != signature) throw new InvalidOperationException("Configuration changed before workspace mutation.");
            }
            return new Lease(operation, frozen);
        }
        catch { frozen?.Dispose(); throw; }
    }
    private sealed class Lease(IAsyncDisposable? operation, IDisposable frozen) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { frozen.Dispose(); if (operation is not null) await operation.DisposeAsync().ConfigureAwait(false); }
    }
}
