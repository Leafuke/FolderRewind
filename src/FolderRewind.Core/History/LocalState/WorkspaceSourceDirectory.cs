using FolderRewind.History.Storage;
using System;
using System.IO;

namespace FolderRewind.History.LocalState;

/// <summary>Device-local directory identity associated with an Exact source baseline.</summary>
public sealed record WorkspaceSourceDirectory(string LogicalPath, string PhysicalPath, ulong Volume, ulong FileIdLow, ulong FileIdHigh)
{
    internal static WorkspaceSourceDirectory FromIdentity(string logicalPath, string physicalPath, RestoreObjectIdentity identity)
        => new(Normalize(logicalPath), Normalize(physicalPath), identity.Volume, identity.Low, identity.High);

    internal static WorkspaceSourceDirectory? TryRead(string path)
    {
        try
        {
            using var lease = new WindowsPhysicalDirectoryLease(path, protectFinal: false);
            return FromIdentity(path, lease.PhysicalPath, lease.Identity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal bool Matches(WorkspaceSourceDirectory? other)
        => other is not null && Volume == other.Volume && FileIdLow == other.FileIdLow && FileIdHigh == other.FileIdHigh
            && SamePath(LogicalPath, other.LogicalPath) && SamePath(PhysicalPath, other.PhysicalPath);

    internal static bool SamePath(string left, string right)
        => StringComparer.OrdinalIgnoreCase.Equals(Normalize(left), Normalize(right));

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
