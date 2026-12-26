using FolderRewind.Plugin.Runtime.Operations;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.Services.Plugins.V3;

// Only the Host maps a directory entry to a WinUI route. Plugin commands advertise plain localized text.
public sealed class PluginToolEntry
{
    internal PluginToolEntry(string name, string description, string glyph, string route, object target)
        => (Name, Description, Glyph, Route, Target) = (name, description, glyph, route, target);

    public string Name { get; }
    public string Description { get; }
    public string Glyph { get; }
    public string AutomationId => Target is TextToolTarget text ? $"TextToolEntry_{text.Owner.Value}_{text.Mode}" : "";
    internal string Route { get; }
    internal object Target { get; }
}

public sealed record PluginToolGroup(string Name, IReadOnlyList<PluginToolEntry> Entries);

internal static class PluginToolsCatalog
{
    internal static IReadOnlyList<PluginToolGroup> Read()
    {
        var result = new List<PluginToolGroup>();
        var terrain = TerrainTransferService.FindProviders().ToLookup(p => p.Plugin);
        var commands = new PluginToolCommands(PluginV3RuntimeService.Runtime);
        foreach (var id in PluginV3RuntimeService.GetActivePlugins())
        {
            if (PluginV3RuntimeService.FindManifest(id) is not { } manifest) continue;
            var entries = new List<PluginToolEntry>();
            foreach (var text in StandaloneTextTools.List(id, manifest))
                entries.Add(new(text.Title, text.Help, text.Icon, "TextTools", text));
            using var discovery = PluginV3RuntimeService.Runtime.TryAcquire<IDiscoveryCapability>(id);
            if (discovery?.Capability is IBrowsableDiscoveryCatalog)
            {
                AddWorldTool(WorldToolMode.Find, null, "\uE721");
                foreach (var kind in manifest.ConfigKinds.Select(k => k.Kind))
                {
                    using var map = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialPreviewCapability>(id, p => p.Kind == kind);
                    if (map?.Capability is not IStandaloneSpatialInspector) continue;
                    AddWorldTool(WorldToolMode.Browse, kind, "\uE707");
                    using var compare = PluginV3RuntimeService.Runtime.TryAcquire<ISpatialComparisonCapability>(id, p => p.Kind == kind);
                    if (compare is not null) AddWorldTool(WorldToolMode.Compare, kind, "\uE8AB");
                }
            }
            void AddWorldTool(WorldToolMode mode, ConfigKindRef? kind, string icon)
            {
                var target = new WorldToolTarget(id, manifest.Version, mode, kind);
                entries.Add(new(target.Title, target.Description, icon, "WorldTools", target));
            }
            foreach (var provider in terrain[id])
            {
                var title = I18n.GetString("Terrain_Title.Text");
                if (terrain[id].Count() > 1)
                {
                    var kind = manifest.ConfigKinds.FirstOrDefault(k => k.Kind == provider.Kind);
                    title += " · " + (kind is null ? provider.Kind.KindId : PluginV3RuntimeService.Resolve(kind.DisplayName));
                }
                entries.Add(new(title, I18n.GetString("Tools_TerrainDescription"), "\uE909", "TerrainTransfer", provider));
            }
            foreach (var command in commands.List(id))
                entries.Add(new(PluginV3RuntimeService.Resolve(command.Presentation.Name), PluginV3RuntimeService.Resolve(command.Presentation.Description),
                    "\uE74C", "PluginCommandTool", command));
            if (entries.Count != 0) result.Add(new(PluginV3RuntimeService.Resolve(manifest.Name), entries.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray()));
        }
        return result.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

}
