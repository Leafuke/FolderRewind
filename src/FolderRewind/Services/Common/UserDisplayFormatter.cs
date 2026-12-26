using System;
using System.Globalization;

namespace FolderRewind.Services;

/// <summary>
/// Formats values that are shown to the user. Persistence, file names, logs and protocol values
/// must continue to use their own invariant formats instead of this helper.
/// </summary>
public static class UserDisplayFormatter
{
    public static string Date(DateTime value) => value.ToString("d", CultureInfo.CurrentCulture);

    public static string Date(DateTimeOffset value) => value.ToString("d", CultureInfo.CurrentCulture);

    public static string ShortTime(DateTime value) => value.ToString("t", CultureInfo.CurrentCulture);

    public static string ShortTime(DateTimeOffset value) => value.ToString("t", CultureInfo.CurrentCulture);

    public static string LongTime(DateTime value) => value.ToString("T", CultureInfo.CurrentCulture);

    public static string LongTime(DateTimeOffset value) => value.ToString("T", CultureInfo.CurrentCulture);

    public static string ShortDateTime(DateTime value) => value.ToString("g", CultureInfo.CurrentCulture);

    public static string ShortDateTime(DateTimeOffset value) => value.ToString("g", CultureInfo.CurrentCulture);

    public static string LongDateTime(DateTime value) => value.ToString("G", CultureInfo.CurrentCulture);

    public static string LongDateTime(DateTimeOffset value) => value.ToString("G", CultureInfo.CurrentCulture);

    public static string Number(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    public static string Number(double value, int decimalPlaces) =>
        value.ToString($"N{decimalPlaces}", CultureInfo.CurrentCulture);

    public static string PersistedLocalDateTime(string? value, string invariantFormat)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return ParsePersistedLocalDateTime(value, invariantFormat) is { } parsed ? ShortDateTime(parsed) : value;
    }

    internal static string SourceBackupSummary(string? outcome, DateTimeOffset? finished, string? lastBackupTime,
        Func<string, string> text)
    {
        if (finished is { } recorded && !string.IsNullOrWhiteSpace(outcome))
            return string.Format(CultureInfo.CurrentCulture, text("BackupReceipt_Summary"),
                text("BackupReceipt_" + outcome), LongDateTime(recorded.LocalDateTime));

        return ParsePersistedLocalDateTime(lastBackupTime, "yyyy/MM/dd HH:mm") is { } legacyTime
            ? string.Format(CultureInfo.CurrentCulture, text("BackupReceipt_Summary"), text("BackupReceipt_Completed"), ShortDateTime(legacyTime))
            : text("FolderManager_NeverBackedUp");
    }

    private static DateTime? ParsePersistedLocalDateTime(string? value, string invariantFormat) =>
        DateTime.TryParseExact(value, invariantFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
}
