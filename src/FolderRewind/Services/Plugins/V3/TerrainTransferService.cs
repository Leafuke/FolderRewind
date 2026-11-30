using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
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

internal sealed record TerrainProvider(PluginId Plugin, ConfigKindRef Kind, string PackageHash, string Policy);
internal sealed record TerrainInput(Guid Id, string Path, DirectoryObjectIdentity Directory, SpatialTransferWorld World)
{
    internal string Identity => $"{Id:N}/{Directory.Volume:X}/{Directory.Low:X}/{Directory.High:X}";
}
internal sealed record TerrainPreview(Guid Operation, TerrainProvider Provider, TerrainInput Source, TerrainInput Target,
    SpatialTransferSelection[] Selections, SpatialTransferPlan Plan, string Revision);
internal sealed record TerrainPublicationResult(TerrainPreview Preview, bool Published, string? CleanupDiagnostic = null);

internal static class TerrainTransferService
{
    internal static IReadOnlyList<TerrainProvider> FindProviders()
    {
        var providers = new List<TerrainProvider>();
        foreach (var id in PluginV3RuntimeService.GetActivePlugins())
        {
            var manifest = PluginV3RuntimeService.FindManifest(id);
            if (manifest is null) continue;
            foreach (var kind in manifest.ConfigKinds.Select(k => k.Kind))
            {
                using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IStandaloneSpatialTransferCapability>(id, c => c.Kind == kind);
                if (lease is null) continue;
                using var map = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialPreviewCapability>(id, c => c.Kind == kind);
                if (map?.Capability is ISpatialPreviewDemandCapability && PluginV3PackageService.GetActivePackageSha256(id, manifest.Version) is { } sha)
                    providers.Add(new(id, kind, sha, lease.Capability.PolicyVersion));
            }
        }
        return providers;
    }

    private static PluginCapabilityLease<IStandaloneSpatialTransferCapability> Acquire(TerrainProvider provider, CancellationToken token)
    {
        var lease = PluginV3RuntimeService.Runtime.TryAcquire<IStandaloneSpatialTransferCapability>(provider.Plugin,
            p => p.Kind == provider.Kind && p.PolicyVersion == provider.Policy, token);
        if (lease is not null && PluginV3RuntimeService.FindManifest(provider.Plugin) is { } manifest
            && PluginV3PackageService.GetActivePackageSha256(provider.Plugin, manifest.Version) == provider.PackageHash) return lease;
        lease?.Dispose();
        throw new InvalidOperationException(I18n.GetString("Terrain_Unavailable"));
    }

    internal static Task<IReadOnlyList<TerrainInput>> InspectAsync(TerrainProvider provider, string path, CancellationToken token)
        => Task.Run(async () =>
        {
            if (!Path.IsPathFullyQualified(path)) throw new IOException(I18n.GetString("Terrain_AbsolutePath"));
            using var root = new DirectoryPathLease(path);
            using var lease = Acquire(provider, token);
            var worlds = await lease.Capability.InspectInputAsync(root.PhysicalPath, lease.Context).ConfigureAwait(false);
            if (worlds.Count > 4096) throw new IOException("Too many candidate worlds.");
            var results = new List<TerrainInput>();
            foreach (var world in worlds)
            {
                if (world.RelativeRoot != ".") SemanticMergeSourceView.Canonical(world.RelativeRoot);
                string selected = world.RelativeRoot == "." ? path : Path.Combine(path, world.RelativeRoot);
                using var binding = new DirectoryPathLease(selected);
                if (!DirectoryPathBoundary.Contains(root.PhysicalPath, binding.PhysicalPath)) throw new IOException("World escapes its selected directory.");
                results.Add(new(Guid.NewGuid(), Path.GetFullPath(selected), binding.Identity, world with { RuntimeFiles = world.RuntimeFiles.ToArray() }));
            }
            return (IReadOnlyList<TerrainInput>)results;
        }, token);

    internal static PluginV3SpatialPreview OpenMap(TerrainProvider provider, TerrainInput input)
    {
        var root = Pin(input);
        try
        {
            using var active = Acquire(provider, default);
            return PluginV3SpatialPreview.OpenStandalone(provider.Kind, input.Id, root, input.World.DisplayName);
        }
        catch { root.Dispose(); throw; }
    }

    private static DirectoryPathLease Pin(TerrainInput input)
    {
        var lease = new DirectoryPathLease(input.Path);
        if (lease.Identity == input.Directory) return lease;
        lease.Dispose();
        throw new IOException(I18n.GetString("Terrain_InputChanged"));
    }

    internal static Task<TerrainPreview> PreviewAsync(Guid operation, TerrainProvider provider, TerrainInput source, TerrainInput target,
        SpatialTransferSelection[] selections, CancellationToken token)
        => Task.Run(async () => (await RunAsync(operation, provider, source, target, selections, null, null, null, token)).Preview, token);
    internal static Task<TerrainPublicationResult> PublishAsync(TerrainPreview preview, string output, IProgress<string> progress, CancellationToken token)
        => Task.Run(() => RunAsync(preview.Operation, preview.Provider, preview.Source, preview.Target,
            preview.Selections, output, preview, progress, token), token);

    private static async Task<TerrainPublicationResult> RunAsync(Guid operation, TerrainProvider provider, TerrainInput source, TerrainInput target,
        SpatialTransferSelection[] selections, string? output, TerrainPreview? approved, IProgress<string>? progress, CancellationToken token)
    {
        if (selections.Length == 0) throw new InvalidOperationException(I18n.GetString("Terrain_SelectArea"));
        if (string.IsNullOrEmpty(source.World.Compatibility) || source.World.Compatibility != target.World.Compatibility
            || source.World.LayerId != target.World.LayerId)
            throw new InvalidOperationException(I18n.GetString("Terrain_Incompatible"));
        using var sourceRoot = Pin(source);
        using var targetRoot = Pin(target);
        if (source.Directory == target.Directory || DirectoryPathBoundary.Contains(sourceRoot.PhysicalPath, targetRoot.PhysicalPath)
            || DirectoryPathBoundary.Contains(targetRoot.PhysicalPath, sourceRoot.PhysicalPath)) throw new IOException(I18n.GetString("Terrain_DistinctInputs"));
        if (output is not null) SpatialTransferPublication.ValidateDestination(source.Path, target.Path, output, ConfigService.ConfigDirectory);
        using var plugin = Acquire(provider, token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, plugin.Context.OperationCancellation, plugin.Context.PluginLifetime);
        token = lifetime.Token;
        var context = plugin.Context with { OperationCancellation = token };
        var cap = plugin.Capability;
        var acquired = new Stack<IStoppedSourceProtectionLease>();
        SpatialTransferPublication? publication = null;
        SpatialTransferTree? frozenSource = null, frozenTarget = null;
        TerrainPreview plan;
        try
        {
            Dictionary<string, string> hashes;
            try
            {
                progress?.Report("Terrain_Protecting");
                foreach (var (root, input) in new[] { (sourceRoot, source), (targetRoot, target) }.OrderBy(p => p.Item1.PhysicalPath, StringComparer.OrdinalIgnoreCase))
                {
                    var guard = await cap.AcquireInputAsync(root.PhysicalPath, input.World, context);
                    if (guard.Lease is not null) acquired.Push(guard.Lease);
                    if (guard.Check.State != StoppedSourceState.Stopped || guard.Lease is null)
                        throw new IOException(I18n.Format("Terrain_LockFailed", input.Path, string.Join(", ", guard.Check.Diagnostics.Select(d => d.Code))));
                }
                using var sourceFiles = SpatialTransferTree.Scan(sourceRoot.PhysicalPath, source.World.RuntimeFiles, token);
                using var targetFiles = SpatialTransferTree.Scan(targetRoot.PhysicalPath, target.World.RuntimeFiles, token);
                SpatialTransferRequest Request(SpatialTransferTree s, SpatialTransferTree t) => new(operation, provider.Policy,
                    new(source.Identity, source.World, s), new(target.Identity, target.World, t), selections);
                var live = Request(sourceFiles, targetFiles);
                plan = MakePreview(await cap.PlanAsync(live, context));
                if (approved is null || approved.Revision != plan.Revision || !plan.Plan.Groups.Any(g => g.Cells.Any(c => c.UseSource)))
                    return new(plan, false);
                progress?.Report("Terrain_Capturing");
                var sourcePaths = plan.Plan.Groups.SelectMany(g => g.SourcePaths).ToHashSet(StringComparer.Ordinal);
                var targetPaths = plan.Plan.Groups.SelectMany(g => g.TargetPaths).ToHashSet(StringComparer.Ordinal);
                long estimate = checked(targetFiles.SizeOf(null) + targetFiles.SizeOf(targetPaths) + sourceFiles.SizeOf(sourcePaths));
                publication = SpatialTransferPublication.Create(ConfigService.ConfigDirectory, source.Path, target.Path, output!, estimate);
                (frozenSource, _) = await sourceFiles.FreezeAsync(Path.Combine(publication.Stage, "source"), sourcePaths, token, publication);
                (frozenTarget, _) = await targetFiles.FreezeAsync(Path.Combine(publication.Stage, "base"), targetPaths, token, publication);
                var baseline = await targetFiles.FreezeAsync(publication.Result, null, token, publication);
                hashes = baseline.Hashes;
                baseline.Tree.Dispose();
                foreach (var guard in acquired)
                    if ((await guard.RevalidateAsync(token)).State != StoppedSourceState.Stopped)
                        throw new IOException(I18n.GetString("Terrain_InputChanged"));
            }
            finally
            {
                Exception? releaseError = null;
                while (acquired.TryPop(out var guard))
                {
                    try { await guard.DisposeAsync(); } catch (Exception e) { releaseError ??= e; }
                }
                if (releaseError is not null) throw new IOException(I18n.GetString("Terrain_InputChanged"), releaseError);
            }
            var fixedRequest = new SpatialTransferRequest(operation, provider.Policy, new(source.Identity, source.World, frozenSource!),
                new(target.Identity, target.World, frozenTarget!), selections);
            plan = MakePreview(await cap.PlanAsync(fixedRequest, context));
            if (plan.Revision != approved!.Revision) return new(plan, false);
            progress?.Report("Terrain_Building");
            var changed = plan.Plan.Groups.Where(g => g.Cells.Any(c => c.UseSource)).ToArray();
            var budget = new SemanticMergeOutputBudget();
            for (int i = 0; i < changed.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var scratch = Path.Combine(publication!.Stage, $"group-{i}");
                publication.EnsureDirectory(scratch);
                using var workspace = new SpatialTransferGroupOutput(publication, scratch, changed[i].OutputPaths, budget, token);
                await cap.BuildGroupAsync(fixedRequest, changed[i], workspace, context);
                await workspace.InstallAsync(publication.Result, hashes);
            }
            progress?.Report("Terrain_Verifying");
            using (var resultTree = SpatialTransferTree.Scan(publication!.Result, [], token))
            {
                foreach (var group in changed) await cap.VerifyGroupAsync(fixedRequest, group, resultTree, context);
                await SpatialTransferTree.VerifyTreeAsync(resultTree, hashes, frozenTarget!.Directories, token);
            }
            frozenSource!.Dispose(); frozenSource = null;
            frozenTarget!.Dispose(); frozenTarget = null;
            publication.Publish(token);
        }
        finally { frozenSource?.Dispose(); frozenTarget?.Dispose(); publication?.Dispose(); }
        return new(plan, true, publication!.CleanupDiagnostic);

        TerrainPreview MakePreview(SpatialTransferPlan candidate)
        {
            var plan = ValidatePlan(candidate, selections, source.World.RuntimeFiles.Concat(target.World.RuntimeFiles));
            var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan)));
            return new(operation, provider, source, target, selections, plan, hash);
        }
    }

    private static SpatialTransferPlan ValidatePlan(SpatialTransferPlan input, IReadOnlyList<SpatialTransferSelection> choices, IEnumerable<string> excluded)
    {
        var selected = new SpatialTransferSelectionSet();
        foreach (var choice in choices) selected.Edit(choice.Bounds, false, choice.UseSourceForOverlap);
        if (input.Groups.Count > 64) throw new InvalidDataException("Transfer group budget exceeded.");
        var groups = new HashSet<string>(StringComparer.Ordinal);
        var cells = new HashSet<(int,int)>();
        var outputs = new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase);
        var frozen = new List<SpatialTransferGroup>();
        foreach (var group in input.Groups)
        {
            if (string.IsNullOrEmpty(group.Id) || !groups.Add(group.Id) || string.IsNullOrEmpty(group.Evidence)
                || group.Cells.Count > selected.Count || group.OutputPaths.Count > 4096 || group.SourcePaths.Count > 4096 || group.TargetPaths.Count > 4096)
                throw new InvalidDataException("Invalid transfer group.");
            var copy = group with { Cells = group.Cells.ToArray(), SourcePaths = group.SourcePaths.ToArray(), TargetPaths = group.TargetPaths.ToArray(),
                OutputPaths = group.OutputPaths.ToArray() };
            foreach (var path in copy.SourcePaths.Concat(copy.TargetPaths).Concat(copy.OutputPaths)) SemanticMergeSourceView.Canonical(path);
            foreach (var path in copy.OutputPaths) if (!outputs.Add(path)) throw new InvalidDataException("Transfer output collision: " + path);
            foreach (var c in copy.Cells)
            {
                if (!selected.TryGet(c.X, c.Y, out bool replace) || !cells.Add((c.X, c.Y)) || !Enum.IsDefined(c.Kind)
                    || c.UseSource != (c.Kind == SpatialTransferCellKind.Fill || c.Kind == SpatialTransferCellKind.Different && replace))
                    throw new InvalidDataException("Provider proposed a cell outside the approved selection or policy.");
            }
            frozen.Add(copy);
        }
        if (cells.Count != selected.Count) throw new InvalidDataException("Transfer plan did not account for every selected cell.");
        return new(frozen);
    }
}
