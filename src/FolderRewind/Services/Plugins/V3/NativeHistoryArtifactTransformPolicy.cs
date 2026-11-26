using FolderRewind.Models;
using System;
using System.Text.Json;

namespace FolderRewind.Services.Plugins.V3;

internal static class NativeHistoryArtifactTransformPolicy
{
    public const string BlockedDiagnosticCode = "plugin.artifact_transform_native_history_not_supported";

    public static bool MustBlock(ArtifactTransformPolicySettings? policy)
        => policy is not null && !IsExperimentalEnabled(policy);

    internal static bool IsIncremental(ArtifactTransformPolicySettings? policy)
        => policy?.Parameters?.TryGetValue("representation", out var value) == true
            && value.ValueKind == JsonValueKind.String && value.GetString() == "incremental-v1";

    internal static bool IsExperimentalEnabled(ArtifactTransformPolicySettings? policy)
        => policy?.ExperimentalEnabled == true && IsIncremental(policy)
            && !string.IsNullOrWhiteSpace(policy.Transformer?.PluginId)
            && !string.IsNullOrWhiteSpace(policy.Transformer?.TransformerId)
            && Enum.IsDefined(policy.FailureBehavior);

    internal static bool SupportsCapture(BackupMode mode, int sourceCount, bool pluginScopeSelected, bool hasPartialSource)
        => mode is BackupMode.Smart or BackupMode.Full && sourceCount > 0 && !pluginScopeSelected && !hasPartialSource;

}
