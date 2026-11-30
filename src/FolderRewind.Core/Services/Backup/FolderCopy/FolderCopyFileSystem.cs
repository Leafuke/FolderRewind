using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using Microsoft.Win32.SafeHandles;

namespace FolderRewind.Services;

internal sealed record CopyStamp(string Identity, bool Directory, long Size, long Ticks);

internal static class FolderCopyFileSystem
{
    internal static DirectoryPathLease Pin(string path) => new(path, protectFinal: true, allowNetwork: false, copyPath: true);

    internal static DirectoryPathLease EnsureDirectory(string path)
    {
        try { return Pin(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
            if (parent is null) throw;
            using var guard = EnsureDirectory(parent);
            Directory.CreateDirectory(path);
            return Pin(path);
        }
    }

    internal static string Key(DirectoryObjectIdentity id) => $"{id.Volume:X16}{id.High:X16}{id.Low:X16}";
    internal static string Key(SafeFileHandle handle)
    {
        var id = WindowsRestoreFileSystem.Identity(handle);
        return $"{id.Volume:X16}{id.High:X16}{id.Low:X16}";
    }

    internal static CopyStamp? Inspect(string path)
    {
        try
        {
            using var parent = Pin(Path.GetDirectoryName(path)!);
            using var entry = WindowsRestoreFileSystem.Open(path, 0x80, 7);
            var attributes = CheckAttributes(entry, path);
            bool directory = attributes.HasFlag(FileAttributes.Directory);
            return new(Key(entry), directory, directory ? 0 : RandomAccess.GetLength(entry), File.GetLastWriteTimeUtc(entry).Ticks);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static FileAttributes CheckAttributes(SafeFileHandle handle, string path)
    {
        var attributes = WindowsRestoreFileSystem.Attributes(handle);
        if ((attributes & FileAttributes.ReparsePoint) != 0 && !DirectoryPathLease.IsCloudPlaceholder(handle))
            throw new IOException("Unsupported filesystem redirection: " + path);
        if ((attributes & (FileAttributes.Device | FileAttributes.Encrypted)) != 0)
            throw new IOException("Unsupported special file: " + path);
        return attributes;
    }

    internal static FileStream OpenContent(string path, bool allowConcurrentWriter = false)
    {
        // The no-follow handle fixes the name while the second handle opens the cloud provider's data stream.
        var share = allowConcurrentWriter ? FileShare.ReadWrite : FileShare.Read;
        using var raw = WindowsRestoreFileSystem.Open(path, 0x80, (uint)share);
        if (CheckAttributes(raw, path).HasFlag(FileAttributes.Directory)) throw new IOException("Expected a file: " + path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (Key(raw) != Key(stream.SafeFileHandle)) throw new IOException("File was redirected: " + path);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static SafeFileHandle Lock(string path)
    {
        try { return File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 80 or 183)
        {
            var handle = WindowsRestoreFileSystem.Open(path, 0xC0000000, 0);
            try { CheckAttributes(handle, path); return handle; }
            catch { handle.Dispose(); throw; }
        }
    }

    internal static SafeFileHandle PinControlFile(string path)
    {
        var handle = WindowsRestoreFileSystem.Open(path, 0x80, 3);
        try { WindowsRestoreFileSystem.RequireOrdinary(handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    internal static async Task<string> HashAsync(Stream input, CancellationToken token) =>
        Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));

    internal static async Task<string> WriteAsync(FileStream input, FileStream output, CancellationToken token, Action<int>? progress = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                progress?.Invoke(count);
            }
            output.Flush(true);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static async Task DeleteVerifiedAsync(string path, string identity, string expectedHash, CancellationToken token)
    {
        // Path-based delete after hashing would discard a replacement that raced cleanup.
        using var guard = Pin(Path.GetDirectoryName(path)!);
        using var handle = WindowsRestoreFileSystem.Open(path, 0x80010080, 1);
        CheckAttributes(handle, path);
        if (Key(handle) != identity) throw new IOException("Private copy file changed: " + path);
        using var stream = new FileStream(handle, FileAccess.Read);
        if (await HashAsync(stream, token).ConfigureAwait(false) != expectedHash)
            throw new IOException("Private copy bytes changed: " + path);
        DeleteHandle(handle, path);
    }

    internal static void DeleteOwnedScratch(string path, string identity)
    {
        using var parent = Pin(Path.GetDirectoryName(path)!);
        try
        {
            using var handle = WindowsRestoreFileSystem.Open(path, 0x10080, 1);
            CheckAttributes(handle, path);
            if (Key(handle) != identity) throw new IOException("Private copy entry was replaced: " + path);
            DeleteHandle(handle, path);
        }
        catch (FileNotFoundException) { }
    }

    private static void DeleteHandle(SafeFileHandle handle, string path)
    {
        int delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 4))
            throw new IOException("Cannot remove verified copy file: " + path, new Win32Exception(Marshal.GetLastWin32Error()));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int info, uint length);
}

