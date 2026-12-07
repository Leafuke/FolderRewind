using System.ComponentModel;

namespace FolderRewind.Services;

public sealed record FolderCopyRequest(string ConfigId, string FolderId, string SourceRoot, string DestinationParent,
    string OutputName, string StateRoot, string BoundaryFingerprint)
{
    public Guid RunId { get; init; } = Guid.NewGuid();
    public Func<string, bool>? IncludeFile { get; init; }
    public Func<string, bool>? IncludeDirectory { get; init; }
    public Func<string, bool>? MayDescend { get; init; }
    public Func<string, bool>? ForceRead { get; init; }
    public Func<string, bool>? CanReadSharedSourceFile { get; init; }
    public IReadOnlyList<string> ProtectedRoots { get; init; } = [];
    public bool VerifyOnly { get; init; }
    public bool StrictSeal { get; init; } = true;
    public string? ResolveConflictPath { get; init; }
    public string? ExpectedTargetDigest { get; init; }
    public IProgress<long>? SourceReadProgress { get; init; }
}

public sealed record FolderCopyIssue(string Side, string Phase, string RelativePath, string Message, int? NativeErrorCode, bool Retryable)
{
    public string? ObservedTargetDigest { get; init; }
    internal static FolderCopyIssue From(string side, string phase, string path, Exception error)
    {
        var native = error is Win32Exception w ? w.NativeErrorCode
            : error.InnerException is Win32Exception inner ? inner.NativeErrorCode
            : ((error.HResult & 0xffff0000) == 0x80070000 ? error.HResult & 0xffff : (int?)null);
        return new(side, phase, path, error.Message, native, native is 32 or 33 or 112 or 362 or 426 || error is FileNotFoundException);
    }
}

public sealed class FolderCopyException(FolderCopyIssue issue, Exception? inner = null)
    : IOException(issue.Message, inner)
{
    public FolderCopyIssue Issue { get; } = issue;
    public string Side => Issue.Side;
    public string Phase => Issue.Phase;
    public string RelativePath => Issue.RelativePath;
    public int? NativeErrorCode => Issue.NativeErrorCode;
}

public sealed class FolderCopyResult
{
    public int Added { get; internal set; }
    public int Updated { get; internal set; }
    public int CreatedDirectories { get; internal set; }
    public int Unchanged { get; internal set; }
    public int Retained { get; internal set; }
    public long BytesWritten { get; internal set; }
    public bool Changed => Added + Updated + CreatedDirectories > 0;
    public bool Complete => Issues.Count == 0;
    internal List<FolderCopyIssue> Errors { get; } = [];
    public IReadOnlyList<FolderCopyIssue> Issues => Errors;
    public DateTimeOffset? LastCompleteUtc { get; internal set; }
}

internal sealed record CopyEntry(string Path, bool Directory, long Size, long SourceTicks, string Hash, long TargetTicks, string Identity);
internal sealed record CopyCandidate(string Path, bool Directory, long Size, long Ticks, string? Hash, string? SealedFile,
    bool ReadFailed = false, string? SourceIdentity = null);
internal sealed record CopyIntent(string Path, string Token, string? OldHash, string? OldIdentity, string NewIdentity,
    long Size, long SourceTicks, string NewHash, string Boundary);
internal sealed record ConfirmedCopyFile(string Path, string Name, string Identity, long Size, long Ticks, string Hash, string Boundary);

