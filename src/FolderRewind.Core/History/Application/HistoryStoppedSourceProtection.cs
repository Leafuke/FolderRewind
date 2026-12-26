using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Application;

/// <summary>Owns the plugin and physical Source leases throughout a strict History operation.</summary>
internal sealed class HistoryStoppedSourceProtection : IAsyncDisposable
{
    private static readonly PluginApiVersion MinimumApi = new(3, 19);
    private readonly PluginOperationLease _runtimeLease;
    private readonly IStoppedSourceProtectionLease _sourceLease;
    private readonly DirectoryPathLease _directory;
    private readonly StoppedSourceProtectionRequest _request;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StoppedSourceProtectionException? _failure;
    private bool _disposed;

    private HistoryStoppedSourceProtection(PluginOperationLease runtimeLease, IStoppedSourceProtectionLease sourceLease,
        DirectoryPathLease directory, StoppedSourceProtectionRequest request, StoppedSourceProtectionCheck initialCheck)
    {
        _runtimeLease = runtimeLease;
        _sourceLease = sourceLease;
        _directory = directory;
        _request = request;
        InitialCheck = initialCheck;
    }

    internal DirectoryObjectIdentity DirectoryIdentity => _directory.Identity;
    internal string PhysicalPath => _directory.PhysicalPath;
    internal StoppedSourceProtectionCheck InitialCheck { get; }

    internal static bool IsAvailable(PluginRuntimeManager runtime, ConfigKindRef kind)
    {
        using var lease = runtime.TryAcquireOperation(new PluginId(kind.OwnerId.Value));
        return FindProvider(lease, kind) is not null;
    }

    internal static Task<HistoryStoppedSourceProtection> AcquireAsync(PluginRuntimeManager runtime, Guid operationId,
        ConfigSnapshot config, HistoryRestoreSourceBinding binding, StoppedSourceOperation operation,
        CancellationToken cancellationToken, DirectoryObjectIdentity? expectedIdentity = null,
        IReadOnlyDictionary<string, string>? expectedObservations = null)
        => Task.Run(async () =>
        {
            ArgumentNullException.ThrowIfNull(runtime);
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(binding);
            if (operationId == Guid.Empty || !Enum.IsDefined(operation) || (operation == StoppedSourceOperation.Replay && expectedIdentity is null))
                throw new ArgumentException("Strict Source protection requires a valid operation and a persisted identity for replay.");

            var pluginId = new PluginId(config.Kind.OwnerId.Value);
            PluginOperationLease? runtimeLease = runtime.TryAcquireOperation(pluginId, cancellationToken);
            DirectoryPathLease? directory = null;
            IStoppedSourceProtectionLease? sourceLease = null;
            try
            {
                var capability = FindProvider(runtimeLease, config.Kind)
                    ?? throw Blocked("plugin.stopped_source_protection_unavailable", pluginId);
                if (!OperatingSystem.IsWindows())
                    throw Blocked("plugin.stopped_source_protection_unknown", pluginId);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runtimeLease!.Context.PluginLifetime);
                var folder = config.Folders.SingleOrDefault(item => item.FolderId == binding.SourceId.Value);
                if (folder is null || !SamePath(folder.Path, binding.ComparisonRoot))
                    throw Blocked("plugin.stopped_source_binding_changed", pluginId);
                directory = new DirectoryPathLease(binding.ComparisonRoot, allowNetwork: false);
                RequirePhysicalBinding(directory, binding, pluginId, expectedIdentity);

                var boundary = binding.Boundary;
                var request = new StoppedSourceProtectionRequest(operationId, config, folder with { Path = directory.PhysicalPath },
                    binding.ComparisonRoot, new(new HistoryRestoreBoundaryView(binding), boundary.Fingerprint,
                        boundary.ScopeMode == EffectiveBoundaryScopeMode.All, boundary.FilterMode == EffectiveBoundaryFilterMode.Blacklist,
                        boundary.UseRegex, boundary.Rules), operation)
                { ExpectedObservations = Freeze(expectedObservations) };
                using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
                var result = await capability.AcquireAsync(request,
                    runtimeLease.Context with { OperationCancellation = lifetime.Token }).ConfigureAwait(false);
                sourceLease = result?.Lease;
                lifetime.Token.ThrowIfCancellationRequested();
                var check = RequireStopped(result?.Check, pluginId);
                if (sourceLease is null)
                    throw Blocked("plugin.stopped_source_protection_unknown", pluginId);
                RequirePhysicalBinding(directory, binding, pluginId, expectedIdentity);
                var protection = new HistoryStoppedSourceProtection(runtimeLease, sourceLease, directory, request, check);
                sourceLease = null;
                directory = null;
                runtimeLease = null;
                return protection;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is not StoppedSourceProtectionException)
            {
                throw Blocked("plugin.stopped_source_protection_unknown", pluginId, error);
            }
            finally
            {
                try { if (sourceLease is not null) await DisposeSourceAsync(sourceLease).ConfigureAwait(false); }
                finally { directory?.Dispose(); runtimeLease?.Dispose(); }
            }
        }, cancellationToken);

    /// <summary>Recheck before using this binding, including in a nested current-work capture.</summary>
    internal async ValueTask<StoppedSourceProtectionCheck> RequireAsync(ConfigSnapshot config,
        HistoryRestoreSourceBinding binding, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failure is not null) throw _failure;
            var pluginId = _runtimeLease.Context.PluginId;
            try
            {
                if (_request.Config.ConfigId != config.ConfigId || _request.Config.Kind != config.Kind
                    || _request.Config.Revision != config.Revision || _request.Folder.FolderId != binding.SourceId.Value
                    || _request.Boundary.Fingerprint != binding.Boundary.Fingerprint
                    || !SamePath(_request.LogicalPath, binding.ComparisonRoot)
                    || !config.Folders.Any(folder => folder.FolderId == binding.SourceId.Value && SamePath(folder.Path, binding.ComparisonRoot)))
                    throw Blocked("plugin.stopped_source_binding_changed", pluginId);

                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _runtimeLease.Context.PluginLifetime);
                using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
                var check = await Task.Run(async () =>
                {
                    RequirePhysicalBinding(_directory, binding, pluginId);
                    var value = await _sourceLease.RevalidateAsync(lifetime.Token).ConfigureAwait(false);
                    lifetime.Token.ThrowIfCancellationRequested();
                    var stopped = RequireStopped(value, pluginId);
                    RequirePhysicalBinding(_directory, binding, pluginId);
                    return stopped;
                }, lifetime.Token).ConfigureAwait(false);
                return check;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                _failure = error as StoppedSourceProtectionException
                    ?? Blocked("plugin.stopped_source_protection_unknown", pluginId, error);
                throw _failure;
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            try { await DisposeSourceAsync(_sourceLease).ConfigureAwait(false); }
            finally { _directory.Dispose(); _runtimeLease.Dispose(); }
        }
        finally { _gate.Release(); }
    }

    private static IStoppedSourceProtectionCapability? FindProvider(PluginOperationLease? lease, ConfigKindRef kind)
        => lease?.Manifest is { } manifest && MinimumApi.IsSatisfiedBy(manifest.RequiredApi)
            && manifest.Capabilities.Contains(PluginCapabilityKind.StoppedSourceProtection)
            ? lease.Find<IStoppedSourceProtectionCapability>(capability => capability.Kind == kind)
            : null;

    private static void RequirePhysicalBinding(DirectoryPathLease original, HistoryRestoreSourceBinding binding,
        PluginId pluginId, DirectoryObjectIdentity? expectedIdentity = null)
    {
        using var logical = new DirectoryPathLease(binding.ComparisonRoot, allowNetwork: false);
        using var target = new DirectoryPathLease(binding.TargetDirectory, allowNetwork: false);
        if (logical.Identity != original.Identity || target.Identity != original.Identity
            || expectedIdentity is not null && expectedIdentity != original.Identity
            || !SamePath(logical.PhysicalPath, original.PhysicalPath) || !SamePath(target.PhysicalPath, original.PhysicalPath))
            throw Blocked("plugin.stopped_source_binding_changed", pluginId);
    }

    private static bool SamePath(string left, string right)
        => StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));

    private static StoppedSourceProtectionCheck RequireStopped(StoppedSourceProtectionCheck? check, PluginId pluginId)
    {
        if (check is { State: StoppedSourceState.Stopped })
            return check with
            {
                Diagnostics = FreezeDiagnostics(check.Diagnostics),
                Observations = Freeze(check.Observations)
            };
        throw Blocked(check?.State == StoppedSourceState.InUse
            ? "plugin.stopped_source_in_use" : "plugin.stopped_source_protection_unknown", pluginId, check: check);
    }

    private static StoppedSourceProtectionException Blocked(string code, PluginId pluginId,
        Exception? error = null, StoppedSourceProtectionCheck? check = null)
        => new(code, [new(code, DiagnosticSeverity.Error, "StoppedSourceProtection", pluginId.Value,
            ReadOnlyDictionary<string, string>.Empty), .. FreezeDiagnostics(check?.Diagnostics ?? [])], error);

    private static ReadOnlyDictionary<string, string> Freeze(IReadOnlyDictionary<string, string>? values)
        => values is null ? ReadOnlyDictionary<string, string>.Empty
            : new(new Dictionary<string, string>(values, StringComparer.Ordinal));

    private static IReadOnlyList<PluginDiagnostic> FreezeDiagnostics(IReadOnlyList<PluginDiagnostic> diagnostics)
        => Array.AsReadOnly(diagnostics.Select(value => value with { Arguments = Freeze(value.Arguments) }).ToArray());

    private static async ValueTask DisposeSourceAsync(IStoppedSourceProtectionLease sourceLease)
    {
        using var callback = NativeHostMutationContext.EnterCoordinatorCallback();
        await sourceLease.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class StoppedSourceProtectionException(
    string code, IReadOnlyList<PluginDiagnostic> diagnostics, Exception? inner = null) : IOException(code, inner)
{
    internal string Code => Message;
    internal IReadOnlyList<PluginDiagnostic> Diagnostics => diagnostics;
}
