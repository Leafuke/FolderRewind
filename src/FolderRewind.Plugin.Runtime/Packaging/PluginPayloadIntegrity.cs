using System.Security.Cryptography;
using System.Text;

namespace FolderRewind.Plugin.Runtime.Packaging;

/// <summary>Identifies the extracted files independently of the original ZIP digest.</summary>
internal static class PluginPayloadIntegrity
{
    internal static async ValueTask<string> MeasureAsync(string root, CancellationToken token)
    {
        using var payload = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var relative in EnumerateFiles(root, token).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            await using var stream = new FileStream(Path.Combine(root, relative), FileMode.Open, FileAccess.Read,
                FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // Paths cannot contain NUL. Each path is followed by a fixed-size SHA-256 digest.
            payload.AppendData(Encoding.UTF8.GetBytes(relative));
            payload.AppendData([0]);
            payload.AppendData(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        }
        return Convert.ToHexString(payload.GetHashAndReset());
    }

    private static IEnumerable<string> EnumerateFiles(string root, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Unexpected link in plugin payload.");
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Unexpected link in plugin payload.");
                yield return Path.GetRelativePath(root, file).Replace('\\', '/');
            }
            foreach (var child in Directory.EnumerateDirectories(directory)) pending.Push(child);
        }
    }
}
