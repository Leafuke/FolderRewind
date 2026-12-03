using FolderRewind.History.Application;
using FolderRewind.History.Capture;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class BackupService
{
    private sealed class CoreCaptureRun(PluginV3BackupSession session, SourceId source,
        CaptureRecaptureState recapture, bool requireExact, Func<ValueTask> seal)
    {
        internal CaptureRecaptureState Recapture { get; } = recapture;
        internal bool RequireExact { get; } = requireExact;
        internal CancellationToken Deadline => session.LiveReadDeadline;
        internal bool CanRetry => !Deadline.IsCancellationRequested
            && PluginV3BackupRunOwner.Current?.IsSourceReadCompleted(source.Value) != true
            && PluginV3BackupRunOwner.Current?.ChannelInvalidation.IsCancellationRequested != true;
        internal HashSet<string> MustRecheck { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal IReadOnlySet<string> ForceReadPaths => MustRecheck.Count == 0 ? Recapture.Paths : Recapture.Paths.Union(MustRecheck);
        internal PluginV3VersionMetadataCaptureResult? Metadata { get; private set; }
        internal HashSet<string> Uncertain { get; } = new(StringComparer.OrdinalIgnoreCase);
        private TimeSpan _riskTime = TimeSpan.FromSeconds(3);
        private long _riskBytes = 512L * 1024 * 1024;
        private int _riskFiles = 8;

        internal ValueTask SealAsync() => seal();

        internal async Task CaptureDirectMetadataAsync(SourceCaptureInput? input, CancellationToken token)
        {
            if (input?.View is not { IsCopy: false } view || !view.CanReadMetadata(session.MetadataPaths)
                || session.MetadataPaths.Any(Uncertain.Contains)) return;
            Metadata = await session.CaptureVersionMetadataAsync(token, sourceView: view).ConfigureAwait(false);
        }

        internal async Task<IReadOnlyList<CapturedFileFinding>> CheckRisksAsync(
            SevenZipArchiveProcessBackend backend, ArchiveSafeListing listing, string archive, string format,
            IReadOnlyDictionary<string, SourceCaptureFileState> logical, IReadOnlyList<string> riskPaths,
            SourceCaptureInput? input, CancellationToken token)
        {
            if (riskPaths.Count == 0) return [];
            var started = Stopwatch.GetTimestamp();
            var binding = new HistoryRestoreSourceBinding(source, input?.OriginalRoot ?? session.EffectiveFolder.Path,
                session.EffectiveBoundary) { LogicalDirectory = session.EffectiveFolder.Path };
            Func<string, bool> contains = FileSystemHistoryRestoreMutationBackend.CreateBoundaryMatcher(binding);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, Deadline);
            deadline.CancelAfter(_riskTime);
            using var view = new CaptureRiskView(backend, listing, archive, format, logical, riskPaths,
                contains, input?.View, _riskFiles, _riskBytes);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                var result = await session.ValidateCapturedSourceAsync(riskPaths, view, deadline.Token).ConfigureAwait(false);
                if (result is null)
                {
                    if (session.IsManagedJavaSource)
                        throw new CaptureRejectedException("capture.region_validation_unavailable",
                            I18n.GetString("OperationDiagnostic_CaptureRegionValidationUnavailable"));
                    return [];
                }

                var findings = result.ToDictionary(item => item.RelativePath, item => item.Status, StringComparer.OrdinalIgnoreCase);
                return riskPaths.Select(path => new CapturedFileFinding(path,
                    findings.GetValueOrDefault(path, CapturedFileStatus.Unknown))).ToArray();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                return riskPaths.Select(path => new CapturedFileFinding(path, CapturedFileStatus.Unknown)).ToArray();
            }
            finally
            {
                _riskTime = TimeSpan.FromTicks(Math.Max(0, (_riskTime - Stopwatch.GetElapsedTime(started)).Ticks));
                _riskBytes -= view.DecodedBytes;
                _riskFiles -= view.OpenedCount;
            }
        }
    }

    private sealed class CaptureRejectedException(string code, string message, IReadOnlyList<string>? invalidPaths = null)
        : IOException(message)
    {
        internal string Code { get; } = code;
        // An empty list permits replanning without an outstanding format defect. Null is a hard rejection.
        internal IReadOnlyList<string>? RetryPaths { get; } = invalidPaths;
    }

    private sealed class CaptureRiskView(
        SevenZipArchiveProcessBackend backend, ArchiveSafeListing listing, string archive, string format,
        IReadOnlyDictionary<string, SourceCaptureFileState> logical, IReadOnlyList<string> risks,
        Func<string, bool> inBoundary, SourceCaptureReadLease? readLease, int maximumFiles, long maximumBytes)
        : ICapturedSourceView, IDisposable
    {
        private readonly Dictionary<string, Stream> _streams = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _risks = new(risks, StringComparer.OrdinalIgnoreCase);
        private string? _scratch;
        internal long DecodedBytes { get; private set; }
        internal int OpenedCount { get; private set; }
        public IEnumerable<string> LogicalPaths => logical.Keys;

        public CapturedPathPresence GetPathPresence(string relativePath)
        {
            var path = ArtifactPathRules.NormalizeRelativePath(relativePath);
            return logical.ContainsKey(path) ? CapturedPathPresence.Present
                : inBoundary(path) ? CapturedPathPresence.Missing : CapturedPathPresence.OutsideBoundary;
        }

        public async ValueTask<IReadOnlyDictionary<string, Stream>> OpenRiskFilesAsync(
            IReadOnlyList<string> relativePaths, CancellationToken token)
        {
            if (_scratch is not null || _streams.Count != 0) throw new InvalidOperationException("The capture view supplies one batch.");
            token.ThrowIfCancellationRequested();
            var isCopy = readLease?.IsCopy == true;
            var selected = relativePaths.Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(path => _risks.Contains(path) && listing.Files.ContainsKey(path))
                .Take(Math.Max(0, maximumFiles)).ToArray();
            if (selected.Length == 0) return _streams;

            // A selective 7z extraction also decodes earlier data in the selected solid blocks.
            if (!isCopy && !string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase) && listing.IsSolid != false)
            {
                if (listing.IsSolid != true) return _streams;
                var blocks = selected.Select(path => listing.Files[path].SolidBlock).ToHashSet();
                if (blocks.Contains(null)) return _streams;
                DecodedBytes = listing.Files.Values.Where(entry => blocks.Contains(entry.SolidBlock)).Sum(entry => entry.Size);
            }
            else if (!isCopy) DecodedBytes = selected.Sum(path => listing.Files[path].Size);
            if (DecodedBytes > maximumBytes) { DecodedBytes = 0; return _streams; }
            OpenedCount = selected.Length;

            if (isCopy)
            {
                foreach (var path in selected)
                    _streams.Add(path, await readLease!.OpenCapturedReadAsync(path, token).ConfigureAwait(false));
                return _streams;
            }

            var bytes = selected.Sum(path => listing.Files[path].Size);
            using var space = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(CaptureTemporaryRoot, bytes + (selected.Length + 1L) * 4096));
            _scratch = Path.Combine(CaptureTemporaryRoot, "archive-probe-" + Guid.NewGuid().ToString("N"));
            var extraction = Path.Combine(_scratch, "data");
            Directory.CreateDirectory(extraction);
            var list = Path.Combine(_scratch, "include.utf8");
            await File.WriteAllLinesAsync(list, selected.Select(path => listing.Files[path].RelativePath), token).ConfigureAwait(false);
            await backend.ExtractCaptureSelectionAsync(archive, extraction, list, token).ConfigureAwait(false);
            foreach (var path in selected)
            {
                token.ThrowIfCancellationRequested();
                var entry = listing.Files[path];
                var target = ArtifactPathRules.ResolveUnderRoot(extraction, entry.RelativePath);
                var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                _streams.Add(path, stream);
                if (stream.Length != entry.Size) throw new InvalidDataException("Selected archive member length disagrees with its listing.");
            }
            return _streams;
        }

        public void Dispose()
        {
            foreach (var stream in _streams.Values) stream.Dispose();
            if (_scratch is not null && Directory.Exists(_scratch))
                Directory.Delete(_scratch, recursive: true);
        }
    }
}
