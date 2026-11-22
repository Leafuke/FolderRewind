using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Immutable;
using System.IO;

namespace FolderRewind.History.Application;

// A replaying process must obtain its own provider lease on the original directory.
internal sealed record HistoryStoppedRestoreRequirement(SourceId SourceId, string KindOwner, string Kind,
    string BoundaryFingerprint, string LogicalPath, DirectoryObjectIdentity Identity)
{
    internal void ValidateTarget(ImmutableArray<RestoreWorkspaceRegistration> registrations)
    {
        if (string.IsNullOrWhiteSpace(KindOwner) || string.IsNullOrWhiteSpace(Kind)
            || string.IsNullOrWhiteSpace(BoundaryFingerprint) || string.IsNullOrWhiteSpace(LogicalPath) || !Path.IsPathFullyQualified(LogicalPath)
            || Identity is not { Directory: true } || registrations.IsDefault || registrations.Length != 1
            || registrations[0]?.Location is not { } location || location.SourceId != SourceId
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(LogicalPath),
                Path.TrimEndingDirectorySeparator(location.LogicalTarget ?? location.Target))
            || location.TargetIdentity != new RestoreObjectIdentity(Identity.Volume, Identity.Low, Identity.High, true))
            throw new InvalidDataException("The stopped-source lease does not identify the original checkout target.");
    }
}
