using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Capture;

/// <summary>
/// Creates the durable candidate shape accepted by Native History after the caller has
/// verified the final archive under its admission policy. VerifiedFinal does not imply a full content test.
/// State fingerprints remain optional until capture can
/// produce a trustworthy logical-state fingerprint.
/// </summary>
public static class VerifiedArchiveCaptureFactory
{
    public static SourceCaptureResult Create(
        SourceId sourceId,
        CaptureScope captureScope,
        string payloadPath,
        RepresentationKind kind,
        string format,
        IReadOnlyDictionary<string, SourceCaptureFileState> currentStates,
        SourceCaptureBaseline? baseline,
        IEnumerable<RepresentationId> dependencies,
        int consecutiveSmartCaptures,
        MaterializationFidelity fidelity,
        VersionId? expectedBaseVersionId = null,
        IEnumerable<string>? deletedFiles = null,
        string? stateFingerprint = null,
        string? captureVerificationLevel = null,
        Func<CancellationToken, ValueTask>? cleanupArchive = null,
        VersionMetadataCandidate? recapture = null)
    {
        ArgumentNullException.ThrowIfNull(currentStates);
        ArgumentNullException.ThrowIfNull(dependencies);
        var absolutePath = Path.GetFullPath(payloadPath);
        if (!File.Exists(absolutePath))
            throw new FileNotFoundException("Verified capture payload is missing.", absolutePath);

        var storedBytes = new FileInfo(absolutePath).Length;
        var representationId = RepresentationId.New();
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fileName"] = Path.GetFileName(absolutePath),
            [BackupSizeMetadata.StoredBytesKey] = BackupSizeMetadata.FormatBytes(storedBytes)
        };
        var deleted = deletedFiles?.Where(item => !string.IsNullOrWhiteSpace(item)).ToArray() ?? [];
        if (captureVerificationLevel is not null)
        {
            if (captureVerificationLevel is not ("Balanced" or "Strict"))
                throw new ArgumentOutOfRangeException(nameof(captureVerificationLevel));
            metadata["captureVerificationLevel"] = captureVerificationLevel;
            metadata["captureVerifiedAtUtc"] = DateTimeOffset.UtcNow.ToString("O");
        }
        if (deleted.Length > 0)
            metadata["deletedFiles"] = string.Join('\n', deleted);

        var representation = new RepresentationCandidate(
            representationId,
            kind,
            format,
            dependencies,
            fidelity,
            logicalSha256: null,
            stateFingerprint,
            metadata);
        var backupType = HistoryBackupTypePolicy.FromKind(kind);
        var localReplica = new LocalReplicaCandidate(
            LocalReplicaId.New(),
            representationId,
            LocalReplicaLocator.ControlledAbsolute(absolutePath),
            CapturePayloadState.VerifiedFinal,
            DateTimeOffset.UtcNow);
        var payload = new CapturePayloadCandidate(
            absolutePath,
            CapturePayloadState.VerifiedFinal,
            storedBytes,
            ExpectedStorageSha256: null);
        var nextBaselineStates = captureScope == CaptureScope.PartialSource && baseline is not null
            ? MergePartialState(baseline.FileStates, currentStates, deleted)
            : currentStates.ToImmutableSortedDictionary(
                pair => pair.Key,
                pair => pair.Value,
                StringComparer.Ordinal);

        var statistics = new VersionMetadataCandidate(BackupSizeMetadata.ProducerId, BackupSizeMetadata.SchemaId,
            BackupSizeMetadata.SchemaVersion, BackupSizeMetadata.CapturePayload(storedBytes,
                nextBaselineStates.Values.Sum(file => file.Size), backupType, recordsRecapture: recapture is not null));
        return new SourceCaptureResult(
            sourceId,
            SourceCaptureOutcome.Captured,
            captureScope,
            stateFingerprint,
            existingVersionId: null,
            representation,
            localReplica,
            payload,
            expectedWorkspaceRevision: -1,
            expectedBaseVersionId,
            new DeleteUncommittedArchiveCleanupHandle(absolutePath, cleanupArchive),
            diagnostics: [],
            baselineCandidate: new SourceCaptureBaselineCandidate(
                baseline?.Revision ?? SourceCaptureBaselineCache.MissingRevision,
                absolutePath,
                consecutiveSmartCaptures,
                nextBaselineStates),
            versionMetadataCandidates: recapture is null ? [statistics] : [statistics, recapture]);
    }

    private static ImmutableSortedDictionary<string, SourceCaptureFileState> MergePartialState(
        IReadOnlyDictionary<string, SourceCaptureFileState> parent,
        IReadOnlyDictionary<string, SourceCaptureFileState> currentWithinScope,
        IEnumerable<string> deletedWithinScope)
    {
        var builder = parent.ToImmutableSortedDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.Ordinal).ToBuilder();
        foreach (var deleted in deletedWithinScope)
            builder.Remove(deleted);
        foreach (var pair in currentWithinScope)
            builder[pair.Key] = pair.Value;
        return builder.ToImmutable();
    }

    private sealed class DeleteUncommittedArchiveCleanupHandle(string path, Func<CancellationToken, ValueTask>? cleanupArchive)
        : ICaptureCleanupHandle, ICapturePublicationOwnership
    {
        private int _publicationStarted;
        public void BeginPublication() => Interlocked.Exchange(ref _publicationStarted, 1);
        public void ConfirmNotCommitted() => Interlocked.Exchange(ref _publicationStarted, 0);
        public ValueTask CleanupAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _publicationStarted) != 0) return ValueTask.CompletedTask;
            if (cleanupArchive is not null) return cleanupArchive(cancellationToken);
            if (File.Exists(path))
            {
                try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
                File.Delete(path);
            }
            return ValueTask.CompletedTask;
        }
    }
}
