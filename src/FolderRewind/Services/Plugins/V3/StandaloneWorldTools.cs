using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins.V3;

internal enum WorldToolMode { Find, Browse, Compare }
internal sealed record WorldToolTarget(PluginId Owner, string Version, WorldToolMode Mode, ConfigKindRef? Kind = null)
{
    internal string Title => I18n.GetString(ResourceKey);
    internal string Description => I18n.GetString(ResourceKey + "Help");
    private string ResourceKey => "WorldTools_" + (Owner.Value == "com.folderrewind.minerewind" ? "" : "Provider") + Mode;
}
internal sealed record LocalWorld(ConfigKindRef Kind, string Name, string Path, Guid Id, DirectoryObjectIdentity Identity)
{
    internal static LocalWorld Select(ConfigKindRef kind, string name, string path)
    {
        using var root = new DirectoryPathLease(path);
        return new(kind, name, System.IO.Path.GetFullPath(path), Guid.NewGuid(), root.Identity);
    }
    internal DirectoryPathLease Pin()
    {
        var root = new DirectoryPathLease(Path);
        if (root.Identity == Identity) return root;
        root.Dispose();
        throw new IOException(I18n.GetString("Preview_SourceChanged"));
    }
}

internal sealed record LocalWorldPair(LocalWorld Left, LocalWorld Right);
internal static class StandaloneWorldTools
{
    internal static PluginCapabilityLease<ISpatialPreviewCapability> AcquireInspector(ConfigKindRef kind, CancellationToken token)
        => PluginV3RuntimeService.Runtime.TryAcquire<ISpatialPreviewCapability>(new(kind.OwnerId.Value),
            c => c.Kind == kind && c is IStandaloneSpatialInspector, token)
            ?? throw new InvalidOperationException(I18n.GetString("Tools_Unavailable"));

    internal static async Task<string> ReadInformationAsync(LocalWorld world, CancellationToken token)
    {
        using var root = world.Pin();
        using var provider = AcquireInspector(world.Kind, token);
        var info = await ((IStandaloneSpatialInspector)provider.Capability).InspectFolderAsync(root.PhysicalPath, provider.Context);
        return string.Join(Environment.NewLine, info.Fields.Select(f => PluginV3SpatialPreview.Localize(f.DisplayName)
            + " · " + PluginV3SpatialPreview.Localize(f.Value)).Concat(info.Diagnostics.Select(d =>
                I18n.PickBest(d.Arguments, OperationDiagnosticFormatter.Describe(d)))));
    }

    internal static async Task<SpatialFixedInput[]> CaptureAsync(LocalWorldPair pair, OwnedPluginTemporaryStorage storage, CancellationToken token)
    {
        using var left = pair.Left.Pin();
        using var right = pair.Right.Pin();
        if (left.Identity == right.Identity || !BackupPathOverlapPolicy.Validate(left.PhysicalPath, right.PhysicalPath).IsSafe)
            throw new IOException(I18n.GetString("Terrain_DistinctInputs"));
        using var provider = AcquireInspector(pair.Left.Kind, token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, provider.Context.OperationCancellation);
        token = cancellation.Token;
        var inspector = (IStandaloneSpatialInspector)provider.Capability;
        var excluded = inspector.ExcludedRuntimeFiles.ToArray();
        await using var leftGuard = await Protect(left, pair.Left.Path);
        await using var rightGuard = await Protect(right, pair.Right.Path);
        var roots = new[] { left.PhysicalPath, right.PhysicalPath };
        using var first = SpatialTransferTree.Scan(roots[0], excluded, token);
        using var second = SpatialTransferTree.Scan(roots[1], excluded, token);
        var trees = new[] { first, second };
        var result = new SpatialFixedInput[2];
        var destination = await storage.CreateDirectoryAsync(token);
        using var reservation = await storage.ReserveAsync(destination, checked(first.SizeOf(null) + second.SizeOf(null)), token);
        var inventories = new Dictionary<string, string>[2];
        for (var i = 0; i < trees.Length; i++)
        {
            var path = Path.Combine(destination, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var (tree, hashes) = await trees[i].FreezeAsync(path, null, token);
            tree.Dispose();
            inventories[i] = hashes;
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(hashes)));
            result[i] = new(Guid.NewGuid().ToString("N"), path, digest) { Coverage = new CompleteCoverage(hashes, excluded) };
        }
        for (var i = 0; i < trees.Length; i++)
        {
            using var latest = SpatialTransferTree.Scan(roots[i], excluded, token);
            if (!trees[i].Directories.ToHashSet(StringComparer.Ordinal).SetEquals(latest.Directories))
                throw new IOException(I18n.GetString("Preview_SourceChanged"));
            await SpatialTransferTree.VerifyTreeAsync(latest, inventories[i], trees[i].Directories, token);
        }
        if ((await leftGuard.RevalidateAsync(token)).State != StoppedSourceState.Stopped
            || (await rightGuard.RevalidateAsync(token)).State != StoppedSourceState.Stopped)
            throw new IOException(I18n.GetString("Preview_SourceChanged"));
        return result;

        async Task<IStoppedSourceProtectionLease> Protect(DirectoryPathLease root, string displayPath)
        {
            var protection = await inspector.ProtectComparisonInputAsync(root.PhysicalPath, provider.Context);
            if (protection.Check.State == StoppedSourceState.Stopped && protection.Lease is not null) return protection.Lease;
            if (protection.Lease is not null) await protection.Lease.DisposeAsync();
            throw new IOException(I18n.Format("WorldTools_CloseWorld", displayPath));
        }
    }

    private sealed class CompleteCoverage(Dictionary<string, string> hashes, string[] excluded) : ISpatialInputCoverage
    {
        public SpatialPathPresence InspectPath(string relativePath)
            => hashes.ContainsKey(relativePath) ? SpatialPathPresence.Present
                : excluded.Contains(relativePath, StringComparer.OrdinalIgnoreCase) ? SpatialPathPresence.Filtered : SpatialPathPresence.Absent;
    }
}
