using System;

namespace FolderRewind.Services;

internal static class ReleaseNotesLocalization
{
    internal static string Select(string? body, bool isChinese)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;

        var lines = body.ReplaceLineEndings("\n").Split('\n');
        var separator = Array.FindIndex(lines,
            line => string.Equals(line.Trim(), "## English", StringComparison.OrdinalIgnoreCase));
        if (separator < 0)
        {
            separator = Array.FindIndex(lines, line => line.Trim() == "---");
        }

        if (separator < 0) return body.Trim();

        var chinese = string.Join("\n", lines, 0, separator).Trim();
        var english = string.Join("\n", lines, separator + 1, lines.Length - separator - 1).Trim();
        return isChinese
            ? (chinese.Length == 0 ? english : chinese)
            : (english.Length == 0 ? chinese : english);
    }
}
