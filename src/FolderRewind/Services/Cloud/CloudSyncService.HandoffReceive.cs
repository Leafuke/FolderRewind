using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record CloudHandoffList(CloudJobTarget Target, ImmutableArray<HistoryHandoffCandidate> Latest,
    ImmutableArray<HistoryHandoffCandidate> Historical, int UnverifiedReceipts);

internal sealed record CloudHandoffRead(HistoryHandoffCandidate Candidate, ImmutableArray<HistoryPackReadResult> Packs);

public static partial class CloudSyncService
{
    internal static void RequireHandoffTarget(CloudJobTarget target) => RequireOfflineConnection(target);

    internal static async Task<CloudHandoffList> ListHandoffsAsync(BackupConfig config, SourceId source, CancellationToken token)
    {
        using var remote = await OpenHandoffReaderAsync(config, FreezeTarget(config), token).ConfigureAwait(false);
        return await remote.ListAsync(source, token).ConfigureAwait(false);
    }

    internal static async Task<HandoffReadSession> OpenHandoffReaderAsync(BackupConfig config, CloudJobTarget target, CancellationToken token)
    {
        RequireOfflineConnection(target);
        var prepared = await PrepareConnectionAsync(config, token).ConfigureAwait(false);
        var dependency = await AcquireHistoryDependencyAsync(prepared, token).ConfigureAwait(false);
        RcloneExecutionContext? connection = null;
        try
        {
            connection = CreateBoundConnection(prepared) ?? throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
            if (connection.RemoteRoot != target.RemoteRoot || connection.TargetRevisionEvidence != target.CredentialTargetRevision)
                throw new InvalidOperationException(I18n.GetString("CloudJob_TargetChanged"));
            connection.TargetGuard = () => RequireOfflineConnection(target);
            connection.TargetGuard();
            return new(target, connection, dependency, prepared.Cloud.TimeoutSeconds);
        }
        catch
        {
            connection?.Dispose();
            dependency?.Dispose();
            throw;
        }
    }

    // This session can be used while the native project and History mutation gates are held. It never imports Packs.
    internal sealed class HandoffReadSession(CloudJobTarget target, RcloneExecutionContext connection, IDisposable? dependency, int timeoutSeconds)
        : IDisposable
    {
        private const int MaximumReceipts = 10000;
        private readonly HistoryConfigId _config = new(target.ConfigId);
        internal RcloneNativeHistoryTransport PayloadTransport { get; } = new(connection, timeoutSeconds);

        internal async Task<CloudHandoffList> ListAsync(SourceId source, CancellationToken token)
        {
            var history = await ReadGraphAsync(token).ConfigureAwait(false);
            var graph = new HistoryHandoffRemoteGraph(_config, history.Packs, token);
            var candidates = new List<HistoryHandoffCandidate>();
            var unverified = 0;
            foreach (var branch in graph.BranchesFor(source).OrderBy(branch => branch.Value))
            {
                var ids = await ListReceiptsAsync(source, branch, MaximumReceipts - candidates.Count - unverified, token).ConfigureAwait(false);
                foreach (var id in ids)
                {
                    try
                    {
                        var candidate = await ReadReceiptAsync(graph, source, branch, id, token).ConfigureAwait(false);
                        if (candidate is null) unverified++;
                        else candidates.Add(candidate);
                    }
                    catch (Exception error) when (error is InvalidDataException or JsonException)
                    { unverified++; }
                }
            }
            connection.RequireUnchanged();
            connection.TargetGuard?.Invoke();
            var latest = graph.Latest(candidates, token);
            var latestIds = latest.Select(item => (item.Receipt.BranchId, item.Receipt.ReceiptId)).ToHashSet();
            return new(target, latest, [.. candidates.Where(item => !latestIds.Contains((item.Receipt.BranchId, item.Receipt.ReceiptId)))], unverified);
        }

        internal async Task<CloudHandoffRead> ReadFreshHandoffAsync(HistoryHandoffCandidate expected, bool requireSameTips, CancellationToken token)
        {
            var read = await ReadHandoffAsync(expected.Receipt, token).ConfigureAwait(false);
            if (!expected.Matches(read.Candidate, compareTips: requireSameTips))
                throw new InvalidOperationException(I18n.GetString("HistoryHandoff_Changed"));
            return read;
        }

        internal async Task<CloudHandoffRead> ReadHandoffAsync(HistoryHandoffReceipt receipt, CancellationToken token)
        {
            var history = await ReadGraphAsync(token).ConfigureAwait(false);
            var graph = new HistoryHandoffRemoteGraph(_config, history.Packs, token);
            var fresh = await ReadReceiptAsync(graph, receipt.SourceId, receipt.BranchId, receipt.ReceiptId, token).ConfigureAwait(false);
            if (fresh is null) throw new InvalidOperationException(I18n.GetString("HistoryHandoff_Changed"));
            connection.RequireUnchanged();
            connection.TargetGuard?.Invoke();
            return new(fresh, history.Packs);
        }

        private Task<CloudAdoptionHistory> ReadGraphAsync(CancellationToken token)
        {
            var discovery = CloudRepositoryDiscoveryTarget.FromConnection(connection, target.ProfileId, target.ProfileRevision);
            var repository = new DiscoveredCloudRepository(HistoryRepositoryPaths.EncodeConfigPathSegment(_config), _config, null, null);
            return CloudAdoptionHistoryReader.ReadAsync(discovery, repository, new RcloneCloudRepositoryDiscoveryReader(connection), token);
        }

        private async Task<IReadOnlyCollection<Guid>> ListReceiptsAsync(SourceId source, BranchId branch, int remaining, CancellationToken token)
        {
            var result = new HashSet<Guid>();
            try
            {
                var path = CloudRemotePath.Append(connection.RemoteRoot, HistoryHandoffReceiptCodec.Prefix(_config, source, branch).Split('/'));
                await RcloneConnectionService.RunLinesAsync(connection.CreateStartInfo(["lsf", path, "--files-only"]),
                    OnboardingOperationBudgets.RemoteBrowse, token, name =>
                    {
                        if (name.Length != 37 || !name.EndsWith(".json", StringComparison.Ordinal)
                            || !Guid.TryParseExact(name[..32], "N", out var id) || id == Guid.Empty || name != $"{id:N}.json") return;
                        result.Add(id);
                        if (result.Count > remaining) throw new IOException(I18n.GetString("CloudSetup_OutputTruncated"));
                    }).ConfigureAwait(false);
            }
            catch (RcloneProcessException error) when (error.ExitCode is 3 or 4 && result.Count == 0) { }
            return result;
        }

        private async Task<HistoryHandoffCandidate?> ReadReceiptAsync(HistoryHandoffRemoteGraph graph, SourceId source,
            BranchId branch, Guid id, CancellationToken token)
        {
            var key = HistoryHandoffReceiptCodec.Prefix(_config, source, branch) + $"/{id:N}.json";
            var path = CloudRemotePath.Append(connection.RemoteRoot, key.Split('/'));
            try
            {
                var bytes = await RcloneConnectionService.RunBytesAsync(connection.CreateStartInfo(["cat", path]),
                    OnboardingOperationBudgets.RemoteBrowse, token, HistoryHandoffReceiptCodec.MaximumBytes).ConfigureAwait(false);
                var receipt = HistoryHandoffReceiptCodec.Decode(bytes, _config, source, branch, id);
                return graph.Resolve(receipt, HistoryPackCodec.ComputeSha256(bytes), token);
            }
            catch (RcloneProcessException error) when (error.ExitCode is 3 or 4) { return null; }
        }

        public void Dispose()
        {
            connection.Dispose();
            dependency?.Dispose();
        }
    }
}
