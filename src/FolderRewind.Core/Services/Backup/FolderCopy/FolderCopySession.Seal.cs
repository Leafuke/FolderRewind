using FolderRewind.History.Capture;
using FolderRewind.Plugin.Runtime.Artifacts;
using static FolderRewind.Services.FolderCopyFileSystem;

namespace FolderRewind.Services;

public sealed partial class FolderCopySession
{
    private readonly List<string> _riskPaths = [];
    private string? _uncoordinatedWorldPrefix;
    public IReadOnlyList<string> RiskPaths => _riskPaths.AsReadOnly();

    public FolderCopyRiskView OpenRiskView(int maximumFiles, long maximumBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sealed || _installed) throw new InvalidOperationException("Risk validation requires a sealed, unpublished source.");
        return Hold(new FolderCopyRiskView(_candidates, _riskPaths, _request, maximumFiles, maximumBytes));
    }

    public Task SealAsync(CancellationToken token = default, bool coordinatedLiveRead = false) =>
        SealAsync(token, coordinatedLiveRead, uncoordinatedWorld: null);

    internal async Task SealAsync(CancellationToken token, bool coordinatedLiveRead, string? uncoordinatedWorld)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) throw new InvalidOperationException("Capture already started.");
        if (uncoordinatedWorld is not null)
        {
            if (coordinatedLiveRead || !_request.StrictSeal || _request.VerifyOnly || _request.ResolveConflictPath is not null)
                throw new InvalidOperationException("This copy requires coordinated or stopped-source evidence.");
            if (uncoordinatedWorld != ".") _ = Resolve(_source, uncoordinatedWorld);
            _uncoordinatedWorldPrefix = uncoordinatedWorld == "." ? "" : uncoordinatedWorld + "/";
            _baselineTrusted = false;
        }
        _started = true;
        _store.BeginRun(_request.RunId, _sourceIdentity, CaptureFingerprint);
        _runRecorded = true;
        // A synchronous inventory must leave the UI thread even for a completely unchanged tree.
        await Task.Run(() => Inventory(_candidates, _sourceDirectories, token), token).ConfigureAwait(false);
        foreach (var file in _candidates.Values.Where(c => !c.Directory).ToList())
        {
            token.ThrowIfCancellationRequested();
            var previous = _entries.GetValueOrDefault(file.Path);
            var target = _before.GetValueOrDefault(file.Path);
            var forceRead = _request.ForceRead?.Invoke(file.Path) == true || _uncoordinatedWorldPrefix is not null;
            if (!_request.VerifyOnly && _confirmed.TryGetValue(file.Path, out var confirmed)
                && confirmed.Boundary == CaptureBoundary && confirmed.Size == file.Size && confirmed.Ticks == file.Ticks
                && !forceRead)
            {
                var saved = Path.Combine(_local, confirmed.Name);
                if (Inspect(saved) is { Directory: false } local && local.Identity == confirmed.Identity && local.Size == confirmed.Size)
                {
                    _candidates[file.Path] = file with { Hash = confirmed.Hash, SealedFile = saved };
                    continue;
                }
            }
            if (!_request.VerifyOnly && _pending.TryGetValue(file.Path, out var intent) && intent.Boundary == CaptureBoundary
                && intent.SourceTicks == file.Ticks && intent.Size == file.Size && !forceRead)
            {
                // Only InstallAsync creates intents. Their bytes passed the original release gate.
                _candidates[file.Path] = file with { Hash = intent.NewHash };
                continue;
            }
            if (!_request.VerifyOnly && _baselineTrusted && previous is { Directory: false } && target is { Directory: false }
                && previous.Size == file.Size && previous.SourceTicks == file.Ticks && target.Size == previous.Size
                && target.Ticks == previous.TargetTicks && target.Identity == previous.Identity
                && !StringComparer.OrdinalIgnoreCase.Equals(_request.ResolveConflictPath, file.Path)
                && !_pending.ContainsKey(file.Path) && !forceRead)
            {
                _candidates[file.Path] = file with { Hash = previous.Hash };
                continue;
            }
            try { _candidates[file.Path] = await SealFileAsync(file, coordinatedLiveRead, token).ConfigureAwait(false); }
            catch (FolderCopyException error) when (!_request.StrictSeal)
            {
                _candidates[file.Path] = file with { ReadFailed = true };
                _result.Errors.Add(error.Issue);
            }
        }
        if (_uncoordinatedWorldPrefix is not null)
            await Task.Run(() => ValidateUncoordinatedInventory(token), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _sourceHold?.Dispose();
        _sealed = true;
        RecordPhase("sealed");
    }

    private bool IsUncoordinatedWorldFile(string path) => _uncoordinatedWorldPrefix is { } prefix
        && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private void ValidateUncoordinatedInventory(CancellationToken token)
    {
        var currentFiles = new Dictionary<string, CopyCandidate>(StringComparer.OrdinalIgnoreCase);
        var currentDirectories = new Dictionary<string, string>(StringComparer.Ordinal);
        Inventory(currentFiles, currentDirectories, token);
        var primary = _uncoordinatedWorldPrefix + "level.dat";
        if (_request.IncludeFile?.Invoke(primary) != false &&
            (!_candidates.TryGetValue(primary, out var metadata) || metadata.Directory)) Reject(primary);
        bool InWorldOrAncestor(string path) => IsUncoordinatedWorldFile(path)
            || _uncoordinatedWorldPrefix!.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
        var actualWorldFiles = currentFiles.Values.Where(item => !item.Directory && IsUncoordinatedWorldFile(item.Path)).ToArray();
        if (actualWorldFiles.Length != _candidates.Values.Count(item => !item.Directory && IsUncoordinatedWorldFile(item.Path))
            || !currentDirectories.Where(pair => InWorldOrAncestor(pair.Key)).ToHashSet()
                .SetEquals(_sourceDirectories.Where(pair => InWorldOrAncestor(pair.Key))))
            Reject(_uncoordinatedWorldPrefix!.TrimEnd('/'));
        foreach (var actual in actualWorldFiles)
        {
            token.ThrowIfCancellationRequested();
            if (!_candidates.TryGetValue(actual.Path, out var captured) || captured.Path != actual.Path
                || captured.Directory || captured.Size != actual.Size || captured.Ticks != actual.Ticks
                || Inspect(Resolve(_source, actual.Path))?.Identity != captured.SourceIdentity)
                Reject(actual.Path);
        }

        static void Reject(string relative) => throw new FolderCopyException(
            FolderCopyIssue.From("source", "read", relative, new CaptureSourceChangedException(relative)));
    }

    private void Inventory(Dictionary<string, CopyCandidate> candidates, Dictionary<string, string> sourceDirectories,
        CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push("");
        string at = "";
        try
        {
            while (pending.TryPop(out var relativeDirectory))
            {
                at = relativeDirectory;
                var path = at.Length == 0 ? _source : Resolve(_source, at);
                using var guard = Pin(path);
                if (at.Length != 0 && Key(guard.Identity) != sourceDirectories[at]) throw new IOException("Source directory changed: " + at);
                foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    at = relativeDirectory.Length == 0 ? entry.Name : relativeDirectory + "/" + entry.Name;
                    if (PreviewStoragePaths.IsReserved(at)) continue;
                    bool directory = (entry.Attributes & FileAttributes.Directory) != 0;
                    bool include = (directory ? _request.IncludeDirectory : _request.IncludeFile)?.Invoke(at) ?? true;
                    bool descend = directory && (_request.MayDescend?.Invoke(at) ?? true);
                    if (_request.ResolveConflictPath is { } singleFile)
                    {
                        include &= !directory && string.Equals(at, singleFile, StringComparison.OrdinalIgnoreCase);
                        descend &= singleFile.StartsWith(at + "/", StringComparison.OrdinalIgnoreCase);
                    }
                    if (!include && !descend) continue;
                    Resolve(_source, at);
                    if (directory)
                    {
                        using var child = Pin(entry.FullName);
                        sourceDirectories.Add(at, Key(child.Identity));
                        if (descend) pending.Push(at);
                        if (include) AddDirectory(at);
                    }
                    else
                    {
                        if ((entry.Attributes & (FileAttributes.Encrypted | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                            _ = Inspect(entry.FullName) ?? throw new IOException("Source file disappeared: " + at);
                        candidates.Add(at, new(at, false, ((FileInfo)entry).Length, entry.LastWriteTimeUtc.Ticks, null, null));
                    }
                }
            }
            foreach (string entry in candidates.Keys.ToArray())
            {
                var parent = entry;
                while (parent.LastIndexOf('/') is var split && split >= 0)
                {
                    parent = parent[..split];
                    AddDirectory(parent);
                }
            }
            SourceDirectorySnapshot.Validate(candidates.Values.Where(c => c.Directory).Select(c => c.Path).ToArray(),
                candidates.Values.Where(c => !c.Directory).Select(c => c.Path), enforceLimits: false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { throw new FolderCopyException(FolderCopyIssue.From("source", "enumerate", at, error), error); }

        void AddDirectory(string path)
        {
            if (candidates.TryGetValue(path, out var previous))
            {
                if (previous.Path != path || !previous.Directory) throw new IOException("Ambiguous source path: " + path);
                return;
            }
            candidates.Add(path, new(path, true, 0, 0, "", null));
        }
    }

    private async Task<CopyCandidate> SealFileAsync(CopyCandidate candidate, bool coordinatedLiveRead, CancellationToken token)
    {
        var source = Resolve(_source, candidate.Path);
        for (int attempt = 0; ; attempt++)
        {
            string side = "source";
            try
            {
                using var guard = Pin(Path.GetDirectoryName(source)!);
                var relativeParent = candidate.Path;
                while (relativeParent.LastIndexOf('/') is var separator && separator >= 0)
                {
                    relativeParent = relativeParent[..separator];
                    if (Inspect(Resolve(_source, relativeParent))?.Identity != _sourceDirectories[relativeParent])
                        throw new IOException("Source directory changed during sealing: " + relativeParent);
                }
                var uncoordinatedLiveRead = IsUncoordinatedWorldFile(candidate.Path);
                var shareWriter = uncoordinatedLiveRead || coordinatedLiveRead && (_request.CanReadSharedSourceFile?.Invoke(candidate.Path) ?? true);
                using var input = OpenContent(source, allowConcurrentWriter: shareWriter);
                var sourceIdentity = uncoordinatedLiveRead ? Key(input.SafeFileHandle) : null;
                var size = input.Length;
                var ticks = File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks;
                bool risk = attempt > 0 || size != candidate.Size || ticks != candidate.Ticks;
                string hash;
                string? sealedFile = null;
                if (_request.VerifyOnly && !risk) hash = await HashAsync(input, token).ConfigureAwait(false);
                else
                {
                    side = "staging";
                    using var space = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(_local, size));
                    sealedFile = Path.Combine(_local, Guid.NewGuid().ToString("N") + ".sealed");
                    using var output = new FileStream(sealedFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    var name = Path.GetFileName(sealedFile);
                    var identity = Key(output.SafeFileHandle);
                    _sealedFiles.Add((name, identity));
                    _store.AddScratch(name, true, identity);
                    hash = await CopyFromSourceAsync(input, output, candidate.Path, token).ConfigureAwait(false);
                }
                side = "source";
                if (input.Position != size || input.Length != size || File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks != ticks)
                    throw new CaptureSourceChangedException(candidate.Path);
                if (uncoordinatedLiveRead)
                {
                    input.Position = 0;
                    if (await HashAsync(input, token).ConfigureAwait(false) != hash || input.Length != size
                        || File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks != ticks || Inspect(source)?.Identity != sourceIdentity)
                        throw new CaptureSourceChangedException(candidate.Path);
                }
                if (risk) _riskPaths.Add(candidate.Path);
                return candidate with { Size = size, Ticks = ticks, Hash = hash, SealedFile = sealedFile, SourceIdentity = sourceIdentity };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var issue = e is FolderCopyException tagged ? tagged.Issue : FolderCopyIssue.From(side, side == "source" ? "read" : "seal", candidate.Path, e);
                if (issue.Side == "source" && (issue.NativeErrorCode is 32 or 33 || e is CaptureSourceChangedException) && attempt < 2)
                {
                    await Task.Delay(75 * (attempt + 1), token).ConfigureAwait(false);
                    continue;
                }
                throw new FolderCopyException(issue, e);
            }
        }
    }

    private async Task<string> CopyFromSourceAsync(FileStream input, FileStream output, string relative, CancellationToken token)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                int count;
                try { count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { throw new FolderCopyException(FolderCopyIssue.From("source", "read", relative, error), error); }
                if (count == 0) break;
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                _bytesRead += count;
                _request.SourceReadProgress?.Report(_bytesRead);
            }
            output.Flush(true);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }
}

