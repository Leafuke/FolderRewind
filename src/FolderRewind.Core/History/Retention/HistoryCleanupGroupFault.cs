using System.Collections.Immutable;

namespace FolderRewind.History.Retention;

public sealed record HistoryCleanupGroupFault(string GroupId, string Name, string IncidentId,
    ImmutableArray<HistoryCleanupIssue> Issues, int Failures, DateTimeOffset RetryAtUtc)
{
    internal bool IsDeferred(DateTimeOffset now) => Failures >= 3 || RetryAtUtc > now;
    internal HistoryCleanupGroupFault Recheck() => this with { Failures = 0, RetryAtUtc = DateTimeOffset.MinValue };
}
