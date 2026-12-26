using FolderRewind.History.Domain;
using FolderRewind.Models;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class CloudSyncService
{
    internal static async Task<CloudProjectShareScope> PreviewProjectShareAsync(BackupConfig config, CancellationToken token)
    {
        var target = FreezeTarget(config);
        var prepared = await PrepareConnectionAsync(config, token).ConfigureAwait(false);
        using var dependency = await AcquireHistoryDependencyAsync(prepared, token).ConfigureAwait(false);
        using var context = CreateBoundConnection(prepared) ?? throw new System.InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
        context.TargetGuard = () => RequireOfflineConnection(target);
        return await new CloudProjectShareService(ConfigService.ConfigDirectory).PreviewAsync(context,
            new HistoryConfigId(config.Id), prepared.Cloud.TimeoutSeconds, token).ConfigureAwait(false);
    }
}
