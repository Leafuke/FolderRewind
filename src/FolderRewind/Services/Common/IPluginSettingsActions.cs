using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal enum PluginSettingsAction
{
    OpenPluginFolder,
    RestartSafeMode,
    KnotLinkRestart,
    KnotLinkTest,
    MinecraftInteropStatus,
    KnotLinkSendCustom,
    KnotLinkStartServer,
    KnotLinkCheckServerUpdate,
    KnotLinkUpdateServer,
    ToggleKnotLink
}

internal sealed record PluginSettingsRequest(PluginSettingsAction Action, object? Parameter = null);

internal interface IPluginSettingsActions
{
    Task ExecuteAsync(PluginSettingsRequest request, CancellationToken token);
}
