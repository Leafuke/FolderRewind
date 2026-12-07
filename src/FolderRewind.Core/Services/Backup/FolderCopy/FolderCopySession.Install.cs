using FolderRewind.Plugin.Runtime.Artifacts;
using static FolderRewind.Services.FolderCopyFileSystem;

namespace FolderRewind.Services;

public sealed partial class FolderCopySession
{
    public async Task<FolderCopyResult> InstallAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sealed || _installed) throw new InvalidOperationException("A fresh, completely sealed source is required.");
        _installed = true;
        RecordPhase("installing");
        // From here on, only the sealed workspace, the manifest and the target may be read.
        await Task.Run(() => InstallCoreAsync(token), token).ConfigureAwait(false);
        return _result;
    }

    private async Task InstallCoreAsync(CancellationToken token)
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repair = _request.ResolveConflictPath;
        if (repair is not null && (!_candidates.ContainsKey(repair) || _entries.GetValueOrDefault(repair) is not { Directory: false }))
        {
            _result.Errors.Add(Conflict(repair, "The selected conflict is outside the current tracked source.").Issue);
            blocked.Add(repair);
        }
        if (!_request.VerifyOnly)
        {
            ConfirmSealedFiles(repair, token);
            if (!_baselineTrusted && repair is null) _store.InvalidateBaseline();
            foreach (var intent in _pending.Values)
            {
                token.ThrowIfCancellationRequested();
                if (repair is not null)
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(repair, intent.Path))
                    {
                        _result.Errors.Add(Conflict(repair, "An earlier installation needs reconciliation first.").Issue);
                        blocked.Add(repair);
                    }
                    continue;
                }
                try
                {
                    if (await ReconcileAsync(intent, _candidates.GetValueOrDefault(intent.Path), token).ConfigureAwait(false))
                        recovered.Add(intent.Path);
                }
                catch (Exception error) when (IsItemFailure(error))
                {
                    _result.Errors.Add(Issue(error, intent.Path));
                    blocked.Add(intent.Path);
                }
            }
        }
        foreach (var item in _candidates.Values.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (repair is not null && !StringComparer.OrdinalIgnoreCase.Equals(item.Path, repair)) continue;
            if (item.ReadFailed || IsBlocked(item.Path, blocked)) continue;
            try
            {
                var target = Resolve(_slot, item.Path);
                using var parent = PinTargetParent(item.Path, target);
                if (_request.VerifyOnly) await VerifyAsync(item, target, token).ConfigureAwait(false);
                else
                {
                    if (!recovered.Contains(item.Path)) await InstallItemAsync(item, target, token).ConfigureAwait(false);
                    if (_confirmed.TryGetValue(item.Path, out var finished)) ReleaseConfirmed(finished);
                }
            }
            catch (Exception error) when (IsItemFailure(error))
            {
                _result.Errors.Add(Issue(error, item.Path));
                if (item.Directory) blocked.Add(item.Path);
            }
        }
        token.ThrowIfCancellationRequested();
        if (repair is null)
            foreach (var old in _entries.Values.Where(e => !e.Directory && !_candidates.ContainsKey(e.Path)))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (Inspect(Resolve(_slot, old.Path)) is { Directory: false }) _result.Retained++;
                }
                catch (Exception error) when (IsItemFailure(error)) { _result.Errors.Add(Issue(error, old.Path)); }
            }
        if (_result.Complete && !_request.VerifyOnly && repair is null)
        {
            var complete = DateTimeOffset.UtcNow;
            _store.Finish(_sourceIdentity, CaptureFingerprint, complete);
            _result.LastCompleteUtc = complete;
        }
        RecordPhase(_result.Complete ? "complete" : "partial");
        _finished = true;
    }

    private FolderCopyIssue Issue(Exception e, string path) => e is FolderCopyException tagged ? tagged.Issue
        : FolderCopyIssue.From("target", _request.VerifyOnly ? "verify" : "install", path, e);
    private static bool IsItemFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException;
    private static FolderCopyException Conflict(string path, string message) =>
        new(new("target", "conflict", path, message, null, false));
    private static bool IsBlocked(string path, HashSet<string> blocked)
    {
        while (true)
        {
            if (blocked.Contains(path)) return true;
            int end = path.LastIndexOf('/');
            if (end < 0) return false;
            path = path[..end];
        }
    }

    private async Task VerifyAsync(CopyCandidate item, string target, CancellationToken token)
    {
        var actual = Inspect(target);
        bool matches = actual is not null && actual.Directory == item.Directory;
        string? observed = null;
        if (matches && !item.Directory)
        {
            using var input = OpenContent(target);
            observed = await HashAsync(input, token).ConfigureAwait(false);
            matches = observed == item.Hash;
        }
        var installed = _entries.GetValueOrDefault(item.Path);
        if (!matches || installed is { Directory: false } && item.Hash != installed.Hash) _store.RequireFreshRead(item.Path);
        if (!matches)
        {
            _result.Errors.Add(new("target", "verify", item.Path, "The copy differs from the sealed source.", null, false)
            { ObservedTargetDigest = installed is { Directory: false } && observed != installed.Hash ? observed : null });
        }
        else if (!item.Directory) _result.Unchanged++;
    }

    private async Task InstallItemAsync(CopyCandidate item, string target, CancellationToken token)
    {
        var previous = _entries.GetValueOrDefault(item.Path);
        var actual = Inspect(target);
        if (previous is not null && previous.Directory != item.Directory)
            throw Conflict(item.Path, "The source changed between a file and a directory.");
        if (_request.ResolveConflictPath is not null && actual is null) throw Conflict(item.Path, "The confirmed target disappeared.");
        if (actual is not null && (actual.Directory != item.Directory || previous is null))
            throw Conflict(item.Path, "An untracked or different type of entry occupies the copy path.");
        if (item.Directory && actual is not null)
        {
            if (previous!.Identity != actual.Identity) throw Conflict(item.Path, "The tracked directory was replaced.");
            return;
        }
        string? oldHash = null;
        if (actual is not null)
        {
            if (item.SealedFile is null && previous is not null && actual.Identity == previous.Identity
                && actual.Size == previous.Size && actual.Ticks == previous.TargetTicks && item.Hash == previous.Hash)
            { _result.Unchanged++; return; }
            using var read = OpenContent(target);
            oldHash = await HashAsync(read, token).ConfigureAwait(false);
            if (_request.ResolveConflictPath is not null && !StringComparer.OrdinalIgnoreCase.Equals(oldHash, _request.ExpectedTargetDigest))
                throw new FolderCopyException(new FolderCopyIssue("target", "conflict", item.Path,
                    "The confirmed target has changed again.", null, false) { ObservedTargetDigest = oldHash });
            if (oldHash == item.Hash)
            {
                Save(new(item.Path, false, item.Size, item.Ticks, oldHash,
                    File.GetLastWriteTimeUtc(read.SafeFileHandle).Ticks, Key(read.SafeFileHandle)));
                _result.Unchanged++;
                return;
            }
            if (oldHash != previous!.Hash &&
                !(StringComparer.OrdinalIgnoreCase.Equals(_request.ResolveConflictPath, item.Path) &&
                  StringComparer.OrdinalIgnoreCase.Equals(_request.ExpectedTargetDigest, oldHash)))
                throw new FolderCopyException(new FolderCopyIssue("target", "conflict", item.Path,
                    "The tracked file was edited outside FolderRewind.", null, false) { ObservedTargetDigest = oldHash });
        }
        if (!item.Directory && item.SealedFile is null)
            throw new IOException("The target changed after preflight. Capture this source again.");
        var name = Guid.NewGuid().ToString("N");
        var staged = Path.Combine(_work, name + ".new");
        string identity;
        if (item.Directory)
        {
            Directory.CreateDirectory(staged);
            using var directory = Pin(staged);
            identity = Key(directory.Identity);
            _store.AddScratch(name + ".new", false, identity);
        }
        else
        {
            using var space = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(_work, item.Size));
            using var input = OpenContent(item.SealedFile!);
            using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true);
            identity = Key(output.SafeFileHandle);
            _store.AddScratch(name + ".new", false, identity);
            if (await WriteAsync(input, output, token).ConfigureAwait(false) != item.Hash)
                throw new IOException("Sealed bytes changed before installation.");
            File.SetLastWriteTimeUtc(output.SafeFileHandle, new DateTime(item.Ticks, DateTimeKind.Utc));
            output.Flush(true);
        }
        var intent = new CopyIntent(item.Path, name, oldHash, actual?.Identity, identity, item.Size, item.Ticks,
            item.Hash!, CaptureBoundary);
        _store.Record(intent);
        _store.ForgetScratch(name + ".new");
        token.ThrowIfCancellationRequested();
        await PublishAsync(intent, target, token).ConfigureAwait(false);
    }

    private string CaptureFingerprint => _uncoordinatedWorldPrefix is null
        ? _request.BoundaryFingerprint : _request.BoundaryFingerprint + "|uncoordinated-world";

    private string CaptureBoundary => _sourceIdentity + ":" + CaptureFingerprint;

    private void ConfirmSealedFiles(string? repair, CancellationToken token)
    {
        // This local checkpoint is reachable only after the Host confirms release. A target sharing
        // failure can now retry from the same bytes without extending the next live-read window.
        var newFiles = _sealedFiles.ToDictionary(x => x.Name, x => x.Identity, StringComparer.Ordinal);
        foreach (var saved in _confirmed.Values.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (repair is not null && !StringComparer.OrdinalIgnoreCase.Equals(saved.Path, repair)) continue;
            if (Path.GetFileName(_candidates.GetValueOrDefault(saved.Path)?.SealedFile) != saved.Name) ReleaseConfirmed(saved);
        }
        foreach (var item in _candidates.Values)
        {
            token.ThrowIfCancellationRequested();
            if (item.SealedFile is null || _confirmed.ContainsKey(item.Path)) continue;
            var name = Path.GetFileName(item.SealedFile);
            var saved = new ConfirmedCopyFile(item.Path, name, newFiles[name], item.Size, item.Ticks, item.Hash!, CaptureBoundary);
            _store.Confirm(saved);
            _confirmed.Add(saved.Path, saved);
            _confirmedNames.Add(saved.Name);
        }
    }

    private void ReleaseConfirmed(ConfirmedCopyFile file)
    {
        _store.ForgetConfirmed(file);
        _confirmed.Remove(file.Path);
        _confirmedNames.Remove(file.Name);
        DeleteOwnedScratch(Path.Combine(_local, file.Name), file.Identity);
        _store.ForgetScratch(file.Name);
    }
    private void Save(CopyEntry entry)
    {
        _store.Save(entry);
        _entries[entry.Path] = entry;
    }

    private async Task<bool> ReconcileAsync(CopyIntent intent, CopyCandidate? current, CancellationToken token)
    {
        if (!Guid.TryParseExact(intent.Token, "N", out _)) throw new InvalidDataException("Invalid installation intent.");
        var target = Resolve(_slot, intent.Path);
        using var parent = PinTargetParent(intent.Path, target);
        var actual = Inspect(target);
        bool compatible = current is { ReadFailed: false } && intent.Boundary == CaptureBoundary && current.Hash == intent.NewHash
            && current.Size == intent.Size && current.Ticks == intent.SourceTicks;
        if (actual?.Identity == intent.NewIdentity)
        {
            bool newlyRecorded = _entries.GetValueOrDefault(intent.Path)?.Identity != intent.NewIdentity;
            await FinishIntentAsync(intent, target, token).ConfigureAwait(false);
            return newlyRecorded && compatible;
        }
        var backup = Path.Combine(_work, intent.Token + ".old");
        if (Inspect(backup) is not null)
            throw Conflict(intent.Path, "Interrupted replacement has conflicting evidence. Preserved previous bytes: " + backup);
        var staged = Path.Combine(_work, intent.Token + ".new");
        var temp = Inspect(staged);
        if (temp is null || temp.Identity != intent.NewIdentity)
            throw Conflict(intent.Path, "Interrupted installation cannot identify its staged file.");
        if (!compatible)
        {
            if (temp.Directory) DeleteOwnedScratch(staged, temp.Identity);
            else await DeleteVerifiedAsync(staged, temp.Identity, intent.NewHash, token).ConfigureAwait(false);
            _store.Clear(intent);
            return false;
        }
        if (actual?.Identity != intent.OldIdentity)
            throw Conflict(intent.Path, "The target changed while installation was interrupted.");
        if (actual is not null)
        {
            using var input = OpenContent(target);
            if (await HashAsync(input, token).ConfigureAwait(false) != intent.OldHash)
                throw Conflict(intent.Path, "The target was edited while installation was interrupted.");
        }
        if (!temp.Directory)
        {
            using var input = OpenContent(staged);
            if (await HashAsync(input, token).ConfigureAwait(false) != intent.NewHash)
                throw Conflict(intent.Path, "The staged copy has changed.");
        }
        await PublishAsync(intent, target, token).ConfigureAwait(false);
        return true;
    }

    private async Task PublishAsync(CopyIntent intent, string target, CancellationToken token)
    {
        var staged = Path.Combine(_work, intent.Token + ".new");
        var backup = Path.Combine(_work, intent.Token + ".old");
        if (intent.OldHash is not null)
        {
            if (Inspect(backup) is not null) throw Conflict(intent.Path, "The private replacement name is already occupied.");
            // Keep the actual displaced object. A matching hash before Replace alone cannot close the writer race.
            File.Replace(staged, target, backup, ignoreMetadataErrors: false);
        }
        else if (intent.NewHash.Length == 0) Directory.Move(staged, target);
        else File.Move(staged, target, overwrite: false);
        await FinishIntentAsync(intent, target, token).ConfigureAwait(false);
    }

    private IDisposable PinTargetParent(string relative, string target)
    {
        var hold = Pin(Path.GetDirectoryName(target)!);
        if (_request.VerifyOnly) return hold;
        try
        {
            while (relative.LastIndexOf('/') is var end && end >= 0)
            {
                relative = relative[..end];
                if (!_entries.TryGetValue(relative, out var directory) || !directory.Directory
                    || Inspect(Resolve(_slot, relative))?.Identity != directory.Identity)
                    throw Conflict(relative, "The tracked parent directory was replaced.");
            }
            return hold;
        }
        catch { hold.Dispose(); throw; }
    }

    private async Task FinishIntentAsync(CopyIntent intent, string target, CancellationToken token)
    {
        var actual = Inspect(target);
        bool alreadyRecorded = _entries.GetValueOrDefault(intent.Path)?.Identity == intent.NewIdentity;
        if (actual?.Identity != intent.NewIdentity || actual.Directory != (intent.NewHash.Length == 0))
            throw Conflict(intent.Path, "The installed object changed before manifest commit.");
        var backup = Path.Combine(_work, intent.Token + ".old");
        var displaced = Inspect(backup);
        if (intent.OldHash is not null)
        {
            if (displaced is null && _entries.GetValueOrDefault(intent.Path)?.Identity != actual.Identity)
                throw Conflict(intent.Path, "The expected previous file is missing from the interrupted replacement.");
            if (displaced is not null)
            {
                using var previous = OpenContent(backup);
                if (Key(previous.SafeFileHandle) != intent.OldIdentity
                    || await HashAsync(previous, token).ConfigureAwait(false) != intent.OldHash)
                    throw Conflict(intent.Path, "An external change raced installation. Preserved external file: " + backup);
            }
        }
        if (!actual.Directory)
        {
            using var read = OpenContent(target);
            if (Key(read.SafeFileHandle) != intent.NewIdentity || await HashAsync(read, token).ConfigureAwait(false) != intent.NewHash)
                throw Conflict(intent.Path, "The installed bytes changed before manifest commit.");
            Save(new(intent.Path, false, intent.Size, intent.SourceTicks, intent.NewHash, File.GetLastWriteTimeUtc(read.SafeFileHandle).Ticks, actual.Identity));
        }
        else Save(new(intent.Path, true, 0, 0, "", actual.Ticks, actual.Identity));
        if (!alreadyRecorded && actual.Directory) _result.CreatedDirectories++;
        else if (!alreadyRecorded)
        {
            if (intent.OldHash is null) _result.Added++;
            else _result.Updated++;
            _result.BytesWritten += intent.Size;
        }
        if (displaced is not null && intent.OldHash is not null)
            await DeleteVerifiedAsync(backup, intent.OldIdentity!, intent.OldHash, token).ConfigureAwait(false);
        _store.Clear(intent);
    }
}

