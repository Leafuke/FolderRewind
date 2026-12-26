using DiffPlex.DiffBuilder.Model;
using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FolderRewind.ViewModels;

internal static class FileDifferencePresentation
{
    internal static IReadOnlyList<MergeDiffLine> Lines(FileComparisonResult comparison, bool left)
        => comparison.Lines.Select((line, index) => Present(new(line), left, index)).ToArray();

    internal static IReadOnlyList<MergeDiffLine> Lines(ComparisonRows comparison, bool left, CancellationToken token)
        => comparison.Rows.Select((row, index) =>
        {
            token.ThrowIfCancellationRequested();
            return Present(row, left, index);
        }).ToArray();

    private static MergeDiffLine Present(ComparisonRow row, bool left, int index)
    {
        if (row.Line is not { } line)
        {
            var gap = row.Hidden > 0 ? I18n.Format("FileCompare_Folded", row.Hidden) : I18n.GetString("FileCompare_Gap");
            return new("", "…", gap) { RowIndex = index };
        }
        var number = left ? line.LeftNumber : line.RightNumber;
        var text = (left ? line.LeftText : line.RightText) ?? "";
        var change = number is null ? ChangeType.Imaginary : line.Kind switch
        {
            FileDiffKind.Modified => ChangeType.Modified,
            FileDiffKind.Added => ChangeType.Inserted,
            FileDiffKind.Deleted => ChangeType.Deleted,
            _ => ChangeType.Unchanged
        };
        var marker = change switch
        {
            ChangeType.Inserted => "+", ChangeType.Deleted => "−", ChangeType.Modified => "~", _ => ""
        };
        var span = change == ChangeType.Modified
            ? FileComparisonLayout.Highlight(text, (left ? line.RightText : line.LeftText) ?? "") : default;
        return new(number?.ToString() ?? "", marker, text, change)
        {
            RowIndex = index, HighlightStart = span.Start, HighlightLength = span.Length
        };
    }

    internal static string Format(FileTextFormat? format)
        => format is null ? "" : I18n.Format("FileCompare_Format", format.Encoding,
            I18n.GetString(format.HasBom ? "FileCompare_WithBom" : "FileCompare_WithoutBom"),
            format.LineEndings, I18n.GetString(format.HasFinalNewline ? "FileCompare_FinalNewline" : "FileCompare_NoFinalNewline"));

    internal static string Fields(FileComparisonResult result) => string.Join(Environment.NewLine, result.Fields.Select(field =>
        I18n.Format("FileCompare_Field", field.Pointer.Length == 0 ? "/" : field.Pointer,
            field.LeftLine?.ToString() ?? "—", field.RightLine?.ToString() ?? "—")));
}
