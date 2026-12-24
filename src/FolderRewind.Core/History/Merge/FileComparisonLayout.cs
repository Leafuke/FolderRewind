using System.Globalization;
using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.History.Merge;

// A missing row with no hidden lines is an unknown gap, never an assertion of equality.
internal readonly record struct ComparisonRow(FileDiffLine? Line, int Hidden = 0);
internal sealed record ComparisonRows(IReadOnlyList<ComparisonRow> Rows, IReadOnlyList<int> Changes);
internal sealed record FileComparisonLayout(ComparisonRows Compact, ComparisonRows Expanded)
{
    private const int Context = 3;
    internal bool CanExpand => Compact.Rows.Count < Expanded.Rows.Count;

    internal static bool HasGaps(IReadOnlyList<FileDiffLine> lines)
    {
        long a = 1, b = 1;
        foreach (var line in lines)
        {
            if (line.LeftNumber is int x && x != a++) return true;
            if (line.RightNumber is int y && y != b++) return true;
        }
        return false;
    }

    internal static FileComparisonLayout Create(IReadOnlyList<FileDiffLine> lines, CancellationToken token,
        string? verifiedLeft = null, string? verifiedRight = null, bool filteredLines = false)
    {
        var rows = new List<ComparisonRow>(lines.Count);
        var left = Split(verifiedLeft);
        var right = Split(verifiedRight);
        long a = 1, b = 1;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            long skipA = (line.LeftNumber ?? a) - a;
            long skipB = (line.RightNumber ?? b) - b;
            if (!filteredLines && (skipA != 0 || skipB != 0))
            {
                // Never infer unchanged text from a plugin's line numbers alone. Only
                // restore equal runs from both verified, bounded historical inputs.
                long skip = line.LeftNumber is null ? skipB : skipA;
                if (skip > 0 && (line.RightNumber is null || skipB == skip)
                    && a + skip - 1 <= left.Length && b + skip - 1 <= right.Length
                    && left.AsSpan((int)a - 1, (int)skip).SequenceEqual(right.AsSpan((int)b - 1, (int)skip)))
                {
                    for (int i = 0; i < skip; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var text = left[(int)a - 1];
                        rows.Add(new(new((int)a++, text, (int)b++, text, FileDiffKind.Unchanged)));
                    }
                }
                else
                {
                    rows.Add(new(null));
                    // A resynchronization or a backward jump cannot replay prior ranges.
                    left = right = [];
                }
            }
            rows.Add(new(line));
            if (line.LeftNumber is int x) a = (long)x + 1;
            if (line.RightNumber is int y) b = (long)y + 1;
        }

        var expanded = Index(rows);
        if (expanded.Changes.Count == 0) return new(expanded, expanded);
        var compact = new List<ComparisonRow>();
        for (int i = 0; i < rows.Count;)
        {
            token.ThrowIfCancellationRequested();
            if (rows[i].Line?.Kind != FileDiffKind.Unchanged) { compact.Add(rows[i++]); continue; }
            int start = i;
            while (i < rows.Count && rows[i].Line?.Kind == FileDiffKind.Unchanged) i++;
            int first = start == 0 ? 0 : Context;
            int last = i == rows.Count ? 0 : Context;
            int hidden = i - start - first - last;
            if (hidden <= 1) compact.AddRange(rows.GetRange(start, i - start));
            else
            {
                compact.AddRange(rows.GetRange(start, first));
                compact.Add(new(null, hidden));
                compact.AddRange(rows.GetRange(i - last, last));
            }
        }
        return new(Index(compact), expanded);

        static ComparisonRows Index(List<ComparisonRow> source)
        {
            var changes = new List<int>();
            bool previous = false;
            for (int i = 0; i < source.Count; i++)
            {
                bool changed = source[i].Line is { Kind: not FileDiffKind.Unchanged };
                if (changed && !previous) changes.Add(i);
                previous = changed;
            }
            return new(source, changes);
        }

        string[] Split(string? text)
        {
            if (text is null) return [];
            using var reader = new StringReader(text);
            var result = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (result.Count == 100_000 || line.Length > 4096) return [];
                result.Add(line);
            }
            return result.ToArray();
        }
    }

    // Each span begins and ends on a text-element boundary, even when two scalars
    // share a surrogate or when only the combining marks differ.
    internal static (int Start, int Length) Highlight(string text, string other)
    {
        int start = 0;
        while (start < text.Length && start < other.Length && text[start] == other[start]) start++;
        int end = text.Length, otherEnd = other.Length;
        while (end > start && otherEnd > start && text[end - 1] == other[otherEnd - 1]) { end--; otherEnd--; }
        if (start == end) return default;
        var boundaries = StringInfo.ParseCombiningCharacters(text);
        int first = Array.BinarySearch(boundaries, start);
        if (first < 0) start = boundaries[~first - 1];
        int last = Array.BinarySearch(boundaries, end);
        if (last < 0) end = ~last == boundaries.Length ? text.Length : boundaries[~last];
        return (start, end - start);
    }
}
