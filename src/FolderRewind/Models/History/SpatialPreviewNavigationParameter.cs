using System;

namespace FolderRewind.Models;

public sealed record SpatialPreviewNavigationParameter(string ConfigId, Guid FolderId)
{
    internal Services.Plugins.V3.LocalWorld? Standalone { get; init; }
    public Guid? VersionId { get; init; }
}
