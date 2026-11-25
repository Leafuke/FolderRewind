namespace FolderRewind.Plugin.Abstractions;

/// <summary>Optional extension on a registered KnotLink integration. The caller supplies an actual physical directory.</summary>
public interface ICorrelatedTargetMatcher
{
    ValueTask<CorrelatedTargetMatches> MatchAsync(string physicalRoot, PluginInvocationContext context);
}

/// <summary>Incomplete observation cannot establish a unique match or authorize a binding.</summary>
public sealed record CorrelatedTargetMatches(bool Complete, IReadOnlyList<CorrelatedTargetMatch> Targets);

/// <summary>PhysicalRoot identifies the observed world. IsContainer means the configured operation affects a broader scope.</summary>
public sealed record CorrelatedTargetMatch(string ConfigId, Guid FolderId, string PhysicalRoot, bool IsContainer);

/// <summary>Host-scoped, correlated peer actions. The Host binds the request to the exact operation, directory and peer.</summary>
public interface ICorrelatedOperationSteps
{
    /// <summary>Waits for the peer's matching result. The Host independently admits actions that permit reopening a target.</summary>
    ValueTask<CorrelatedStepResult> RequestAsync(Guid operationId, Guid folderId, string physicalRoot,
        string kind, Guid? releasesStepId, CancellationToken cancellationToken);
}

public sealed record CorrelatedStepResult(Guid StepId, string Outcome, bool Continuous = false);

/// <summary>Optional run-session extension. Await instead of ReportSourceReadCompleted before accepting the captured input.</summary>
public interface IAsyncSourceReadCompletion
{
    ValueTask<IReadOnlyList<PluginDiagnostic>> ReportSourceReadCompletedAsync(Guid folderId, CancellationToken cancellationToken);
}
