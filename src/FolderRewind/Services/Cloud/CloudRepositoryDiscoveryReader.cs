using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal interface ICloudRepositoryDiscoveryReader
{
    Task<IDisposable?> AcquireAsync(CancellationToken token);
    Task ListFoldersAsync(Action<string> observed, CancellationToken token);
    Task<byte[]?> ReadDescriptorAsync(string folder, CancellationToken token);
    Task<CloudRepositoryDisplay?> ReadDisplayAsync(HistoryConfigId id, CancellationToken token);
    Task<IReadOnlyList<PackId>> ListPacksAsync(HistoryConfigId id, CancellationToken token);
    Task<byte[]> DownloadPackAsync(HistoryConfigId id, PackId pack, CancellationToken token);
}

internal sealed class RcloneCloudRepositoryDiscoveryReader(
    RcloneExecutionContext context, Func<CancellationToken, Task<IDisposable?>>? acquire = null) : ICloudRepositoryDiscoveryReader
{
    private readonly RcloneNativeHistoryTransport _metadata = new(context, timeoutSeconds: 60);
    private string HistoryRoot => CloudRemotePath.Append(context.RemoteRoot, "_folderrewind", "history");

    public Task<IDisposable?> AcquireAsync(CancellationToken token)
        => acquire?.Invoke(token) ?? Task.FromResult<IDisposable?>(null);

    // rclone 负责后端分页。流读完整结果，出错时保留这一轮实际看到的目录。
    public Task ListFoldersAsync(Action<string> observed, CancellationToken token)
        => RcloneConnectionService.RunLinesAsync(context.CreateStartInfo(["lsf", HistoryRoot, "--dirs-only"]),
            OnboardingOperationBudgets.RemoteBrowse, token, line => observed(line.TrimEnd('/')));

    public async Task<byte[]?> ReadDescriptorAsync(string folder, CancellationToken token)
    {
        try
        {
            return await RcloneConnectionService.RunBytesAsync(
                context.CreateStartInfo(["cat", CloudRemotePath.Append(HistoryRoot, folder, "repository.json")]),
                OnboardingOperationBudgets.RemoteBrowse, token, 4096).ConfigureAwait(false);
        }
        catch (RcloneProcessException ex) when (ex.ExitCode is 3 or 4) { return null; }
    }

    public Task<CloudRepositoryDisplay?> ReadDisplayAsync(HistoryConfigId id, CancellationToken token)
        => CloudRepositoryDisplayService.ReadAsync(context, id, token);

    public Task<IReadOnlyList<PackId>> ListPacksAsync(HistoryConfigId id, CancellationToken token)
        => _metadata.ListPacksAsync(id, token);

    public Task<byte[]> DownloadPackAsync(HistoryConfigId id, PackId pack, CancellationToken token)
        => _metadata.DownloadPackAsync(id, pack, token);
}
