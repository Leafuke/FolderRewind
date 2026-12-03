namespace FolderRewind.Plugin.Abstractions;

/// <summary>Optional extension on a registered backup consistency capability. Examines risk paths in the captured input.</summary>
public interface ICapturedSourceValidator
{
    ValueTask<IReadOnlyList<CapturedFileFinding>> ValidateCapturedSourceAsync(
        CapturedSourceValidationRequest request, PluginInvocationContext context);
}

public sealed record CapturedSourceValidationRequest(
    ConfigSnapshot Config, FolderSnapshot Folder, IReadOnlyList<string> RiskPaths, ICapturedSourceView Source);

public enum CapturedPathPresence { OutsideBoundary, Missing, Present }
public enum CapturedFileStatus { NoKnownDefect, Unknown, Invalid }

public sealed record CapturedFileFinding(string RelativePath, CapturedFileStatus Status);

/// <summary>A read-only, operation-owned view. The logical inventory includes inherited files and excludes deletions.</summary>
public interface ICapturedSourceView
{
    IEnumerable<string> LogicalPaths { get; }
    CapturedPathPresence GetPathPresence(string relativePath);

    /// <summary>Open a batch of requested risk paths as seekable read-only streams. A path omitted by the Host's budget
    /// has unknown content. Streams are owned by the Host and are valid only through this invocation.</summary>
    ValueTask<IReadOnlyDictionary<string, Stream>> OpenRiskFilesAsync(
        IReadOnlyList<string> relativePaths, CancellationToken cancellationToken);
}
