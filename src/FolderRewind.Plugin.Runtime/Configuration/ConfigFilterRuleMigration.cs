using System.Text.Json;
using System.Text.Json.Nodes;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Plugin.Runtime.Configuration;

internal static class ConfigFilterRuleMigration
{
    internal static bool Upgrade(JsonObject root)
    {
        var changed = !ConfigDocumentValidator.TryGetInt(root, ConfigSchema.VersionPropertyName, out var version)
            || version != ConfigSchema.CurrentVersion;
        // Hosts through 1.10 cannot honor device-local protection across shared roots.
        root[ConfigSchema.VersionPropertyName] = ConfigSchema.CurrentVersion;
        // Retired root collections must not be deserialized, validated as live projects,
        // or re-emitted as extension data. A change goes through the recovery-copy gate.
        foreach (var key in root.Select(pair => pair.Key).Where(key =>
            key.Equals("Templates", StringComparison.OrdinalIgnoreCase)
            || key.Equals("BackupPresets", StringComparison.OrdinalIgnoreCase)).ToArray())
            changed |= root.Remove(key);
        if (ConfigDocumentValidator.Get(root, "BackupConfigs") is not JsonArray entries) return changed;
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (ConfigDocumentValidator.Get(entry, "Filters") is not JsonObject filters) continue;
            foreach (var list in new[] { "Blacklist", "BackupWhitelist", "RestoreWhitelist" })
            {
                if (ConfigDocumentValidator.Get(filters, list) is not JsonArray rules) continue;
                for (var index = 0; index < rules.Count; index++)
                {
                    if (rules[index] is not JsonValue value || !value.TryGetValue<string>(out var pattern)) continue;
                    rules[index] = JsonSerializer.SerializeToNode(PathFilterRule.Legacy(pattern));
                    changed = true;
                }
            }
        }
        return changed;
    }
}
