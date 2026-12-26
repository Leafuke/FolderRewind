using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Plugin.Runtime.Operations;

public sealed record PluginToolCommand(PluginCommandId Id, string Version, PluginToolPresentation Presentation);

public sealed class PluginToolCommands(PluginRuntimeManager runtime)
{
    public IReadOnlyList<PluginToolCommand> List(PluginId owner)
    {
        using var lease = runtime.TryAcquireOperation(owner);
        if (lease?.Manifest is not { } manifest || lease.Find<IPluginCommandCapability>(_ => true) is not { } commands)
            return [];
        return commands.Commands.Where(c => c.Id.PluginId == owner && c.Tool is not null)
            .Select(c => new PluginToolCommand(c.Id, manifest.Version, new(Copy(c.Tool!.Name), Copy(c.Tool.Description)))).ToArray();
    }

    private static LocalizedText Copy(LocalizedText text) => new(text.Default, new Dictionary<string, string>(text.Translations));

    // Reacquire the active provider when Run is pressed. Merely browsing its directory holds no lease.
    public async ValueTask<PluginCommandResult?> TryRunAsync(PluginToolCommand tool, CancellationToken token)
    {
        using var lease = runtime.TryAcquireOperation(tool.Id.PluginId, token);
        if (lease?.Manifest?.Version != tool.Version || lease?.Find<IPluginCommandCapability>(_ => true) is not { } commands
            || !commands.Commands.Any(c => c.Id == tool.Id && c.Tool is not null)) return null;
        var result = await commands.ExecuteAsync(new(tool.Id, new Dictionary<string, JsonElement>()), lease.Context).ConfigureAwait(false);
        return new(result.Outcome, result.Values.ToDictionary(p => p.Key, p => p.Value.Clone()),
            result.Diagnostics.Select(d => d with { Arguments = new Dictionary<string, string>(d.Arguments) }).ToArray());
    }
}
