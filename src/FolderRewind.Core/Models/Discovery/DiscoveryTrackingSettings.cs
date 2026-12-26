using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace FolderRewind.Models;

public enum DiscoveryTrackingMode
{
    Fixed,
    Notify,
    Automatic
}

/// <summary>Device-local discovery decisions. No directory access, credential or upload grants travel with a recipe.</summary>
public sealed class DiscoveryTrackingSettings
{
    public int Version { get; set; }
    public DiscoveryTrackingMode ExistingResources { get; set; } = DiscoveryTrackingMode.Notify;
    public DiscoveryTrackingMode NewInstances { get; set; } = DiscoveryTrackingMode.Notify;
    public bool UpgradeNoticePending { get; set; }
    public Dictionary<string, DiscoveryTrackingMode> ProjectModes { get; set; } = [];
    public HashSet<string> ExcludedResources { get; set; } = [];
    public HashSet<string> DeletedInstances { get; set; } = [];
    public HashSet<string> Acknowledged { get; set; } = [];

    // Older activations also persisted defaults. A true value cannot prove consent for automatic changes.
    public bool Initialize(bool newConfiguration, bool hasMineRewind,
        IReadOnlyDictionary<string, JsonElement>? legacySettings)
    {
        if (Version != 0) return false;
        var upgrade = !newConfiguration && (hasMineRewind || legacySettings is not null);
        ExistingResources = upgrade ? FromLegacy("AutoDiscoverSaves", true) : DiscoveryTrackingMode.Notify;
        NewInstances = upgrade ? FromLegacy("AutoCreateConfigs", false) : DiscoveryTrackingMode.Notify;
        UpgradeNoticePending = upgrade;
        Version = 1;
        return true;

        DiscoveryTrackingMode FromLegacy(string name, bool fallback)
        {
            if (legacySettings is not null && legacySettings.TryGetValue(name, out var setting))
                fallback = setting.ValueKind == JsonValueKind.True;
            return fallback ? DiscoveryTrackingMode.Notify : DiscoveryTrackingMode.Fixed;
        }
    }

    public DiscoveryTrackingMode ForProject(string projectId) =>
        Guard(ProjectModes.GetValueOrDefault(projectId, ExistingResources));

    public void Exclude(string path)
    {
        if (RootKey(path) is { } key) ExcludedResources.Add(key);
    }

    public bool WasExcluded(string path) => RootKey(path) is { } key && ExcludedResources.Contains(key);
    public void ForgetInstance(DiscoverySetIdentity identity) => DeletedInstances.Add(InstanceKey(identity));
    public bool WasDeleted(DiscoverySetIdentity identity) => DeletedInstances.Contains(InstanceKey(identity));
    public void ForgetPluginInstance(string owner, string id) => DeletedInstances.Add(Key("plugin", owner.ToUpperInvariant(), id));
    public bool WasPluginDeleted(string owner, string id) => DeletedInstances.Contains(Key("plugin", owner.ToUpperInvariant(), id));

    private static string? RootKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Key("root", Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    private static string InstanceKey(DiscoverySetIdentity identity) =>
        Key("instance", identity.ProviderId.ToUpperInvariant(), identity.DefinitionId, identity.SetId);

    public static string Key(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))));

    public DiscoveryTrackingSettings Copy() => new()
    {
        Version = Version, ExistingResources = ExistingResources, NewInstances = NewInstances,
        UpgradeNoticePending = UpgradeNoticePending,
        ProjectModes = new(ProjectModes ?? [], StringComparer.OrdinalIgnoreCase),
        ExcludedResources = new(ExcludedResources ?? [], StringComparer.Ordinal),
        DeletedInstances = new(DeletedInstances ?? [], StringComparer.Ordinal),
        Acknowledged = new(Acknowledged ?? [], StringComparer.Ordinal)
    };

    public DiscoveryTrackingSettings ForTransfer() => new()
    {
        Version = 1,
        ExistingResources = TransferredMode(ExistingResources),
        NewInstances = TransferredMode(NewInstances),
        ProjectModes = (ProjectModes ?? []).ToDictionary(pair => pair.Key, pair => TransferredMode(pair.Value),
            StringComparer.OrdinalIgnoreCase)
    };

    private static DiscoveryTrackingMode TransferredMode(DiscoveryTrackingMode mode) =>
        Guard(mode) == DiscoveryTrackingMode.Fixed ? DiscoveryTrackingMode.Fixed : DiscoveryTrackingMode.Notify;

    private static DiscoveryTrackingMode Guard(DiscoveryTrackingMode mode) =>
        Enum.IsDefined(mode) ? mode : DiscoveryTrackingMode.Fixed;
}
