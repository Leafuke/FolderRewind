using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FolderRewind.Services;

internal enum CloudAdoptionPhase { Prepared, HistoryInstalled, ConfigurationStaged, Active }
internal sealed record CloudAdoptionSource(string SourceId, string Name, string LocalPath, string? BranchUpdateId);
internal sealed record CloudAdoptionIntent(int FormatVersion, HistoryConfigId ConfigId, string Token,
    CloudRepositoryDiscoveryTarget Target, string RepositoryFolder, string ProjectName, string Parent,
    ImmutableArray<CloudAdoptionSource> Sources, string KindOwner, string KindId, bool IsEncrypted,
    string HistoryFingerprint, CloudAdoptionPhase Phase = CloudAdoptionPhase.Prepared, string ActivationId = "");

internal static class CloudAdoptionStateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Begin(string directory, CloudAdoptionIntent intent)
    {
        Validate(intent, intent.ConfigId);
        var registered = ReadRequired(directory, intent.ConfigId);
        if (registered is not null && registered != intent.Token)
            throw new InvalidOperationException("This project already has a pending adoption.");
        if (registered is null)
        {
            // This sidecar becomes authoritative before creating a formal repository.
            var path = PathFor(directory, intent.ConfigId, ".required");
            AtomicFileService.Write(path, stream =>
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write(intent.Token);
            });
        }
        Save(directory, intent);
    }

    internal static void Save(string directory, CloudAdoptionIntent intent)
    {
        Validate(intent, intent.ConfigId);
        if (ReadRequired(directory, intent.ConfigId) != intent.Token)
            throw new InvalidDataException("Adoption has no matching local permission requirement.");
        AtomicFileService.Write(PathFor(directory, intent.ConfigId, ".json"), stream => JsonSerializer.Serialize(stream, intent, Json));
    }

    internal static CloudAdoptionIntent? Load(string directory, HistoryConfigId id)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(PathFor(directory, id, ".json")); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var intent = JsonSerializer.Deserialize<CloudAdoptionIntent>(bytes, Json)
            ?? throw new InvalidDataException("Adoption intent is missing.");
        Validate(intent, id);
        return intent;
    }

    internal static string? RequiredToken(string directory, HistoryConfigId id, string? expectedToken = null)
        => RequiredIntent(directory, id, expectedToken)?.Token;

    internal static CloudAdoptionIntent? RequiredIntent(string directory, HistoryConfigId id, string? expectedToken)
    {
        var required = ReadRequired(directory, id);
        var intent = Load(directory, id);
        if (required != intent?.Token || !string.IsNullOrEmpty(expectedToken) && expectedToken != required)
            throw new InvalidDataException("The project's local adoption permission requirement is missing or does not match.");
        return intent;
    }

    // A crash between the required marker and the intent leaves the project fenced.
    // Only the explicit adoption path may resume that marker with a newly verified selection.
    internal static string? PendingTokenForResume(string directory, HistoryConfigId id)
        => ReadRequired(directory, id);

    private static string? ReadRequired(string directory, HistoryConfigId id)
    {
        string value;
        try { value = File.ReadAllText(PathFor(directory, id, ".required")); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (!Guid.TryParseExact(value, "N", out var token) || token == Guid.Empty)
            throw new InvalidDataException("Invalid adoption permission token.");
        return value;
    }

    private static void Validate(CloudAdoptionIntent intent, HistoryConfigId id)
    {
        if (intent.FormatVersion is not (1 or 2) || intent.ConfigId != id || !Guid.TryParseExact(intent.Token, "N", out var token) || token == Guid.Empty
            || !Guid.TryParseExact(id.Value, "N", out var config) || config == Guid.Empty
            || intent.Target is null || string.IsNullOrWhiteSpace(intent.Target.Key) || string.IsNullOrWhiteSpace(intent.Target.RemoteRoot)
            || string.IsNullOrWhiteSpace(intent.Target.TargetRevision) || string.IsNullOrWhiteSpace(intent.Target.CredentialRevision)
            || string.IsNullOrWhiteSpace(intent.ProjectName) || string.IsNullOrWhiteSpace(intent.KindOwner) || string.IsNullOrWhiteSpace(intent.KindId)
            || !Path.IsPathFullyQualified(intent.Parent)
            || intent.RepositoryFolder != HistoryRepositoryPaths.EncodeConfigPathSegment(id)
            || intent.Sources.IsDefaultOrEmpty || intent.Sources.Any(source => source is null || !Guid.TryParse(source.SourceId, out var parsed)
                || parsed == Guid.Empty || !Path.IsPathFullyQualified(source.LocalPath) || string.IsNullOrWhiteSpace(source.Name)
                || !Guid.TryParse(source.BranchUpdateId, out var branch) || branch == Guid.Empty)
            || intent.Sources.Select(source => Guid.Parse(source.SourceId)).Distinct().Count() != intent.Sources.Length
            || !Enum.IsDefined(intent.Phase) || intent.HistoryFingerprint is not { Length: 64 } || !intent.HistoryFingerprint.All(Uri.IsHexDigit)
            || intent.Phase >= CloudAdoptionPhase.ConfigurationStaged && !Guid.TryParseExact(intent.ActivationId, "N", out _))
            throw new InvalidDataException("Invalid cloud adoption intent.");
    }

    private static string PathFor(string directory, HistoryConfigId id, string suffix)
        => Path.Combine(directory, "migration", "adoptions", HistoryRepositoryPaths.EncodeConfigPathSegment(id) + suffix);
}
