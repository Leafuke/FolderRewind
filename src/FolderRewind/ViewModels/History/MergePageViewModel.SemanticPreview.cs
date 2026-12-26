using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed record MergeConflictLocation(string Label, int? Ours, int? Theirs, int OursCount = 1, int TheirsCount = 1);

public sealed partial class MergePageViewModel
{
    private MergePreviewDescriptor? SemanticDescriptor => SelectedChange?.Conflict.SemanticSubject?.Presentation is { Data.ValueKind: JsonValueKind.Object } descriptor
        && descriptor is { SchemaVersion: 1, RendererId: "text-diff/v1" } or { SchemaVersion: 2, RendererId: "text-diff/v2" } ? descriptor : null;
    public bool HasSemanticFile => SemanticDescriptor is not null;
    public string CandidateText { get; private set; } = "";
    public bool CanExportCandidate { get; private set; }
    public IReadOnlyList<MergeConflictLocation> Locations { get; private set; } = [];
    public string RangeSummary { get; private set; } = "";
    private int _semanticPane;
    public int SemanticPane { get => _semanticPane; set { if (SetProperty(ref _semanticPane, value)) Notify(); } }
    public bool ShowSidePane => !HasSemanticFile || SemanticPane == 0;
    public bool ShowRangePane => HasSemanticFile && SemanticPane == 1;
    public bool ShowBasePane => HasSemanticFile && SemanticPane == 2;
    public bool ShowCandidatePane => HasSemanticFile && SemanticPane == 3;
    public bool ShowGenericBase => !HasSemanticFile && CanPreviewBase;

    private string SemanticChoiceLabel(string branch)
    {
        var data = SemanticDescriptor?.Data;
        var conflictOnly = data is { } d && d.TryGetProperty("mode", out var mode)
            && mode.ValueKind == JsonValueKind.String && mode.GetString() is "line" or "json";
        return I18n.Format(conflictOnly ? "FileCompare_UseConflicts" : "FileCompare_UseWhole", branch);
    }

    private void ShowSemanticPreview(SemanticFilePreview preview)
    {
        var ours = preview.Sides[MergeInputSide.Ours];
        var theirs = preview.Sides[MergeInputSide.Theirs];
        var baseline = preview.Sides[MergeInputSide.Base];
        OursInfo = Describe(ours, preview.Comparison?.LeftFormat);
        TheirsInfo = Describe(theirs, preview.Comparison?.RightFormat);
        BaseText = Contents(baseline);
        CandidateText = preview.Candidate is { } candidate ? Contents(candidate) : I18n.GetString("FileCompare_NoCandidate");
        CanExportCandidate = preview.Candidate is { Kind: not (MergePreviewKind.Missing or MergePreviewKind.Unavailable) };
        if (preview.Comparison is { } diff)
        {
            OursLines.ReplaceAll(FileDifferencePresentation.Lines(diff, true));
            TheirsLines.ReplaceAll(FileDifferencePresentation.Lines(diff, false));
        }
        else
        {
            OursLines.ReplaceAll(PlainLines(ours));
            TheirsLines.ReplaceAll(PlainLines(theirs));
        }
        var data = preview.Descriptor.Data;
        var details = new List<MergeConflictLocation>();
        var conflictPointers = new HashSet<string>(StringComparer.Ordinal);
        var summaries = new List<string>();
        if (data.TryGetProperty("formatConflict", out var format) && format.ValueKind == JsonValueKind.True)
            summaries.Add(I18n.GetString("FileCompare_FormatConflict"));
        if (data.TryGetProperty("conflicts", out var ranges) && ranges.ValueKind == JsonValueKind.Array)
        {
            foreach (var range in ranges.EnumerateArray())
            {
                if (range.ValueKind != JsonValueKind.Object) continue;
                var field = range.TryGetProperty("pointer", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                if (field is not null) conflictPointers.Add(field);
                var sides = new[] { Range(range, "base", "MergeWorkspace_Base.Header"),
                    Range(range, "ours", "MergeWorkspace_OursRole.Text"), Range(range, "theirs", "MergeWorkspace_TheirsRole.Text") };
                var location = string.Join(" · ", sides.Where(s => s.Length != 0));
                var label = field == "" ? I18n.GetString("FileCompare_JsonRoot") : field;
                var detail = string.Join("  ", new[] { label, location }.Where(s => !string.IsNullOrEmpty(s)));
                if (detail.Length != 0) details.Add(new(detail, Positive(range, "oursStart"), Positive(range, "theirsStart"),
                    Positive(range, "oursCount") ?? 1, Positive(range, "theirsCount") ?? 1));
            }
        }
        HighlightConflicts(OursLines, details, left: true);
        HighlightConflicts(TheirsLines, details, left: false);
        foreach (var field in preview.Comparison?.Fields ?? [])
        {
            if (conflictPointers.Contains(field.Pointer)) continue;
            var pointer = field.Pointer.Length == 0 ? I18n.GetString("FileCompare_JsonRoot") : field.Pointer;
            details.Add(new(I18n.Format("FileCompare_Field", pointer, field.LeftLine?.ToString() ?? "—", field.RightLine?.ToString() ?? "—"), field.LeftLine, field.RightLine));
        }
        Locations = details;
        summaries.Add(I18n.GetString(details.Count == 0 ? "FileCompare_NoLocations" : "FileCompare_GoToLocation"));
        RangeSummary = string.Join(Environment.NewLine, summaries);
        var limited = preview.Comparison?.IsTruncated == true
            || (data.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True);
        PreviewNotice = limited ? I18n.GetString("FileCompare_Truncated") : "";
    }

    internal async Task ExportCandidateAsync()
    {
        if (!CanExportCandidate || SemanticDescriptor is not { } descriptor || _preview is null || Operations is not { } operations
            || State.Session is not { } session || SelectedChange is not { } row) return;
        var token = _preview.Token;
        try
        {
            await FileComparisonExport.SaveCopyAsync(descriptor.OutputPath, $"merge-{session.Revision}",
                (output, ct) => SemanticFilePreview.ExportCandidateAsync(operations.Config, session, row.Conflict, output, ct), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ReportError(ex); }
    }

    private static int? Positive(JsonElement range, string key) => range.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0 ? n : null;

    private static void HighlightConflicts(BatchObservableCollection<MergeDiffLine> lines, List<MergeConflictLocation> ranges, bool left)
    {
        var ordered = ranges.Select(r => (Start: left ? r.Ours : r.Theirs, Count: left ? r.OursCount : r.TheirsCount))
            .Where(r => r.Start.HasValue).OrderBy(r => r.Start).ToArray();
        if (ordered.Length == 0) return;
        int cursor = 0;
        long end = 0;
        lines.ReplaceAll(lines.Select(line =>
        {
            if (!int.TryParse(line.Number, out var number)) return line;
            while (cursor < ordered.Length && ordered[cursor].Start!.Value <= number)
            {
                var range = ordered[cursor++];
                end = Math.Max(end, (long)range.Start!.Value + range.Count);
            }
            return number < end ? line with { IsConflict = true } : line;
        }));
    }

    private static string Range(JsonElement item, string side, string label)
    {
        if (!item.TryGetProperty(side + "Start", out var start) || start.ValueKind != JsonValueKind.Number
            || !start.TryGetInt32(out var first) || first < 1) return "";
        var length = item.TryGetProperty(side + "Count", out var count) && count.ValueKind == JsonValueKind.Number
            && count.TryGetInt32(out var n) ? n : 1;
        return I18n.GetString(label) + " " + (length <= 1 ? first.ToString() : first + "–" + ((long)first + length - 1));
    }

    private static string Describe(MergeFilePreview file, FileTextFormat? format = null)
        => string.Join(" · ", new[] { I18n.GetString("MergeWorkspace_Preview_" + file.Kind), $"{file.Length:N0} B",
            (format ?? file.TextFormat) is { } textFormat ? FileDifferencePresentation.Format(textFormat) : file.EncodingName }
            .Where(s => !string.IsNullOrEmpty(s)));

    private static string Contents(MergeFilePreview file)
        => string.IsNullOrEmpty(file.Text) ? Describe(file) : Describe(file) + Environment.NewLine + file.Text;

    private static IEnumerable<MergeDiffLine> PlainLines(MergeFilePreview file)
        => file.Text.Length == 0 ? [] : file.Text.Split('\n').Select((line, i) => new MergeDiffLine((i + 1).ToString(), "", line.TrimEnd('\r')));
}
