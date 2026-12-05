using DiffPlex.DiffBuilder.Model;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FolderRewind.ViewModels;

internal static class FileDifferencePresentation
{
    internal static IReadOnlyList<MergeDiffLine> Lines(FileComparisonResult comparison, bool left)
        => comparison.Lines.Select(line =>
        {
            var number = left ? line.LeftNumber : line.RightNumber;
            var text = left ? line.LeftText : line.RightText;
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
            return new MergeDiffLine(number?.ToString() ?? "", marker, text ?? "", change);
        }).ToArray();

    internal static string Format(FileTextFormat? format)
        => format is null ? "" : I18n.Format("FileCompare_Format", format.Encoding,
            I18n.GetString(format.HasBom ? "FileCompare_WithBom" : "FileCompare_WithoutBom"),
            format.LineEndings, I18n.GetString(format.HasFinalNewline ? "FileCompare_FinalNewline" : "FileCompare_NoFinalNewline"));

    internal static string Fields(FileComparisonResult result) => string.Join(Environment.NewLine, result.Fields.Select(field =>
        I18n.Format("FileCompare_Field", field.Pointer.Length == 0 ? "/" : field.Pointer,
            field.LeftLine?.ToString() ?? "—", field.RightLine?.ToString() ?? "—")));
}
