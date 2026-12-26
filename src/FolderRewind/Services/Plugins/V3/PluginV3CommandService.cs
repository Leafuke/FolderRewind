using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Operations;
using FolderRewind.Services.Hotkeys;

namespace FolderRewind.Services.Plugins.V3;

public static class PluginV3CommandService
{
    private const string ActiveWorldBackupCommand = "hotbackup.active-world";

    public static void RegisterHotkeys(PluginId pluginId, string pluginName)
    {
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IPluginCommandCapability>(
            pluginId,
            CancellationToken.None);
        if (lease is null) return;
        var commands = lease.Capability.Commands
            .Where(value => !string.IsNullOrWhiteSpace(value.DefaultHotkey))
            .ToArray();
        foreach (var command in commands)
        {
            HotkeyManager.RegisterHandler(
                HotkeyId(command.Id),
                trigger => ExecuteCoreAsync(command.Id, new Dictionary<string, JsonElement>(),
                    trigger == HotkeyTrigger.GlobalHotkey, CancellationToken.None).AsTask());
        }
        HotkeyManager.RegisterDefinitions(commands.Select(command => CreateHotkeyDefinition(command, pluginId, pluginName)));
    }

    private static HotkeyDefinition CreateHotkeyDefinition(
        PluginCommandDescriptor command, PluginId pluginId, string pluginName)
    {
        // API 3 command descriptors contain plain text. Supply host translations for
        // the bundled plugin by stable identity, without changing its command contract.
        var resourcePrefix = command.Id.PluginId.Value == PluginV3OfflineUpgradeService.MineRewindId
            ? command.Id.CommandId switch
            {
                ActiveWorldBackupCommand => "Hotkeys_MineRewind_BackupActive",
                "hotrestore.active-world" => "Hotkeys_MineRewind_RestoreActive",
                _ => null
            }
            : null;
        return new HotkeyDefinition
        {
            Id = HotkeyId(command.Id),
            DisplayName = resourcePrefix is null
                ? command.DisplayName : I18n.GetString(resourcePrefix + "_DisplayName"),
            Description = resourcePrefix is null
                ? command.DisplayName : I18n.GetString(resourcePrefix + "_Description"),
            DefaultGesture = command.DefaultHotkey!,
            Scope = command.IsGlobalHotkey ? HotkeyScope.GlobalHotkey : HotkeyScope.Shortcut,
            OwnerPluginId = pluginId.Value,
            OwnerPluginName = pluginName
        };
    }

    public static void UnregisterHotkeys(PluginId pluginId)
        => HotkeyManager.UnregisterPluginHotkeys(pluginId.Value);

    private static string HotkeyId(PluginCommandId commandId)
        => $"plugin.{commandId.PluginId.Value}.{commandId.CommandId}";

    public static ValueTask<PluginCommandResult> ExecuteAsync(
        PluginCommandId commandId,
        IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(commandId, arguments, fromGlobalHotkey: false, cancellationToken);

    private static async ValueTask<PluginCommandResult> ExecuteCoreAsync(
        PluginCommandId commandId,
        IReadOnlyDictionary<string, JsonElement> arguments,
        bool fromGlobalHotkey,
        CancellationToken cancellationToken)
    {
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IPluginCommandCapability>(
            commandId.PluginId,
            cancellationToken)
            ?? throw new InvalidOperationException("The command owner is not active.");
        var command = lease.Capability.Commands.FirstOrDefault(value => value.Id == commandId)
            ?? throw new InvalidOperationException("The active plugin did not declare this command.");

        using var hotkeyBackup = fromGlobalHotkey && command.IsGlobalHotkey
            && commandId.PluginId.Value == PluginV3OfflineUpgradeService.MineRewindId
            && commandId.CommandId == ActiveWorldBackupCommand
                ? PluginV3HostServices.HotkeyBackupInvocation.TryCreate(lease.Context)
                : null;
        var result = await lease.Capability.ExecuteAsync(
            new PluginCommandRequest(commandId, arguments),
            hotkeyBackup?.Context ?? lease.Context).ConfigureAwait(false);

        if (hotkeyBackup is not null)
        {
            foreach (var diagnostic in result.Diagnostics)
                LogService.LogWarning($"event=minecraft.hotkey; stage=target_selection; reason={DiagnosticPrivacy.Text(diagnostic.Code)}; outcome={result.Outcome}",
                    nameof(PluginV3CommandService));
        }
        return result;
    }

    public static async ValueTask<(bool Handled, string Response)> TryExecuteKnotLinkAsync(
        string command,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken = default)
    {
        foreach (var pluginId in PluginV3RuntimeService.GetActivePlugins())
        {
            using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IKnotLinkIntegrationCapability>(
                pluginId,
                cancellationToken);
            if (lease is null || !lease.Capability.Commands.Any(value =>
                    KnotLinkCommandMatcher.Matches(value, command, arguments)))
                continue;
            var result = await lease.Capability.ExecuteAsync(command, arguments, lease.Context)
                .ConfigureAwait(false);
            var prefix = result.Outcome is OperationOutcome.Success or OperationOutcome.SuccessWithWarnings
                ? "OK:"
                : "ERROR:";
            if (TryString(result.Values, "data", out var data)) return (true, prefix + data);
            if (TryString(result.Values, "message", out var message)) return (true, prefix + message);
            var diagnostic = result.Diagnostics.FirstOrDefault();
            return (true, prefix + (diagnostic?.Code ?? result.Outcome.ToString()));
        }
        return (false, string.Empty);
    }

    public static async ValueTask<KnotLinkTarget> ResolveKnotLinkTargetAsync(string command,
        IReadOnlyDictionary<string, string> arguments, CancellationToken cancellationToken = default)
    {
        PluginService.Initialize();
        await PluginService.Initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
        KnotLinkTarget? target = null;
        var incompatibleOwners = new List<string>();
        foreach (var pluginId in PluginV3RuntimeService.GetActivePlugins())
        {
            using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IKnotLinkIntegrationCapability>(pluginId, cancellationToken);
            if (lease is null) continue;
            if (lease.Capability is not IKnotLinkTargetResolver resolver)
            {
                if (pluginId.Value == PluginV3OfflineUpgradeService.MineRewindId
                    || lease.Capability.Commands.Any(descriptor => KnotLinkCommandMatcher.Matches(descriptor, command, arguments)))
                    incompatibleOwners.Add($"{pluginId.Value} v{PluginV3RuntimeService.FindManifest(pluginId)?.Version}");
                continue;
            }
            if (!lease.Capability.Commands.Any(
                descriptor => descriptor.IsTargetSelector && KnotLinkCommandMatcher.Matches(descriptor, command, arguments))) continue;
            var result = await resolver.ResolveTargetAsync(command, arguments, lease.Context).ConfigureAwait(false);
            if (result.Target is null) throw new InvalidOperationException(
                result.Diagnostics.FirstOrDefault()?.Code ?? "knotlink.active_world_not_found");
            if (target is not null) throw new InvalidOperationException("knotlink.ambiguous_target_resolver");
            target = result.Target;
        }
        if (target is not null) return target;
        if (incompatibleOwners.Count > 0)
            throw new InvalidOperationException("knotlink.current_save_plugin_upgrade_required: "
                + I18n.Format("KnotLink_CurrentSavePluginUpgradeRequired", string.Join(", ", incompatibleOwners)));
        throw new InvalidOperationException("knotlink.current_save_unavailable: "
            + I18n.GetString("KnotLink_CurrentSavePluginUnavailable"));
    }

    private static bool TryString(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        out string value)
    {
        value = string.Empty;
        if (!values.TryGetValue(key, out var element) || element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString() ?? string.Empty;
        return true;
    }
}
