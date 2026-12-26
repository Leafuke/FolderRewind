using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.Artifacts;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

// 既有 Native History 服务的 rclone 适配器；共用一个不可变任务上下文。
public sealed class RcloneNativeHistoryTransport(RcloneExecutionContext context, int timeoutSeconds = 600, bool verifyAfterUpload = false)
    : IHistoryMetadataTransport, IHistoryReplicaTransport, FolderRewind.Plugin.Runtime.Artifacts.INativeArtifactObjectTransport
{
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 86400));
    internal Func<CloudJobPhase, CancellationToken, Task>? ObserveJobPhase { get; set; }
    internal Func<CancellationToken, Task>? BeforeLocalUpload { get; set; }
    private string Append(params string[] parts) => CloudRemotePath.Append(context.RemoteRoot, parts);
    private RcloneArtifactObjectTransport Objects => new(key => Append("_folderrewind", "artifact-objects", key),
        CopyPayloadAsync, CheckPayloadAsync, DownloadReservedObjectAsync);
    public Task<bool> HasVerifiedObjectAsync(string key, long size, string sha256, CancellationToken token) => Objects.HasVerifiedObjectAsync(key, size, sha256, token);
    public Task<bool> HasVerifiedObjectAsync(string key, long size, string sha256, string? localPath, CancellationToken token) => Objects.HasVerifiedObjectAsync(key, size, sha256, localPath, token);
    public Task UploadObjectAsync(string key, string path, long size, string sha256, FolderRewind.Plugin.Runtime.Artifacts.ArtifactTransferBudget budget, CancellationToken token) => Objects.UploadObjectAsync(key, Path.GetFullPath(path), size, sha256, budget, token);
    public Task DownloadObjectAsync(string key, string path, long expectedLength, FolderRewind.Plugin.Runtime.Artifacts.ArtifactTransferBudget budget, CancellationToken token) => Objects.DownloadObjectAsync(key, path, expectedLength, budget, token);
    private string HistoryRoot(HistoryConfigId id) => Append("_folderrewind", "history", HistoryRepositoryPaths.EncodeConfigPathSegment(id));
    private string PackPath(HistoryConfigId id, PackId pack) => HistoryRoot(id) + "/packs/" + pack.ToString()[..2] + "/" + pack + ".frpack";
    private string ReplicaRoot(ReplicaId id) => Append("_folderrewind", "replicas", id.ToString());
    public async Task<byte[]?> ReadDescriptorAsync(HistoryConfigId id, CancellationToken token)
    {
        try { return await ReadBytesAsync(HistoryRoot(id) + "/repository.json", token).ConfigureAwait(false); }
        catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return null; }
    }
    public Task CreateDescriptorOnceAsync(HistoryConfigId id, byte[] bytes, CancellationToken token) => WriteOnceAsync(HistoryRoot(id) + "/repository.json", bytes, token);
    public async Task<IReadOnlyList<PackId>> ListPacksAsync(HistoryConfigId id, CancellationToken token)
    {
        var packs = new HashSet<PackId>();
        // 完整仓库枚举独立于交互式浏览预算；有界流式读取，达到容量即失败，绝不以截断集合做 union。
        await RcloneConnectionService.RunLinesAsync(context.CreateStartInfo(["lsf", HistoryRoot(id), "--files-only", "--recursive"]), _timeout, token, line =>
        {
            if (!line.EndsWith(".frpack", StringComparison.OrdinalIgnoreCase)) return;
            var name = line.Split('/').Last();
            var pack = PackId.Parse(name[..^7]);
            if (line != "packs/" + pack.ToString()[..2] + "/" + pack + ".frpack")
                throw new InvalidDataException("Commit Pack path does not match its identity.");
            packs.Add(pack);
            if (packs.Count > 200000) throw new IOException(I18n.GetString("CloudSetup_OutputTruncated"));
        }).ConfigureAwait(false);
        return packs.OrderBy(p => p.ToString(), StringComparer.Ordinal).ToArray();
    }
    public async Task<byte[]> DownloadPackAsync(HistoryConfigId id, PackId pack, CancellationToken token)
    {
        try { return await ReadBytesAsync(PackPath(id, pack), token).ConfigureAwait(false); }
        catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4)
        { throw new FileNotFoundException("The listed cloud Pack is missing.", ex); }
    }
    public Task UploadPackOnceAsync(HistoryConfigId id, PackId pack, byte[] bytes, CancellationToken token) => WriteOnceAsync(PackPath(id, pack), bytes, token);
    public async Task UploadAsync(ReplicaId id, string localPath, CancellationToken token)
    {
#if NATIVE_ARTIFACT_ACCEPTANCE
        Development.NativeArtifactAcceptance.Observe("CloudDescriptor:before");
#endif
        await CopyPayloadAsync(Path.GetFullPath(localPath), ReplicaRoot(id) + "/payload", true, token).ConfigureAwait(false);
#if NATIVE_ARTIFACT_ACCEPTANCE
        Development.NativeArtifactAcceptance.Observe("CloudDescriptor:after");
#endif
    }
    private async Task CopyPayloadAsync(string source, string destination, bool immutable, CancellationToken token)
    {
        if (ObserveJobPhase is not null) await ObserveJobPhase(CloudJobPhase.Uploading, token).ConfigureAwait(false);
        await CopyFileAsync(source, destination, immutable, token, payload: true).ConfigureAwait(false);
    }
    public Task<HistoryReplicaCheck> VerifyRemoteAsync(HistoryReplicaManifest expected, string? localPath, CancellationToken token)
        => CheckPayloadAsync(ReplicaRoot(expected.ReplicaId) + "/payload", expected.Size, expected.StorageSha256, localPath, token);
    private async Task<HistoryReplicaCheck> CheckPayloadAsync(string remote, long size, string sha256, string? localPath, CancellationToken token)
    {
        if (ObserveJobPhase is not null)
            await ObserveJobPhase(verifyAfterUpload ? CloudJobPhase.Verifying : CloudJobPhase.Checking, token).ConfigureAwait(false);
        return await new RcloneRemotePayloadVerifier(RunAsync, verifyAfterUpload)
            .VerifyAsync(remote, size, sha256, localPath, token).ConfigureAwait(false);
    }
    public async Task CommitManifestOnceAsync(HistoryReplicaManifest manifest, CancellationToken token)
    {
#if NATIVE_ARTIFACT_ACCEPTANCE
        Development.NativeArtifactAcceptance.Observe("CloudManifest:before");
#endif
        await WriteOnceAsync(ReplicaRoot(manifest.ReplicaId) + "/manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, RcloneTransportJsonContext.Default.HistoryReplicaManifest), token).ConfigureAwait(false);
#if NATIVE_ARTIFACT_ACCEPTANCE
        Development.NativeArtifactAcceptance.Observe("CloudManifest:after");
#endif
    }
    public async Task<HistoryReplicaManifest?> ReadManifestAsync(ReplicaId replicaId, CancellationToken token)
    {
        try
        {
            var bytes = await RcloneConnectionService.RunBytesAsync(context.CreateStartInfo(["cat", ReplicaRoot(replicaId) + "/manifest.json"]), _timeout, token, 64 * 1024).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().Any(p =>
                p.Name is not ("representationId" or "replicaId" or "artifactRootId" or "objectKey" or "size" or "storageSha256")))
                throw new InvalidDataException("[cloud.manifest-invalid] Unsupported replica manifest format.");
            return JsonSerializer.Deserialize(bytes, RcloneTransportJsonContext.Default.HistoryReplicaManifest)
                ?? throw new InvalidDataException("[cloud.manifest-invalid] Empty replica manifest.");
        }
        catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return null; }
        catch (JsonException ex) { throw new InvalidDataException("[cloud.manifest-invalid] " + CloudCommandSecurity.Redact(ex.Message), ex); }
    }
    public Task DownloadAsync(HistoryReplicaManifest manifest, string stagingPath, CancellationToken token)
    {
        if (manifest.Size < 0 || manifest.ArtifactRootId is not null && (manifest.Size is < 1 or > 16 * 1024 * 1024))
            throw new InvalidDataException("Invalid cloud payload size.");
        if (manifest.Size > 16L * 1024 * 1024 * 1024)
            return CopyFileAsync(ReplicaRoot(manifest.ReplicaId) + "/payload", Path.GetFullPath(stagingPath), false, token);
        return DownloadBoundedAsync(ReplicaRoot(manifest.ReplicaId) + "/payload", stagingPath, manifest.Size,
            new FolderRewind.Plugin.Runtime.Artifacts.ArtifactTransferBudget(manifest.Size), token);
    }

    internal Task<bool> VerifyReplicaContentAsync(HistoryReplicaManifest manifest, CancellationToken token)
        => VerifyContentAsync(ReplicaRoot(manifest.ReplicaId) + "/payload", manifest.Size, manifest.StorageSha256, token);

    internal Task<bool> VerifyObjectContentAsync(string key, long size, string hash, CancellationToken token)
        => VerifyContentAsync(Append("_folderrewind", "artifact-objects", ArtifactPathRules.NormalizeRelativePath(key)), size, hash, token);

    private async Task<bool> VerifyContentAsync(string remote, long size, string hash, CancellationToken token)
    {
        if (size < 0 || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) return false;
        var stat = await new RcloneRemotePayloadVerifier(RunAsync, true).VerifyAsync(remote, size, hash, null, token).ConfigureAwait(false);
        if (!stat.Success) return false;
        if (stat.Kind == HistoryReplicaCheckKind.Hash) return true; // With no local input, only an exact SHA-256 can yield Hash.
        var output = await RunAsync(["hashsum", "SHA-256", remote, "--download"], token).ConfigureAwait(false);
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return lines is [{ Length: > 64 } result] && char.IsWhiteSpace(result[64])
            && StringComparer.OrdinalIgnoreCase.Equals(result[..64], hash);
    }
    private Task<string> RunAsync(IReadOnlyList<string> arguments, CancellationToken token)
        => RcloneConnectionService.RunAsync(context.CreateStartInfo(arguments), _timeout, token);
    private async Task CopyFileAsync(string source, string destination, bool immutable, CancellationToken token, bool payload = false)
    {
        var start = await PrepareCopyFileAsync(source, destination, immutable, token, payload).ConfigureAwait(false);
        _ = await RcloneConnectionService.RunAsync(start, _timeout, token).ConfigureAwait(false);
    }

    private async Task<ProcessStartInfo> PrepareCopyFileAsync(string source, string destination, bool immutable, CancellationToken token, bool payload = false)
    {
        token.ThrowIfCancellationRequested();
        if (Path.IsPathFullyQualified(source))
        {
            if (PreviewStoragePaths.IsReserved(source))
                throw new IOException(I18n.GetString("Preview_CloudWorkspaceRejected"));
            if ((File.GetAttributes(source) & FileAttributes.Directory) != 0)
                throw new InvalidDataException(I18n.GetString("Cloud_SourceFileRequired"));
            if (BeforeLocalUpload is not null) await BeforeLocalUpload(token).ConfigureAwait(false);
        }
        // 历史载荷、对象与元数据均是单文件；目录过滤器会使 rclone 拒绝单文件 copyto。
        // 预览目录由 Host 在入口拒绝，目录同步的排除规则仍由对应的目录传输路径负责。
        var arguments = new List<string> { "copyto", source, destination };
        // 载荷的上传后检查由项目策略统一执行，避免 rclone 另做一次哈希或大小校验。
        if (payload) { arguments.Add("--ignore-checksum"); arguments.Add("--ignore-size"); }
        // copyto 的单文件路径不能仅依赖 --immutable；跳过已存在目标后仍按项目策略检查。
        if (immutable) { arguments.Add("--immutable"); arguments.Add("--ignore-existing"); }
        return context.CreateStartInfo(arguments);
    }
    private async Task<byte[]> ReadBytesAsync(string remote, CancellationToken token, int maximumBytes = 64 * 1024 * 1024)
        => await RcloneConnectionService.RunBytesAsync(context.CreateStartInfo(["cat", remote]), _timeout, token, maximumBytes).ConfigureAwait(false);
    private Task DownloadBoundedAsync(string remote, string path, long expectedLength,
        FolderRewind.Plugin.Runtime.Artifacts.ArtifactTransferBudget budget, CancellationToken token)
        => RcloneConnectionService.RunToFileAsync(context.CreateStartInfo(["cat", remote]), _timeout, token, path, expectedLength, budget);
    private Task DownloadReservedObjectAsync(string remote, string path, long expectedLength,
        FolderRewind.Plugin.Runtime.Artifacts.ArtifactTransferBudget budget, CancellationToken token)
        => RcloneConnectionService.RunToReservedFileAsync(context.CreateStartInfo(["cat", remote]), _timeout, token, path, expectedLength, budget);
    internal async Task WriteOnceAsync(string remote, byte[] bytes, CancellationToken token)
    {
        await using var work = await OwnedArtifactTemporaryWorkspace.CreateAsync(TemporaryRoot, token);
        var temporary = Path.Combine(work.Root, "payload");
        using var space = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(temporary, bytes.LongLength));
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            var copy = await PrepareCopyFileAsync(temporary, remote, true, token).ConfigureAwait(false);
            RcloneProcessException? copyFailure = null;
            try { await RcloneConnectionService.RunAsync(copy, _timeout, token).ConfigureAwait(false); }
            catch (RcloneProcessException error) { copyFailure = error; }

            // A copy can fail after the remote accepted the bytes. Read back the same key before deciding the outcome.
            var readBack = context.CreateStartInfo(["cat", remote]);
            byte[] existing;
            try
            {
                existing = await RcloneConnectionService.RunBytesAsync(readBack, _timeout, token, bytes.Length).ConfigureAwait(false);
            }
            catch (IOException verificationError)
            {
                if (copyFailure is not null)
                    throw new RcloneProcessException(copyFailure.ExitCode,
                        I18n.GetString("CloudHistory_ObjectWriteFailed") + " " + copyFailure.Message,
                        new AggregateException(copyFailure, verificationError));

                var message = I18n.GetString("CloudHistory_ObjectReadBackFailed") + " " + CloudCommandSecurity.Redact(verificationError.Message);
                if (verificationError is RcloneProcessException readFailure)
                    throw new RcloneProcessException(readFailure.ExitCode, message, verificationError);
                throw new IOException(message, verificationError);
            }
            if (!existing.AsSpan().SequenceEqual(bytes))
                throw new IOException("Remote immutable history object differs.", copyFailure);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private string TemporaryRoot => Path.Combine(context.TaskRoot, "native-transfers");

    internal async Task<byte[]?> ReadHandoffReceiptAsync(HistoryHandoffReceipt receipt, CancellationToken token)
    {
        try { return await ReadBytesAsync(Append(HistoryHandoffReceiptCodec.Key(receipt)), token, HistoryHandoffReceiptCodec.MaximumBytes).ConfigureAwait(false); }
        catch (RcloneProcessException error) when (error.ExitCode is 3 or 4 && CloudFailurePresentation.Kind(error) is "Unknown" or "History") { return null; }
    }

    internal Task WriteHandoffReceiptOnceAsync(HistoryHandoffReceipt receipt, byte[] canonical, CancellationToken token)
        => WriteOnceAsync(Append(HistoryHandoffReceiptCodec.Key(receipt)), canonical, token);
}

[JsonSerializable(typeof(HistoryReplicaManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class RcloneTransportJsonContext : JsonSerializerContext;

public sealed class RcloneProcessException : IOException
{
    public RcloneProcessException(int exitCode, string message) : this(exitCode, message, null) { }

    internal RcloneProcessException(int exitCode, string message, Exception? innerException) : base(message, innerException)
        => ExitCode = exitCode;

    public int ExitCode { get; }
}
