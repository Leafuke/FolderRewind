namespace FolderRewind.Plugin.Abstractions;

/// <summary>RelativeRoot is "." for the selected world itself. Compatibility identifies the transferable layout and registry.</summary>
public sealed record SpatialTransferWorld(string RelativeRoot, string DisplayName, string Version, string Compatibility,
    string LayerId, SpatialPreviewBounds Bounds, string Seed, IReadOnlyList<string> RuntimeFiles);

/// <summary>The Host supplies a complete, world-root-relative view. Absence needs positive coverage evidence.</summary>
public sealed record SpatialTransferInput(string Identity, SpatialTransferWorld World, IMergeSourceView Files);

/// <summary>Half-open block bounds. Rectangles are applied in order. The last covering rectangle owns the cell.</summary>
public sealed record SpatialTransferSelection(SpatialPreviewBounds Bounds, bool UseSourceForOverlap);

public sealed record SpatialTransferRequest(Guid OperationId, string PolicyVersion, SpatialTransferInput Source,
    SpatialTransferInput Target, IReadOnlyList<SpatialTransferSelection> Selections, int MaximumGroups = 64, int MaximumCells = 65536);

public enum SpatialTransferCellKind { SourceAbsent, Fill, Equal, Different, Locked, StorageOnly }
public sealed record SpatialTransferCell(int X, int Y, SpatialTransferCellKind Kind, bool UseSource);

/// <summary>Cells use grid coordinates. OutputPaths is the entire authority for writes and deletions in this group.
/// Evidence binds the operation, input identities, selections, policy and complete affected container contents.</summary>
public sealed record SpatialTransferGroup(string Id, string Evidence, IReadOnlyList<SpatialTransferCell> Cells,
    IReadOnlyList<string> SourcePaths, IReadOnlyList<string> TargetPaths, IReadOnlyList<string> OutputPaths);
public sealed record SpatialTransferPlan(IReadOnlyList<SpatialTransferGroup> Groups);

public interface ISpatialTransferOutput
{
    ValueTask<Stream> OpenWriteAsync(string relativePath, CancellationToken cancellationToken);
    ValueTask DeleteAsync(string relativePath, CancellationToken cancellationToken);
}

/// <summary>Optional two-input transfer with no project or History prerequisites. Hold the Runtime lease until all
/// input guards and invocations end. Build writes only to private group staging. Verify reads the assembled output tree.</summary>
public interface IStandaloneSpatialTransferCapability : IPluginCapability
{
    ConfigKindRef Kind { get; }
    string PolicyVersion { get; }
    ValueTask<IReadOnlyList<SpatialTransferWorld>> InspectInputAsync(string selectedRoot, PluginInvocationContext context);
    ValueTask<StoppedSourceProtectionResult> AcquireInputAsync(string pinnedWorldRoot, SpatialTransferWorld expected, PluginInvocationContext context);
    ValueTask<SpatialTransferPlan> PlanAsync(SpatialTransferRequest request, PluginInvocationContext context);
    ValueTask BuildGroupAsync(SpatialTransferRequest request, SpatialTransferGroup group, ISpatialTransferOutput output, PluginInvocationContext context);
    ValueTask VerifyGroupAsync(SpatialTransferRequest request, SpatialTransferGroup group, IMergeSourceView output, PluginInvocationContext context);
}
