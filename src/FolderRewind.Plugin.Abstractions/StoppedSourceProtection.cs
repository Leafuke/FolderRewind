namespace FolderRewind.Plugin.Abstractions;

public enum StoppedSourceOperation
{
    Capture = 0,
    ProtectCurrentWork = 1,
    Apply = 2,
    Replay = 3
}

public enum StoppedSourceState
{
    Unknown = 0,
    Stopped = 1,
    InUse = 2
}

/// <summary>The Host's fixed effective rules and path queries for this operation.</summary>
public sealed record StoppedSourceBoundary(IBackupSourceBoundaryView Paths, string Fingerprint,
    bool IsFullScope, bool IsBlacklist, bool UseRegex, IReadOnlyList<PathFilterRule> FilterRules);

/// <summary>
/// A single Source selected by the Host. Folder.Path is the physically pinned directory;
/// LogicalPath is its configured binding. Other Config folders are outside this request.
/// Replay refers to a previously admitted mutation and can encounter a partially written tree.
/// </summary>
public sealed record StoppedSourceProtectionRequest(Guid OperationId, ConfigSnapshot Config,
    FolderSnapshot Folder, string LogicalPath, StoppedSourceBoundary Boundary, StoppedSourceOperation Operation)
{
    /// <summary>Domain-specific observations from a verified incoming version for application to an existing Source.</summary>
    public IReadOnlyDictionary<string, string> ExpectedObservations { get; init; }
        = System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
}

public sealed record StoppedSourceProtectionCheck(StoppedSourceState State, IReadOnlyList<PluginDiagnostic> Diagnostics)
{
    /// <summary>Domain-specific environment facts. Omit unknown values and do not include paths, credentials or player identities.</summary>
    public IReadOnlyDictionary<string, string> Observations { get; init; }
        = System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>Only Stopped with a live Lease permits entry. All other states require a null Lease.</summary>
public sealed record StoppedSourceProtectionResult(StoppedSourceProtectionCheck Check, IStoppedSourceProtectionLease? Lease);

/// <summary>
/// Optional source-local protection. Acquisition observes and guards the requested Source;
/// it does not send save, exit or reopen commands, modify Source contents, or authorize target or remote writes.
/// </summary>
public interface IStoppedSourceProtectionCapability : IPluginCapability
{
    ConfigKindRef Kind { get; }
    ValueTask<StoppedSourceProtectionResult> AcquireAsync(StoppedSourceProtectionRequest request, PluginInvocationContext context);
}

/// <summary>
/// Prevents the supported application from reopening the Source until disposed. The Host holds it
/// through the protected work, including dependent reads, mutation and any immediate rollback.
/// Nested operations on the same binding borrow the existing protection. Disposal is idempotent.
/// </summary>
public interface IStoppedSourceProtectionLease : IAsyncDisposable
{
    /// <summary>Rechecks the still-held guard before reads, writes or commit. Failure does not release or reacquire it.</summary>
    ValueTask<StoppedSourceProtectionCheck> RevalidateAsync(CancellationToken cancellationToken);
}
