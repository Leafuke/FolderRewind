using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace FolderRewind.Services;

internal sealed record CloudAdoptionCloudPermission(string ConfigId, string DescriptorSha256, string ProfileId,
    string ProfileRevision, string BindingRevision, string RemoteRoot, string TargetRevision, string CredentialLineage,
    string WorkingDirectory);
internal sealed record MigrationPermission(int FormatVersion, string ImportId, bool Backup, bool Cloud,
    CloudAdoptionCloudPermission? AdoptionCloud = null);

internal static class MigrationSetupStateStore
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    internal static bool IsPending(string directory, string id) => IsBackupPending(directory, id);
    internal static bool IsBackupPending(string directory, string id) => IsPendingSafely(directory, id, false);
    internal static bool IsCloudPending(string directory, string id) => IsPendingSafely(directory, id, true);
    internal static bool IsBackupPending(string directory, string id, string? expectedAdoptionToken)
        => IsPendingSafely(directory, id, false, expectedAdoptionToken);
    internal static bool IsCloudPending(string directory, string id, string? expectedAdoptionToken)
        => IsPendingSafely(directory, id, true, expectedAdoptionToken);
    internal static bool IsCloudPending(string directory, string id, string expectedAdoptionToken, CloudAdoptionCloudPermission current)
        => IsPendingSafely(directory, id, true, expectedAdoptionToken, current);
    // A round shares only the import registry. Permissions and adoption evidence are still per project.
    // The actual backup must always recheck with IsBackupPending after admission.
    internal static Func<string, string?, bool> CreateBackupRoundProbe(string directory)
    {
        var imports = new Lazy<IReadOnlyDictionary<HistoryConfigId, string>>(
            () => new ConfigImportTransactionStore(Path.Combine(directory, "config.json")).ReadPendingTokens());
        return (id, expected) => IsPendingSafely(directory, id, false, expected, imports: imports);
    }

    private static bool IsPendingSafely(string directory, string id, bool cloud, string? expectedAdoptionToken = null,
        CloudAdoptionCloudPermission? current = null, Lazy<IReadOnlyDictionary<HistoryConfigId, string>>? imports = null)
    {
        try { return IsCapabilityPending(directory, id, cloud, expectedAdoptionToken, current, imports); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        { return true; } // A damaged project record must not stop other projects' scheduler snapshots.
    }
    internal static void Validate(string directory, string id)
    {
        if (Token(directory, id) is not null) _ = Read(directory, id);
    }
    private static bool IsCapabilityPending(string directory, string id, bool cloud, string? expectedAdoptionToken,
        CloudAdoptionCloudPermission? current, Lazy<IReadOnlyDictionary<HistoryConfigId, string>>? imports)
    {
        var configId = new HistoryConfigId(id);
        var intent = CloudAdoptionStateStore.RequiredIntent(directory, configId, expectedAdoptionToken);
        if (intent is { Phase: not CloudAdoptionPhase.Active }) return true;
        var paths = HistoryRepositoryPaths.ForConfigDirectory(directory, configId);
        var history = new HistoryMigrationStateStore(configId, paths.LocalStateRoot).Load();
        if (history?.InitializationPending == true) return true;

        var adopted = intent?.Token;
        var token = adopted ?? (imports is null
            ? new ConfigImportTransactionStore(Path.Combine(directory, "config.json")).PendingToken(id)
            : imports.Value.GetValueOrDefault(configId));
        if (token is null && history?.ImportId.Length > 0) token = history.ImportId;
        if (token is not null)
        {
            var permissions = Read(directory, id);
            if (permissions is not null)
            {
                if (permissions.ImportId != token || !(cloud ? permissions.Cloud : permissions.Backup)) return true;
                if (adopted is not null && cloud && (current is null || permissions.AdoptionCloud != current)) return true;
            }
            else
            {
                if (adopted is not null) return true;
                // Preserve confirmations issued by the first migration implementation.
                var confirmed = PathFor(directory, id, ".confirmed");
                if (!File.Exists(confirmed) || File.ReadAllText(confirmed) != token) return true;
            }
        }
        return false;
    }
    internal static void Confirm(string directory, string id) => Grant(directory, id, true, true);
    internal static void Grant(string directory, string id, bool backup, bool cloud, CloudAdoptionCloudPermission? adoptionCloud = null)
    {
        lock (Sync)
        {
            var token = Token(directory, id);
            if (token is null) return;
            var adoption = CloudAdoptionStateStore.Load(directory, new(id));
            if (adoption is { Phase: not CloudAdoptionPhase.Active })
                throw new InvalidOperationException("Cloud project adoption has not finished activating.");
            if (adoption is not null && cloud && (adoptionCloud is null || adoptionCloud.ConfigId != adoption.ConfigId.Value))
                throw new InvalidOperationException("Cloud adoption requires approval for a verified repository target.");
            var previous = Read(directory, id);
            if (previous is null)
            {
                var legacy = PathFor(directory, id, ".confirmed");
                var confirmed = File.Exists(legacy) && File.ReadAllText(legacy) == token;
                previous = new(2, token, confirmed, confirmed);
            }
            if (previous.ImportId != token) previous = new(2, token, false, false);
            Write(directory, id, previous with { Backup = previous.Backup || backup, Cloud = previous.Cloud || cloud,
                AdoptionCloud = cloud ? adoptionCloud : previous.AdoptionCloud });
        }
    }
    internal static void Revoke(string directory, string id, bool backup, bool cloud)
    {
        lock (Sync)
        {
            var token = Token(directory, id);
            if (token is null) return;
            var previous = Read(directory, id) ?? new(2, token, !IsBackupPending(directory, id), !IsCloudPending(directory, id));
            if (previous.ImportId != token) previous = new(2, token, false, false);
            Write(directory, id, previous with { Backup = previous.Backup && !backup, Cloud = previous.Cloud && !cloud,
                AdoptionCloud = cloud ? null : previous.AdoptionCloud });
        }
    }
    internal static bool HasRequirement(string directory, string id) => Token(directory, id) is not null;
    private static string? Token(string directory, string id)
    {
        var adoptionToken = CloudAdoptionStateStore.RequiredToken(directory, new(id));
        if (adoptionToken is not null) return adoptionToken;
        var configToken = new ConfigImportTransactionStore(Path.Combine(directory, "config.json")).PendingToken(id);
        if (configToken is not null) return configToken;
        var paths = HistoryRepositoryPaths.ForConfigDirectory(directory, new HistoryConfigId(id));
        var historyToken = new HistoryMigrationStateStore(new(id), paths.LocalStateRoot).PermissionToken();
        return historyToken.Length > 0 ? historyToken : null;
    }
    private static MigrationPermission? Read(string directory, string id)
    {
        var path = PathFor(directory, id, ".permissions.json");
        if (!File.Exists(path)) return null;
        var value = JsonSerializer.Deserialize<MigrationPermission>(File.ReadAllBytes(path), Options);
        if (value is null || value.FormatVersion != 2 || !Guid.TryParseExact(value.ImportId, "N", out _))
            throw new InvalidDataException("Invalid migration permission record.");
        return value;
    }
    private static void Write(string directory, string id, MigrationPermission value)
        => AtomicFileService.Write(PathFor(directory, id, ".permissions.json"), stream => JsonSerializer.Serialize(stream, value, Options));
    private static string PathFor(string directory, string id, string suffix) => Path.Combine(directory, "migration", "projects",
        HistoryRepositoryPaths.EncodeConfigPathSegment(new HistoryConfigId(id)) + suffix);
}
