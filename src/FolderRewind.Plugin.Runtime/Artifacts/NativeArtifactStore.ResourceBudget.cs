using System.Diagnostics;
using System.Security.Cryptography;

namespace FolderRewind.Plugin.Runtime.Artifacts;

public sealed partial class NativeArtifactStore
{
    private async Task<string> HashStorageAsync(Stream input, CancellationToken token)
    {
        if (MaximumHashBytesPerSecond <= 0)
            return Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        var elapsed = Stopwatch.StartNew();
        long total = 0; int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            hash.AppendData(buffer, 0, count); total += count;
            var delay = TimeSpan.FromSeconds((double)total / MaximumHashBytesPerSecond) - elapsed.Elapsed;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
