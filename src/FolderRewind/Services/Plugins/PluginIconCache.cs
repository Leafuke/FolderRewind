using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Plugins;

internal static class PluginIconCache
{
    private const int MaxBytes = 512 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = MaxBytes
    };

    internal static string? ReadHash(JsonElement entry, string id)
    {
        if (!entry.TryGetProperty("icon", out var icon) || icon.ValueKind != JsonValueKind.Object
            || !icon.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String
            || path.GetString() != $"icons/{id}.png"
            || !icon.TryGetProperty("sha256", out var sha) || sha.ValueKind != JsonValueKind.String
            || sha.GetString() is not { Length: 64 } hash) return null;
        foreach (var c in hash)
            if (!char.IsAsciiHexDigit(c)) return null;
        return hash.ToLowerInvariant();
    }

    internal static async Task<string?> ResolveAsync(PluginStoreAssetItem asset, CancellationToken ct)
    {
        if (asset.IconHash is not { } hash) return null;
        var directory = Path.Combine(AppRuntimeInfo.WritableAppDataBaseDirectory, "FolderRewind", "catalog-cache", "icons");
        var file = Path.Combine(directory, hash + ".png");
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (new FileInfo(file) is { Exists: true, Length: <= MaxBytes }
                && Valid(await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false), hash)) return file;

            // The identifier was validated by PluginId. Never navigate to an arbitrary catalog URL.
            var uri = new Uri(new Uri(PluginStoreService.OfficialCatalogUrl), $"icons/{asset.PluginId}.png?v={hash}");
            var bytes = await Client.GetByteArrayAsync(uri, ct).ConfigureAwait(false);
            if (!Valid(bytes, hash)) return null;
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            File.Move(temp, file, overwrite: true);
            return file;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Plugin icon unavailable: {ex.Message}");
            return null;
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static bool Valid(byte[] bytes, string hash)
    {
        if (bytes.Length is < 33 or > MaxBytes
            || !bytes.AsSpan(0, 16).SequenceEqual(Convert.FromHexString("89504E470D0A1A0A0000000D49484452"))) return false;
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16));
        return width is > 0 and <= 512 && width == BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20))
            && Convert.ToHexStringLower(SHA256.HashData(bytes)) == hash;
    }
}
