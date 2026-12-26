namespace FolderRewind.Plugin.Abstractions;

/// <summary>Optional extension of a registered file comparison provider. The Host owns
/// selection, snapshots, folder traversal and export. No path or write access is granted.
/// Null means an unsupported input. The Host invokes these CPU-bound operations off the UI thread.</summary>
public interface IStandaloneTextTools
{
    TextToolComparison? Compare(TextToolFile left, TextToolFile right, TextCompareOptions options,
        FileComparisonLimits limits, CancellationToken cancellationToken);

    /// <summary>Repeat with the same inputs and keyed choices. No candidate until every conflict is resolved.</summary>
    TextToolMerge? Merge(TextToolFile baseline, TextToolFile ours, TextToolFile theirs,
        IReadOnlyDictionary<string, MergeDecisionKind> choices, CancellationToken cancellationToken);

    /// <summary>Null conversion requests inspection only. Output is always a separate candidate.</summary>
    TextToolInspection? Inspect(TextToolFile file, TextConversion? conversion, CancellationToken cancellationToken);
}

/// <summary>Leaf name and exact snapshot bytes, including any BOM. Input is valid only during the call.</summary>
public sealed record TextToolFile(string Name, ReadOnlyMemory<byte> Content);
public sealed record TextCompareOptions(bool IgnoreWhitespace = false, bool IgnoreCase = false, bool IgnoreBlankLines = false);
public sealed record TextToolComparison(FileComparisonResult Preview, int Added, int Deleted, int Modified);
public sealed record TextToolConflict(string Id, LocalizedText Label, string? Base, string? Ours, string? Theirs);
public sealed record TextToolMerge(IReadOnlyList<TextToolConflict> Conflicts, byte[]? Candidate);
public enum TextOutputEncoding { Preserve, Utf8, Utf8Bom, Utf16LeBom, Utf16BeBom }
public enum TextOutputEnding { Preserve, Lf, CrLf, Cr }
public sealed record TextConversion(TextOutputEncoding Encoding, TextOutputEnding Endings,
    bool TrimTrailingWhitespace = false, bool? FinalNewline = null);
public sealed record TextToolInspection(FileTextFormat Format, int Characters, int Lines, int BlankLines,
    int LongestLine, int CrLf, int Lf, int Cr, int Tabs, int TrailingWhitespaceLines, int InvisibleCharacters,
    byte[]? Candidate);
