using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.Packaging;
using FolderRewind.Services;
using FolderRewind.Services.Plugins;
using System;
using System.Linq;

namespace FolderRewind.ViewModels;

public sealed class PluginCenterItem
{
    internal PluginCenterItem(PluginStoreAssetItem? catalog, InstalledPluginInfo? local, int tab, bool detail)
    {
        Catalog = catalog;
        Local = local;
        IsDetail = detail;
        ShowSwitch = local != null && (detail || tab == 1);
        var comparable = local != null && catalog != null && !Manual;
        if (comparable && !Restart && PluginSemanticVersion.TryComparePrecedence(catalog!.Version, local!.Version, out var result))
        {
            HasUpdate = result > 0;
            Older = result < 0;
        }
        CanReinstall = comparable && catalog!.Version == local!.Version && !Restart
            && string.Equals(catalog.Sha256, local.PackageSha256, StringComparison.OrdinalIgnoreCase);
    }

    public PluginStoreAssetItem? Catalog { get; }
    public InstalledPluginInfo? Local { get; }
    public string Id => Local?.Id ?? Catalog!.PluginId;
    public bool IsDetail { get; }
    public bool IsList => !IsDetail;
    public bool Installed => Local != null;
    public bool ShowSwitch { get; }
    public bool Enabled => Local?.IsEnabled == true;
    public bool Restart => Local?.RequiresRestart == true;
    public bool CanToggle => !Restart && !NeedsRepair && PluginService.IsPluginSystemEnabled();
    public bool Manual => Local?.Provenance == PluginInstallProvenance.Manual;
    public bool HasUpdate { get; }
    private bool Older { get; }
    public bool CanReinstall { get; }
    public bool NeedsRepair => Local?.NeedsRepair == true;
    public bool CanRepair => NeedsRepair && !Restart && !string.IsNullOrEmpty(Local?.PackageSha256);
    public bool Locked => Local?.VersionLocked == true;
    public bool CanRollback => !Restart && Local?.RollbackVersion is not null;
    public bool ShowRecovery => Installed && (NeedsRepair || Locked || CanRollback);
    public string RecoveryInfo => Join(Environment.NewLine,
        NeedsRepair ? I18n.GetString("PluginRecovery_RepairInfo") : "",
        Locked ? I18n.Format("PluginRecovery_Locked", Local!.Version) : "",
        CanRollback ? I18n.Format("PluginRecovery_Available", Local!.RollbackVersion!) :
        NeedsRepair && !Restart ? I18n.GetString("PluginRecovery_NoEvidence") : "");
    public bool HasError => !string.IsNullOrWhiteSpace(Local?.LoadError);
    public bool Active => Enabled && !HasError && !Restart && PluginService.IsPluginSystemEnabled();
    public bool ShowMore => IsList || Installed;
    public bool ShowAdvanced => IsDetail && Installed;
    public double IconSize => IsDetail ? 80 : 56;
    public string Name => First(Local?.Name, Catalog?.Name, Id);
    public string Author => First(Local?.Author, Catalog?.Author);
    public string Description => First(Local?.Description, Catalog?.Description);
    public string Summary => Manual ? Description : First(Catalog?.Description, Description);
    public bool HasSummary => Summary.Length != 0;
    public string Source => I18n.GetString(Local?.Provenance switch
    {
        PluginInstallProvenance.Manual => "Center_Manual",
        PluginInstallProvenance.BundledOfficial => "Center_Bundled",
        _ => "Center_Official"
    });
    public string State => !Installed ? "" : I18n.GetString(Restart ? "PluginStorePage_RestartRequired.Text"
        : NeedsRepair ? "PluginRecovery_Damaged" : HasError ? "Center_LoadError" : Active ? "PluginStore_On" : "PluginStore_Off");

    public string Metadata
    {
        get
        {
            var version = "v" + (Local?.Version ?? Catalog!.Version);
            if (HasUpdate) version += " → v" + Catalog!.Version;
            return Join("  ·  ", Author, version, Locked ? I18n.GetString("PluginRecovery_Pin") : "",
                Manual ? Source : Older ? I18n.GetString("PluginStore_Older")
                : CanReinstall ? I18n.GetString("PluginStore_Current") : "");
        }
    }

    public string Primary => I18n.GetString(Restart ? "Center_Restart" : !Installed ? "PluginStorePage_Install.Content"
        : HasUpdate ? "PluginStore_Update" : "PluginStorePage_Enable.Content");
    public bool HasPrimary => Restart || !Installed || !NeedsRepair && (HasUpdate || (!Enabled && !ShowSwitch));
    public string MoreLabel => I18n.Format("Center_More", Name);
    public string Information => Join(Environment.NewLine, Description,
        I18n.Format("Center_Source", Source),
        Local == null ? "" : I18n.Format("Center_LocalVersion", Local.Version),
        Catalog == null || CanReinstall ? "" : I18n.Format("PluginStore_Version", Catalog.Version),
        Local?.RequiredApi == null ? "" : I18n.Format("Center_LocalRequirements", Local.Architectures, Local.RequiredApi),
        Catalog == null || CanReinstall ? "" : I18n.Format("Center_Requirements", string.Join(", ", Catalog.Architectures), Catalog.PluginApiMajor, Catalog.PluginApiMinor));
    public string Diagnostics => Join(Environment.NewLine, I18n.Format("Center_Id", Id),
        Local?.PackageSha256 is { } sha ? I18n.Format("Center_LocalHash", sha) : "",
        Catalog == null ? "" : I18n.Format("Center_CatalogHash", Catalog.Sha256),
        Local == null ? "" : I18n.Format("Center_Path", Local.InstallPath), Local?.LoadError);

    public bool Matches(string query) => new[] { Name, Id, Author, Summary, Description }
        .Any(s => s.Contains(query, StringComparison.CurrentCultureIgnoreCase));
    private static string First(params string?[] parts) => parts.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
    private static string Join(string sep, params string?[] parts) => string.Join(sep, parts.Where(s => !string.IsNullOrWhiteSpace(s)));
}
