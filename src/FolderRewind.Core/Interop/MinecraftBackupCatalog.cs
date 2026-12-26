using System.Text.Json.Nodes;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;

namespace FolderRewind.Interop;

internal static class MinecraftBackupCatalog
{
    // Leave space for the items wrapper, cursor and response envelope.
    internal const int PageBudget = MinecraftWire.MaxBytes - 1024;

    internal static JsonObject CreateEntry(TimelineEntrySummary version, bool allowCloudRestore = false)
    {
        var entry = new JsonObject
        {
            ["backupRef"] = version.VersionId.Value.ToString("D"),
            ["label"] = version.FileName ?? version.DisplayName,
            ["important"] = version.IsPinned,
            ["createdAt"] = version.CreatedAtUtc.ToString("O"),
            ["local"] = !version.IsReleased && !version.IsLocalPayloadMissing && version.LocalPath is not null,
            ["ready"] = !version.IsReleased && version.Readiness == HistoryPresentationReadiness.Ready,
            ["completeness"] = version.CaptureScope == CaptureScope.FullSource ? "complete" : "partial",
            ["comment"] = version.Comment
        };
        if (allowCloudRestore && !version.IsReleased && version.Readiness == HistoryPresentationReadiness.PreparationRequired)
            entry["cloudRestorable"] = true;
        try
        {
            MinecraftWire.Encode(entry, PageBudget - 1);
        }
        catch (InteropError)
        {
            entry.Remove("comment");
        }
        return entry;
    }
}
