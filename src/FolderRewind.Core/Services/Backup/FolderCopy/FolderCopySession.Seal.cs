using FolderRewind.History.Capture;
using FolderRewind.Plugin.Runtime.Artifacts;
using static FolderRewind.Services.FolderCopyFileSystem;

namespace FolderRewind.Services;

public sealed partial class FolderCopySession
{
    private readonly List<string> _riskPaths = [];
    public IReadOnlyList<string> RiskPaths => _riskPaths.AsReadOnly();

    public FolderCopyRiskView OpenRiskView(int maximumFiles, long maximumBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sealed || _installed) throw new InvalidOperationException("Risk validation requires a sealed, unpublished source.");
        return Hold(new FolderCopyRiskView(_candidates, _riskPaths, _request, maximumFiles, maximumBytes));
    }

    public async Task SealAsync(CancellationToken token = default, bool coordinatedLiveRead = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) throw new InvalidOperationException("Capture already started.");
        _started = true;
        _store.BeginRun(_request.RunId, _sourceIdentity, _request.BoundaryFingerprint);
        _runRecorded = true;
        // A synchronous inventory must leave the UI thread even for a completely unchanged tree.
        await Task.Run(() => Inventory(token), token).ConfigureAwait(false);
        foreach (var file in _candidates.Values.Where(c => !c.Directory).ToList())
        {
            token.ThrowIfCancellationRequested();
            var previous = _entries.GetValueOrDefault(file.Path);
            var target = _before.GetValueOrDefault(file.Path);
            if (!_request.VerifyOnly && _confirmed.TryGetValue(file.Path, out var confirmed)
                && confirmed.Boundary == CaptureBoundary && confirmed.Size == file.Size && confirmed.Ticks == file.Ticks
                && _request.ForceRead?.Invoke(file.Path) != true)
            {
                var saved = Path.Combine(_local, confirmed.Name);
                if (Inspect(saved) is { Directory: false } local && local.Identity == confirmed.Identity && local.Size == confirmed.Size)
                {
                    _candidates[file.Path] = file with { Hash = confirmed.Hash, SealedFile = saved };
                    continue;
                }
            }
            if (!_request.VerifyOnly && _pending.TryGetValue(file.Path, out var intent) && intent.Boundary == CaptureBoundary
                && intent.SourceTicks == file.Ticks && intent.Size == file.Size && _request.ForceRead?.Invoke(file.Path) != true)
            {
                // Only InstallAsync creates intents. Their bytes passed the original release gate.
                _candidates[file.Path] = file with { Hash = intent.NewHash };
                continue;
            }
            if (!_request.VerifyOnly && _baselineTrusted && previous is { Directory: false } && target is { Directory: false }
                && previous.Size == file.Size && previous.SourceTicks == file.Ticks && target.Size == previous.Size
                && target.Ticks == previous.TargetTicks && target.Identity == previous.Identity
                && !StringComparer.OrdinalIgnoreCase.Equals(_request.ResolveConflictPath, file.Path)
                && !_pending.ContainsKey(file.Path) && _request.ForceRead?.Invoke(file.Path) != true)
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
        token.ThrowIfCancellationRequested();
        _sourceHold?.Dispose();
        _sealed = true;
        RecordPhase("sealed");
    }

    private void Inventory(CancellationToken token)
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
                if (at.Length != 0 && Key(guard.Identity) != _sourceDirectories[at]) throw new IOException("Source directory changed: " + at);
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
                        _sourceDirectories.Add(at, Key(child.Identity));
                        if (descend) pending.Push(at);
                        if (include) AddDirectory(at);
                    }
                    else
                    {
                        if ((entry.Attributes & (FileAttributes.Encrypted | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                            _ = Inspect(entry.FullName) ?? throw new IOException("Source file disappeared: " + at);
                        _candidates.Add(at, new(at, false, ((FileInfo)entry).Length, entry.LastWriteTimeUtc.Ticks, null, null));
                    }
                }
            }
            foreach (string entry in _candidates.Keys.ToArray())
            {
                var parent = entry;
                while (parent.LastIndexOf('/') is var split && split >= 0)
                {
                    parent = parent[..split];
                    AddDirectory(parent);
                }
            }
            SourceDirectorySnapshot.Validate(_candidates.Values.Where(c => c.Directory).Select(c => c.Path).ToArray(),
                _candidates.Values.Where(c => !c.Directory).Select(c => c.Path), enforceLimits: false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { throw new FolderCopyException(FolderCopyIssue.From("source", "enumerate", at, error), error); }

        void AddDirectory(string path)
        {
            if (_candidates.TryGetValue(path, out var previous))
            {
                if (previous.Path != path || !previous.Directory) throw new IOException("Ambiguous source path: " + path);
                return;
            }
            _candidates.Add(path, new(path, true, 0, 0, "", null));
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
                var shareWriter = coordinatedLiveRead && (_request.CanReadSharedSourceFile?.Invoke(candidate.Path) ?? true);
                using var input = OpenContent(source, allowConcurrentWriter: shareWriter);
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
                if (risk) _riskPaths.Add(candidate.Path);
                return candidate with { Size = size, Ticks = ticks, Hash = hash, SealedFile = sealedFile };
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

