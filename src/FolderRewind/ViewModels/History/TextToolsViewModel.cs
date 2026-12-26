using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

public sealed class FolderToolRow
{
    internal ToolPair Pair { get; }
    public string Path { get; }
    public string Status { get; }
    public string Sizes { get; }
    public string Hint => Pair.Relative;
    internal FolderToolRow(ToolPair pair, bool tree, bool folded)
    {
        Pair = pair;
        var name = tree ? new string(' ', Math.Min(48, 3 * pair.Relative.Count(c => c == '\\'))) +
            (pair.IsDirectory ? folded ? "▸ " : "▾ " : "    ") + System.IO.Path.GetFileName(pair.Relative) : pair.Relative;
        Path = name + (pair.IsDirectory ? "\\" : "");
        Status = I18n.GetString("TextTools_" + pair.Status);
        static string Size(ToolEntry? e) => e is { Directory: false, Skipped: false } ? $"{e.Length:N0} B" : "—";
        Sizes = Size(pair.Left) + "   →   " + Size(pair.Right) + (pair.Match is null ? "" : "   ·   " + I18n.Format("TextTools_Match", pair.Match));
    }
}

internal sealed record ToolDiff(FileComparisonLayout Layout, string Summary, string Fields, string Left, string Right);
internal sealed record ConversionItem(string Relative, TextToolInspection Source, string Before, string After);
internal sealed record ConversionPreview(List<ConversionItem> Items, int Skipped, bool Batch);
internal sealed record MergeChoiceView(TextToolConflict Unit, string Caption);

internal sealed class TextToolsViewModel(TextToolTarget target)
{
    private readonly StandaloneTextTools _provider = new(target);
    internal bool Available => _provider.Available;
    internal TextToolMode Mode => target.Mode;
    internal string LeftRoot { get; private set; } = "";
    internal string RightRoot { get; private set; } = "";
    internal IReadOnlyList<ToolPair> Pairs { get; private set; } = [];
    internal HashSet<string> Folded { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, MergeDecisionKind> Decisions { get; } = [];
    internal TextToolMerge? Merge { get; private set; }
    internal ConversionPreview? Conversion { get; private set; }
    internal string OutputName { get; private set; } = "";
    internal bool CanExport => Merge?.Candidate is not null || Conversion is { Items.Count: > 0 } || Pairs.Count > 0;

    internal void Reset()
    {
        Pairs = [];
        Folded.Clear();
        Decisions.Clear();
        Merge = null;
        Conversion = null;
        OutputName = "";
    }

    internal ToolDiff Compare(TextToolFile a, TextToolFile b, TextCompareOptions options, CancellationToken token)
    {
        var result = _provider.Compare(a, b, options, token);
        var preview = result.Preview;
        bool recover = preview.IsTruncated && !options.IgnoreBlankLines && FileComparisonLayout.HasGaps(preview.Lines);
        var layout = FileComparisonLayout.Create(preview.Lines, token,
            recover ? StandaloneTextTools.Decode(a.Content) : null, recover ? StandaloneTextTools.Decode(b.Content) : null,
            options.IgnoreBlankLines && !preview.IsTruncated);
        string summary = I18n.Format("TextTools_Compared", result.Added, result.Deleted, result.Modified);
        if (preview.IsTruncated) summary += "  ·  " + I18n.GetString("FileCompare_Truncated");
        return new(layout, summary, FileDifferencePresentation.Fields(preview),
            a.Name + "  ·  " + FileDifferencePresentation.Format(preview.LeftFormat),
            b.Name + "  ·  " + FileDifferencePresentation.Format(preview.RightFormat));
    }

    internal async Task ScanAsync(string left, string right, bool exact, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(left) || !Path.IsPathFullyQualified(right))
            throw new InvalidOperationException(I18n.GetString("TextTools_ChooseFolders"));
        var pairs = await LocalToolFiles.CompareAsync(left, right, exact, token);
        token.ThrowIfCancellationRequested();
        LeftRoot = left;
        RightRoot = right;
        Pairs = pairs;
        OutputName = "comparison.json";
    }

    internal Task<List<FolderToolRow>> FilterAsync(string query, bool changed, bool tree, CancellationToken token)
    {
        var snapshot = Pairs;
        var folded = new HashSet<string>(Folded, StringComparer.OrdinalIgnoreCase);
        return Task.Run(() => Filter(snapshot, folded, query.Trim(), changed, tree, token), token);
    }

    private static List<FolderToolRow> Filter(IReadOnlyList<ToolPair> snapshot, HashSet<string> folded, string query,
        bool changed, bool tree, CancellationToken token)
    {
        var matches = snapshot.Where(p =>
        {
            token.ThrowIfCancellationRequested();
            return (!changed || p.Status is not (FolderDifference.Same or FolderDifference.LikelySame))
                && p.Relative.Contains(query, StringComparison.OrdinalIgnoreCase);
        });
        if (!tree) return matches.Select(p => new FolderToolRow(p, false, false)).ToList();
        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in matches)
        {
            var path = item.Relative;
            while (!string.IsNullOrEmpty(path) && visible.Add(path)) path = Path.GetDirectoryName(path);
        }
        bool Show(string path)
        {
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (folded.Contains(parent)) return false;
            return true;
        }
        return snapshot.Where(p => visible.Contains(p.Relative) && Show(p.Relative))
            .OrderBy(p => p.Relative.Replace('\\', '\0'), StringComparer.OrdinalIgnoreCase)
            .Select(p =>
            {
                token.ThrowIfCancellationRequested();
                return new FolderToolRow(p, true, folded.Contains(p.Relative));
            }).ToList();
    }

    internal async Task<ToolDiff> OpenPairAsync(ToolPair pair, CancellationToken token)
    {
        var a = await LocalToolFiles.OpenEntryAsync(LeftRoot, pair.Left!, token);
        var b = await LocalToolFiles.OpenEntryAsync(RightRoot, pair.Right!, token);
        return Compare(a, b, new(), token);
    }

    internal void Resolve(TextToolFile baseline, TextToolFile ours, TextToolFile theirs,
        string? id, MergeDecisionKind decision, CancellationToken token)
    {
        var choices = new Dictionary<string, MergeDecisionKind>(Decisions);
        if (id is not null) choices[id] = decision;
        var reply = _provider.Merge(baseline, ours, theirs, choices, token);
        token.ThrowIfCancellationRequested();
        if (Merge is not null && !Merge.Conflicts.Select(c => c.Id).SequenceEqual(reply.Conflicts.Select(c => c.Id)))
            throw new InvalidDataException();
        Merge = reply;
        if (id is not null) Decisions[id] = decision;
        OutputName = CopyName(ours.Name, "merged");
    }

    internal MergeChoiceView[] Choices() => Merge!.Conflicts.Select((unit, i) =>
        new MergeChoiceView(unit, $"{i + 1}. {unit.Label.Default}" +
            (Decisions.TryGetValue(unit.Id, out var choice) ? "   ·   " + I18n.GetString("TextTools_" + choice) : ""))).ToArray();

    internal async Task ConvertAsync(TextToolFile? single, string? folder, TextConversion options, CancellationToken token)
    {
        var items = new List<ConversionItem>();
        long bytes = 0;
        int skipped = 0;
        void Add(string relative, TextToolFile file)
        {
            var info = _provider.Inspect(file, options, token);
            if (info?.Candidate is null) { skipped++; return; }
            bytes += info.Candidate.Length;
            if (items.Count >= 2000 || bytes > 64L << 20)
                throw new InvalidOperationException(I18n.GetString("TextTools_BatchLimit"));
            items.Add(new(relative, info, Excerpt(StandaloneTextTools.Decode(file.Content)),
                Excerpt(StandaloneTextTools.Decode(info.Candidate))));
        }
        if (folder is null && single is not null) Add(single.Name, single);
        else if (folder is not null)
        {
            foreach (var entry in await LocalToolFiles.InventoryAsync(folder, false, token))
            {
                token.ThrowIfCancellationRequested();
                if (entry.Skipped || entry.Length > LocalToolFiles.InputLimit) { skipped++; continue; }
                if (!entry.Directory) Add(entry.Relative, await LocalToolFiles.OpenEntryAsync(folder, entry, token));
            }
        }
        if (items.Count == 0) throw new InvalidDataException();
        Conversion = new(items, skipped, folder is not null);
        OutputName = folder is null ? CopyName(single!.Name, "converted") : "TextRewind-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
    }

    private static string CopyName(string name, string suffix) =>
        Path.GetFileNameWithoutExtension(name) + "." + suffix + Path.GetExtension(name);

    internal static string Excerpt(string value)
    {
        if (value.Length <= 8192) return value;
        return value[..(char.IsHighSurrogate(value[8191]) ? 8191 : 8192)] + "…";
    }

    internal static string Stats(TextToolInspection info) =>
        FileDifferencePresentation.Format(info.Format) + "\n" + I18n.Format("TextTools_Stats",
            info.Characters, info.Lines, info.BlankLines, info.LongestLine, info.CrLf, info.Lf, info.Cr,
            info.Tabs, info.TrailingWhitespaceLines, info.InvisibleCharacters);

    internal async Task<string> ExportAsync(string folder, string name, CancellationToken token)
    {
        if (!CanExport || !Available) throw new InvalidOperationException(I18n.GetString("Tools_Unavailable"));
        var outputs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (Merge?.Candidate is { } candidate) outputs.Add(name, candidate);
        else if (Conversion is not null)
            foreach (var item in Conversion.Items) outputs.Add(item.Relative, item.Source.Candidate!);
        else outputs.Add(name, JsonSerializer.SerializeToUtf8Bytes(Pairs, new JsonSerializerOptions
            { WriteIndented = true, Converters = { new JsonStringEnumConverter<FolderDifference>() } }));
        return await LocalToolFiles.ExportAsync(folder, name, outputs, Conversion?.Batch == true, token);
    }
}
