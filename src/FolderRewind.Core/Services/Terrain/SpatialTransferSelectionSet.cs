using FolderRewind.Plugin.Abstractions;

namespace FolderRewind.Services;

internal sealed class SpatialTransferSelectionSet
{
    private readonly Dictionary<(int X, int Y), bool> _cells = [];
    internal int Count => _cells.Count;
    internal bool TryGet(int x, int y, out bool replace) => _cells.TryGetValue((x, y), out replace);
    internal void Clear() => _cells.Clear();
    internal void Apply(SpatialTransferSelectionSet selection, bool replace)
    {
        if (_cells.Count + selection._cells.Keys.Count(key => !_cells.ContainsKey(key)) > 65536)
            throw new ArgumentOutOfRangeException(nameof(selection));
        foreach (var key in selection._cells.Keys) _cells[key] = replace;
    }

    internal SpatialTransferSelection[] WithDecisions(SpatialTransferSelectionSet decisions)
    {
        var union = new SpatialTransferSelectionSet();
        union.Apply(this, false);
        foreach (var (key, replace) in decisions._cells) union._cells[key] = replace;
        if (union.Count > 65536) throw new ArgumentOutOfRangeException(nameof(decisions));
        return union.Snapshot();
    }

    internal void Edit(SpatialPreviewBounds bounds, bool subtract, bool replace)
    {
        var (left, top, right, bottom) = Grid(bounds);
        long area = ((long)right - left) * ((long)bottom - top);
        if (area > 65536) throw new ArgumentOutOfRangeException(nameof(bounds));
        if (!subtract && area + _cells.Count > 65536)
        {
            long added = 0;
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
                if (!_cells.ContainsKey((x, y))) added++;
            if (added + _cells.Count > 65536) throw new ArgumentOutOfRangeException(nameof(bounds));
        }
        for (int y = top; y < bottom; y++)
        for (int x = left; x < right; x++)
        {
            if (subtract) _cells.Remove((x, y));
            else _cells[(x, y)] = replace;
        }
    }
    internal static (int Left, int Top, int Right, int Bottom) Grid(SpatialPreviewBounds b)
    {
        if (!double.IsFinite(b.MinX) || !double.IsFinite(b.MaxX) || !double.IsFinite(b.MinY) || !double.IsFinite(b.MaxY)
            || b.MinX < -30_000_000 || b.MaxX > 30_000_000 || b.MinY < -30_000_000 || b.MaxY > 30_000_000
            || b.MinX > b.MaxX || b.MinY > b.MaxY) throw new ArgumentOutOfRangeException(nameof(b));
        int left = (int)Math.Floor(b.MinX / 16), top = (int)Math.Floor(b.MinY / 16);
        return (left, top, b.MinX == b.MaxX ? left + 1 : (int)Math.Ceiling(b.MaxX / 16),
            b.MinY == b.MaxY ? top + 1 : (int)Math.Ceiling(b.MaxY / 16));
    }
    // Coalesce adjacent cells into maximal rectangles with the same decision. Crossing zero never rounds toward zero.
    internal SpatialTransferSelection[] Snapshot()
    {
        var result = new List<SpatialTransferSelection>();
        var lastRow = new Dictionary<(int Left, int Right, bool Replace), int>();
        foreach (var row in _cells.GroupBy(c => c.Key.Y).OrderBy(g => g.Key))
        {
            var cells = row.OrderBy(c => c.Key.X).ToArray();
            var next = new Dictionary<(int Left, int Right, bool Replace), int>();
            for (int i = 0; i < cells.Length;)
            {
                int left = cells[i].Key.X, end = left;
                bool replace = cells[i].Value;
                while (i < cells.Length && cells[i].Key.X == end && cells[i].Value == replace) { end++; i++; }
                var key = (left, end, replace);
                if (lastRow.TryGetValue(key, out int index) && result[index].Bounds.MaxY == row.Key * 16)
                    result[index] = result[index] with { Bounds = result[index].Bounds with { MaxY = (row.Key + 1) * 16 } };
                else
                {
                    index = result.Count;
                    result.Add(new(new(left * 16, row.Key * 16, end * 16, (row.Key + 1) * 16), replace));
                }
                next.Add(key, index);
            }
            lastRow = next;
        }
        return result.ToArray();
    }
}
