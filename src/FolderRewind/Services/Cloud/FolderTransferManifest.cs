using FolderRewind.Plugin.Runtime.Artifacts;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FolderRewind.Services;

internal sealed record FolderTransferEntry(string Path, bool Directory, long Size, string? Sha256);
internal sealed record FolderTransferManifest(int Version, Guid TransferId, string Name, FolderTransferEntry[] Entries)
{
    internal const int MaximumEntries = 100_000;
    internal const int MaximumManifestBytes = 16 * 1024 * 1024;
    internal const long MaximumBytes = 16L * 1024 * 1024 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal long TotalBytes => Entries.Sum(entry => entry.Size);

    internal static void RequireName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith(' ') || name.EndsWith('.')
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw new InvalidDataException(I18n.GetString("FolderTransfer_InvalidName"));
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && "0123456789¹²³".Contains(stem[3]))
            throw new InvalidDataException(I18n.GetString("FolderTransfer_InvalidName"));
    }

    internal void Validate(Guid expected, bool requireHashes = true)
    {
        if (expected == Guid.Empty || Version != 1 || TransferId != expected || Entries is null || Entries.Length > MaximumEntries)
            throw Invalid();
        RequireName(Name);
        var names = new Dictionary<string, FolderTransferEntry>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in Entries)
        {
            if (entry is null || string.IsNullOrEmpty(entry.Path) || entry.Path.Length > 4096
                || entry.Path != ArtifactPathRules.NormalizeRelativePath(entry.Path) || !names.TryAdd(entry.Path, entry))
                throw Invalid();
            foreach (var segment in entry.Path.Split('/')) RequireName(segment);
            if (entry.Size < 0 || entry.Size > MaximumBytes - total || entry.Directory && (entry.Size != 0 || entry.Sha256 is not null))
                throw Invalid();
            if (!entry.Directory && (requireHashes || entry.Sha256 is not null)
                && (entry.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit))) throw Invalid();
            total += entry.Size;
        }
        foreach (var entry in Entries)
        {
            var split = entry.Path.LastIndexOf('/');
            if (split < 0) continue;
            var parent = entry.Path[..split];
            if (!names.TryGetValue(parent, out var directory) || !directory.Directory || directory.Path != parent) throw Invalid();
        }
    }

    internal static InvalidDataException Invalid() => new(I18n.GetString("FolderTransfer_InvalidManifest"));
}
