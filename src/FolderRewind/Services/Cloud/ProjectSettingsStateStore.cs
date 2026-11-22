using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FolderRewind.Services;

internal enum ProjectSettingsPublicationPhase { Prepared, Failed, Verified }
internal sealed record ProjectSettingsConsent(string Epoch, ProjectSettingsFields Fields, string LocalGeneration);
internal sealed record ProjectSettingsPublicationIntent(string JobId, string ConsentEpoch, string SnapshotId, DateTimeOffset CreatedAtUtc,
    ProjectSettingsContent Content, byte[]? Bytes = null, ProjectSettingsPublicationPhase Phase = ProjectSettingsPublicationPhase.Prepared,
    string? Diagnostic = null, long Sequence = 0);

internal sealed class ProjectSettingsStateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _directory;
    private readonly string _generationPath;
    private readonly HistoryConfigId _id;

    internal ProjectSettingsStateStore(string directory, HistoryConfigId id, string targetKey)
    {
        if (targetKey is not { Length: 64 } || !targetKey.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid project settings target.");
        _id = id;
        var project = ProjectDirectory(directory, id);
        _directory = Path.Combine(project, targetKey);
        _generationPath = Path.Combine(project, "consent-generation.json");
    }

    internal ProjectSettingsConsent? LoadConsent()
    {
        var value = Read<ProjectSettingsConsent>(Path.Combine(_directory, "consent.json"));
        if (value is not null && (!ProjectSettingsSnapshotCodec.IsId(value.Epoch) || !ProjectSettingsSnapshotCodec.IsId(value.LocalGeneration)
            || (value.Fields & ~ProjectSettingsSnapshotCodec.AllFields) != 0))
            throw Invalid();
        return value?.LocalGeneration == Read<string>(_generationPath) ? value : null;
    }

    internal ProjectSettingsConsent SetConsent(ProjectSettingsFields fields)
    {
        if ((fields & ~ProjectSettingsSnapshotCodec.AllFields) != 0) throw new ArgumentException("Invalid project settings fields.");
        var generation = Read<string>(_generationPath);
        if (generation is null)
        {
            generation = Guid.NewGuid().ToString("N");
            Write(_generationPath, generation);
        }
        if (!ProjectSettingsSnapshotCodec.IsId(generation)) throw Invalid();
        var value = new ProjectSettingsConsent(Guid.NewGuid().ToString("N"), fields, generation);
        Write(Path.Combine(_directory, "consent.json"), value);
        return value;
    }

    internal static void Revoke(string directory, HistoryConfigId id)
        => Write(Path.Combine(ProjectDirectory(directory, id), "consent-generation.json"), Guid.NewGuid().ToString("N"));

    internal void SaveCatalog(ProjectSettingsCatalog catalog)
        => Write(Path.Combine(_directory, "catalog.json"), catalog.All);

    internal ProjectSettingsCatalog? LoadCatalog()
    {
        var candidates = Read<ProjectSettingsSnapshot[]>(Path.Combine(_directory, "catalog.json"), 64 * 1024 * 1024);
        if (candidates is null) return null;
        foreach (var candidate in candidates)
        {
            if (candidate.ConfigId != _id) throw Invalid();
            _ = ProjectSettingsSnapshotCodec.Encode(candidate);
        }
        return ProjectSettingsSnapshotCodec.Project(candidates);
    }

    internal ProjectSettingsPublicationIntent? Load(string jobId)
    {
        var value = Read<ProjectSettingsPublicationIntent>(IntentPath(jobId));
        if (value is not null && value.JobId != jobId) throw Invalid();
        if (value is not null) Validate(value);
        return value;
    }

    internal IReadOnlyList<ProjectSettingsPublicationIntent> LoadAll()
    {
        var root = Path.Combine(_directory, "jobs");
        if (!Directory.Exists(root)) return [];
        var files = Directory.EnumerateFiles(root, "*.json").Take(20_001).ToArray();
        if (files.Length > 20_000) throw Invalid();
        return files.Select(path => Load(Path.GetFileNameWithoutExtension(path))!)
            .Where(value => value is not null).OrderBy(value => value.Sequence).ToArray();
    }

    internal void Save(ProjectSettingsPublicationIntent intent)
    {
        Validate(intent);
        Write(IntentPath(intent.JobId), intent);
    }

    private void Validate(ProjectSettingsPublicationIntent intent)
    {
        if (!ProjectSettingsSnapshotCodec.IsId(intent.ConsentEpoch) || !ProjectSettingsSnapshotCodec.IsId(intent.SnapshotId)
            || intent.CreatedAtUtc.Offset != TimeSpan.Zero || intent.CreatedAtUtc == default || intent.Sequence < 0 || !Enum.IsDefined(intent.Phase)
            || intent.Phase == ProjectSettingsPublicationPhase.Verified && intent.Bytes is null)
            throw Invalid();
        var content = ProjectSettingsSnapshotCodec.Fingerprint(intent.Content);
        if (intent.Bytes is { } bytes && content != ProjectSettingsSnapshotCodec.Decode(bytes, _id, intent.SnapshotId).ContentSha256)
            throw Invalid();
    }

    private string IntentPath(string jobId)
    {
        if (jobId is not { Length: > 0 and <= 128 } || jobId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw Invalid();
        return Path.Combine(_directory, "jobs", jobId + ".json");
    }

    private static string ProjectDirectory(string directory, HistoryConfigId id)
        => Path.Combine(Path.GetFullPath(directory), "cloud-project-settings-v1", HistoryRepositoryPaths.EncodeConfigPathSegment(id));

    private static T? Read<T>(string path, int maximumBytes = ProjectSettingsSnapshotCodec.MaxSnapshotBytes * 3) where T : class
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > maximumBytes) throw Invalid();
        return JsonSerializer.Deserialize<T>(stream, Json) ?? throw Invalid();
    }

    private static void Write<T>(string path, T value)
        => AtomicFileService.Write(path, stream => JsonSerializer.Serialize(stream, value, Json));
    private static InvalidDataException Invalid() => new("The local portable settings publication record is invalid.");
}
