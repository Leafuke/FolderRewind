using System.Text.Json;

namespace FolderRewind.Plugin.Abstractions;

/// <summary>One invocation-scoped, read-only file. There is no directory or path selection API.</summary>
public interface IComparisonFile
{
    ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken);
}

public sealed record FileComparisonSide(string VersionId, string RepresentationId, MergePathPresence Presence,
    long? Length, IComparisonFile? Content);

public sealed record FileComparisonLimits(int MaximumReadBytesPerSide, int MaximumLines, int MaximumFields, int MaximumResultBytes)
{
    public static FileComparisonLimits Default { get; } = new(512 * 1024, 5000, 1000, 2 * 1024 * 1024);
}

public sealed record FileComparisonRequest(ConfigKindRef Kind, Guid SourceId, string RelativePath,
    FileComparisonSide Left, FileComparisonSide Right, FileComparisonLimits Limits);

/// <summary>Line numbers are one-based. A missing side has a null number and text.</summary>
public sealed record FileDiffLine(int? LeftNumber, string? LeftText, int? RightNumber, string? RightText, FileDiffKind Kind);
public enum FileDiffKind { Unchanged, Added, Deleted, Modified }
public sealed record FileTextFormat(string Encoding, bool HasBom, string LineEndings, bool HasFinalNewline);
/// <summary>RFC 6901 pointer with optional one-based positions in the left and right files.</summary>
public sealed record FileFieldChange(string Pointer, int? LeftLine, int? RightLine);

/// <summary>Null from CompareAsync means the provider declined this file. Partial results label every truncated display.</summary>
public sealed record FileComparisonResult(int SchemaVersion, IReadOnlyList<FileDiffLine> Lines, IReadOnlyList<FileFieldChange> Fields,
    FileTextFormat? LeftFormat, FileTextFormat? RightFormat, bool IsTruncated);

public sealed record FileComparisonProviderDeclaration(string ProviderId, LocalizedText DisplayName,
    IReadOnlyList<ConfigKindRef> CompatibleConfigKinds);

public interface IFileComparisonCapability : IPluginCapability
{
    /// <summary>Local identity, scoped by the registering plugin.</summary>
    string ProviderId { get; }
    ValueTask<FileComparisonResult?> CompareAsync(FileComparisonRequest request, PluginInvocationContext context);
}

public sealed record MergePreviewSource(MergeInputSide Side, string RelativePath);
/// <summary>Only claimed input paths and one declared output may be referenced. Data is bounded display metadata.</summary>
public sealed record MergePreviewDescriptor(string RendererId, int SchemaVersion, IReadOnlyList<MergePreviewSource> Sources,
    string OutputPath, JsonElement Data);
