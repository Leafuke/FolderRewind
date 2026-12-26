using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record CloudAdoptionOrigin(SourceId SourceId, string Name, string PathHint,
    ImmutableArray<HistoryContinuationCandidate> Branches);
internal sealed record CloudAdoptionHistory(CloudRepositoryDiscoveryTarget Target, DiscoveredCloudRepository Repository,
    ImmutableArray<CloudAdoptionOrigin> Sources, ImmutableArray<HistoryPackReadResult> Packs, string Fingerprint);

internal static class CloudAdoptionHistoryReader
{
    internal static async Task<CloudAdoptionHistory> ReadAsync(CloudRepositoryDiscoveryTarget target,
        DiscoveredCloudRepository repository, ICloudRepositoryDiscoveryReader reader, CancellationToken token)
    {
        if (!repository.HasValidIdentity || !Guid.TryParseExact(repository.ConfigId.Value, "N", out var configId) || configId == Guid.Empty)
            throw new InvalidOperationException("CloudAdoption_IdentityUnsupported");
        using var held = await reader.AcquireAsync(token).ConfigureAwait(false);
        var descriptor = await reader.ReadDescriptorAsync(repository.Folder, token).ConfigureAwait(false);
        if (descriptor is null || !descriptor.AsSpan().SequenceEqual(HistoryRepositoryDescriptor.Create(repository.ConfigId).ToCanonicalBytes()))
            throw new InvalidDataException("CloudAdoption_CurrentHistoryRequired");
        var codec = new HistoryPackCodec();
        var remote = (await reader.ListPacksAsync(repository.ConfigId, token).ConfigureAwait(false)).ToHashSet();
        var packs = ImmutableArray.CreateBuilder<HistoryPackReadResult>();
        long totalBytes = 0;
        foreach (var packId in remote.OrderBy(id => id.ToString(), StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var bytes = await reader.DownloadPackAsync(repository.ConfigId, packId, token).ConfigureAwait(false);
            totalBytes += bytes.Length;
            if (totalBytes > HistoryMigrationBundleService.MaximumMetadataBytes)
                throw new InvalidDataException("CloudAdoption_CurrentHistoryRequired");
            var decoded = codec.Decode(bytes);
            if (decoded.Pack.PackId != packId) throw new InvalidDataException("CloudAdoption_CurrentHistoryRequired");
            packs.Add(decoded);
        }
        var confirmed = await reader.ListPacksAsync(repository.ConfigId, token).ConfigureAwait(false);
        var confirmedDescriptor = await reader.ReadDescriptorAsync(repository.Folder, token).ConfigureAwait(false);
        if (!remote.SetEquals(confirmed) || confirmedDescriptor is null || !descriptor.AsSpan().SequenceEqual(confirmedDescriptor))
            throw new InvalidDataException("CloudAdoption_HistoryChanged");
        var downloaded = packs.ToImmutable();
        new HistoryRepositoryValidator(codec).Validate(repository.ConfigId, downloaded);
        var facts = downloaded.SelectMany(pack => pack.Pack.Objects)
            .Where(item => item.SchemaVersion == 1 && HistoryObjectKinds.IsKnown(item.Kind))
            .DistinctBy(item => item.Key).Select(codec.DeserializeKnown).ToArray();
        var tips = HistoryBranchProjection.Build(facts.OfType<BranchUpdate>());
        var checkpoints = facts.OfType<SourceCheckpoint>().ToDictionary(checkpoint => checkpoint.CheckpointId);
        var origins = facts.OfType<SourceVersion>().GroupBy(version => version.SourceId).Select(group =>
        {
            var latest = group.OrderByDescending(item => item.CreatedAtUtc).ThenBy(item => item.VersionId.Value).First();
            var branches = tips.Where(branch => !branch.IsDeleted && !branch.IsMultiTip)
                .Select(branch => branch.Tips.Single()).Where(branch => branch.SourceId == group.Key)
                .Select(branch => (Branch: branch, Checkpoint: branch.TargetCheckpointId is { } checkpointId
                    && checkpoints.TryGetValue(checkpointId, out var checkpoint) ? checkpoint : null))
                .Where(item => item.Checkpoint?.SourceId == group.Key)
                .Select(item => new HistoryContinuationCandidate(item.Branch.BranchId, item.Branch.UpdateId,
                    item.Branch.Name, item.Checkpoint!.CheckpointId, item.Checkpoint.VersionId));
            return new CloudAdoptionOrigin(group.Key, latest.SourceDescriptorSnapshot.DisplayName,
                latest.SourceDescriptorSnapshot.PathHint, [.. branches]);
        }).OrderBy(source => source.Name, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var exactPacks = string.Join("\n", downloaded.Select(pack => pack.Pack.PackId + ":" + HistoryPackCodec.ComputeSha256(pack.OriginalBytes)));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repository.ConfigId + "\n" + exactPacks)));
        return new(target, repository, origins, downloaded, fingerprint);
    }
}
