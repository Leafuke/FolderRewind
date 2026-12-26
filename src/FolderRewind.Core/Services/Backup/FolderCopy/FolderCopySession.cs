using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.Artifacts;
using FolderRewind.Plugin.Runtime.IO;
using static FolderRewind.Services.FolderCopyFileSystem;

namespace FolderRewind.Services;

/// <summary>One source, one owned output slot. Only InstallAsync authorizes publishing a sealed read.</summary>
public sealed partial class FolderCopySession : IDisposable
{
    public const string ControlDirectoryName = ".folderrewind-copy";

    private readonly FolderCopyRequest _request;
    private readonly List<IDisposable> _leases = [];
    private readonly List<(string Name, string Identity)> _sealedFiles = [];
    private readonly FolderCopyResult _result = new();
    private readonly Dictionary<string, CopyCandidate> _candidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CopyStamp?> _before = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sourceDirectories = new(StringComparer.Ordinal);
    private DirectoryPathLease? _sourceHold;
    private readonly string _source, _parent, _slot, _control, _local;
    private FolderCopyStore _store = null!;
    private Dictionary<string, CopyEntry> _entries = null!;
    private Dictionary<string, CopyIntent> _pending = null!;
    private Dictionary<string, ConfirmedCopyFile> _confirmed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _confirmedNames = new(StringComparer.Ordinal);
    private string _work = "", _sourceIdentity = "";
    private bool _baselineTrusted, _sealed, _started, _installed, _disposed, _runRecorded, _finished;
    private long _bytesRead;
    public FolderCopyResult Result => _result;

    private FolderCopySession(FolderCopyRequest request)
    {
        _request = request;
        if (!IsValidOutputName(request.OutputName)) throw new ArgumentException("Invalid copy output name.");
        if (new[] {request.SourceRoot, request.DestinationParent, request.StateRoot}.Any(path => !Path.IsPathFullyQualified(path)))
            throw new ArgumentException("Copy roots must be absolute paths.");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FolderId);
        _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.SourceRoot));
        if (request.ResolveConflictPath is not null || request.ExpectedTargetDigest is not null)
        {
            if (request.ResolveConflictPath is null || request.ExpectedTargetDigest is not { Length: 64 } digest
                || digest.Any(c => !Uri.IsHexDigit(c)) || request.VerifyOnly)
                throw new ArgumentException("A conflict repair requires one path and its observed SHA-256 digest.");
            Resolve(_source, request.ResolveConflictPath);
        }
        _parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.DestinationParent));
        _slot = Path.Combine(_parent, request.OutputName);
        _control = Path.Combine(_parent, ControlDirectoryName);
        _local = Path.Combine(Path.GetFullPath(request.StateRoot), HistoryRepositoryPaths.EncodeConfigPathSegment(new HistoryConfigId(request.ConfigId)));
    }

    public static bool IsValidOutputName(string? name) => IsSafeSegment(name)
        && !string.Equals(name, ControlDirectoryName, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(name, PreviewStoragePaths.DirectoryName, StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeSegment(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.EndsWith('.') || name.EndsWith(' ')) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3]));
    }

    private static string Resolve(string root, string relative)
    {
        if (relative != ArtifactPathRules.NormalizeRelativePath(relative) || !relative.Split('/').All(IsSafeSegment))
            throw new InvalidDataException("Invalid copy path: " + relative);
        return ArtifactPathRules.ResolveUnderRoot(root, relative);
    }

    public static FolderCopySession Open(FolderCopyRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var session = new FolderCopySession(request);
        try { session.Preflight(token); return session; }
        catch (Exception error)
        {
            session.Dispose();
            if (error is FolderCopyException or OperationCanceledException) throw;
            throw new FolderCopyException(FolderCopyIssue.From("target", "preflight", request.OutputName, error), error);
        }
    }

    private T Hold<T>(T value) where T : IDisposable { _leases.Add(value); return value; }
    private static string ShortKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));

    private static string Physical(string path)
    {
        try { using var existing = Pin(path); return existing.PhysicalPath; }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null) throw;
            return Path.Combine(Physical(parent), Path.GetFileName(path));
        }
    }

    private static void Disjoint(string left, string right)
    {
        if (!BackupPathOverlapPolicy.Validate(left, right).IsSafe)
            throw new IOException($"Overlapping or invalid copy paths: {left}, {right}");
    }

    private void Preflight(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Folder copies require Windows.");
        DirectoryPathLease source;
        try { source = Hold(Pin(_source)); }
        catch (Exception e) { throw new FolderCopyException(FolderCopyIssue.From("source", "preflight", "", e), e); }
        _sourceIdentity = Key(source.Identity);
        _sourceHold = source;
        var physicalParent = Physical(_parent);
        var physicalSlot = Physical(_slot);
        var physicalControl = Physical(_control);
        var physicalState = Physical(_request.StateRoot);
        Disjoint(source.PhysicalPath, physicalSlot);
        Disjoint(source.PhysicalPath, physicalControl);
        Disjoint(source.PhysicalPath, physicalState);
        Disjoint(physicalSlot, physicalState);
        Disjoint(physicalControl, physicalState);
        foreach (var protectedRoot in _request.ProtectedRoots)
        {
            var protectedPath = Physical(Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedRoot)));
            Disjoint(source.PhysicalPath, protectedPath);
            Disjoint(physicalSlot, protectedPath);
            Disjoint(physicalControl, protectedPath);
        }

        var drive = new DriveInfo(Path.GetPathRoot(_parent)!);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The copy target requires a local fixed NTFS volume.");
        for (var dir = new DirectoryInfo(_parent); dir.Parent is { } parent; dir = parent)
        {
            if (dir.Name.Equals(ControlDirectoryName, StringComparison.OrdinalIgnoreCase)
                || File.Exists(Path.Combine(parent.FullName, ControlDirectoryName, ShortKey(dir.Name) + ".owner")))
                throw new IOException("A copy destination cannot be nested inside an owned copy root.");
        }
        var parentHold = Hold(_request.VerifyOnly ? Pin(_parent) : EnsureDirectory(_parent));
        if (!string.Equals(parentHold.PhysicalPath, physicalParent, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Copy parent changed during preflight.");
        Hold(_request.VerifyOnly ? Pin(_control) : EnsureDirectory(_control));
        var slotNameKey = ShortKey(_request.OutputName);
        Hold(Lock(Path.Combine(_control, slotNameKey + ".lock")));
        var marker = Path.Combine(_control, slotNameKey + ".owner");
        var statePath = Path.Combine(_local, "state.sqlite");
        var slotKey = ShortKey(_request.FolderId + "\0" + _slot);
        OpenStore(statePath, slotKey, Inspect(marker) is not null);
        var binding = _store.Binding();
        var initializing = _store.Initializing();
        if (binding is null && initializing is null && !_request.VerifyOnly && Inspect(marker) is not null)
            throw new IOException("The copy destination has no matching local inventory.");
        var slotHold = Hold(binding.HasValue || _request.VerifyOnly ? Pin(_slot) : EnsureDirectory(_slot));
        if (!string.Equals(slotHold.PhysicalPath, physicalSlot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The physical copy slot changed during preflight.");
        var physicalKey = Key(slotHold.Identity);
        Hold(Lock(Path.Combine(_control, physicalKey + ".lock")));
        var claim = Path.Combine(_control, physicalKey + ".claim");
        CopyOwnership ownership;
        if (binding.HasValue || _request.VerifyOnly)
        {
            ownership = ReadOwnership(marker);
            if (ownership != ReadOwnership(claim) || ownership.Config != _request.ConfigId
                || ownership.Folder != _request.FolderId || binding.HasValue && ownership.Nonce != binding.Value.Owner
                || ownership.Parent != Key(parentHold.Identity) || ownership.Slot != Key(slotHold.Identity))
                throw new IOException("The physical copy destination or its ownership has changed.");
            _result.LastCompleteUtc = binding?.LastComplete;
            _baselineTrusted = binding?.SourceIdentity == _sourceIdentity && binding?.Boundary == _request.BoundaryFingerprint;
        }
        else
        {
            if (initializing is null && (Inspect(marker) is not null || Inspect(claim) is not null))
                throw new IOException("The copy destination has no matching local inventory.");
            if (Directory.EnumerateFileSystemEntries(_slot).Any()) throw new IOException("Existing copy output directory is not empty.");
            ownership = new(_request.ConfigId, _request.FolderId, initializing?.Owner ?? Guid.NewGuid().ToString("N"), Key(parentHold.Identity), physicalKey);
            if (initializing is { } pending && (pending.Parent != ownership.Parent || pending.Physical != ownership.Slot))
                throw new IOException("The destination was replaced during initialization.");
            if (initializing is null) _store.StartBinding(ownership.Nonce, ownership.Parent, ownership.Slot);
            EnsureOwnership(claim, ownership);
            EnsureOwnership(marker, ownership);
            _store.Bind(ownership.Nonce);
        }
        if (!Guid.TryParseExact(ownership.Nonce, "N", out _)) throw new InvalidDataException("Invalid copy owner ID.");
        _work = Path.Combine(_control, ownership.Nonce);
        Hold(_request.VerifyOnly ? Pin(_work) : EnsureDirectory(_work));

        _entries = _store.Entries();
        _pending = _store.Intents();
        _confirmed = _store.Confirmed();
        foreach (var file in _confirmed.Values)
        {
            if (file.Name != Path.GetFileName(file.Name) || Path.GetExtension(file.Name) != ".sealed"
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _))
                throw new InvalidDataException("Invalid confirmed capture name.");
            _confirmedNames.Add(file.Name);
        }
        if (!_request.VerifyOnly)
        {
            var pendingNames = _pending.Values.Select(i => i.Token + ".new").ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, local, identity) in _store.Scratch())
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _)
                    || name != Path.GetFileName(name) || Path.GetExtension(name) != (local ? ".sealed" : ".new"))
                    throw new InvalidDataException("Invalid temporary copy name.");
                if (local && _confirmedNames.Contains(name)) continue;
                if (!pendingNames.Contains(name)) DeleteOwnedScratch(Path.Combine(local ? _local : _work, name), identity);
                _store.ForgetScratch(name);
            }
        }
        foreach (var entry in _entries.Values)
        {
            token.ThrowIfCancellationRequested();
            string path = Resolve(_slot, entry.Path);
            try { _before[entry.Path] = Inspect(path); }
            catch (IOException) { _before[entry.Path] = null; } // Recheck the affected entry under the installation guard.
        }
        if (!_request.VerifyOnly)
        {
            // Ask both volumes for capacity before a game freeze. Only the protected inventory
            // establishes which previously tracked files still exist and actually need space.
            IDisposable local;
            try { local = ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(_local, 1)); }
            catch (IOException e) { throw new FolderCopyException(FolderCopyIssue.From("staging", "preflight", "", e), e); }
            using (local)
            using (ArtifactSpaceBudget.Shared.Reserve(new ArtifactSpaceRequest(_work, 1))) { }
        }
    }

    private sealed record CopyOwnership(string Config, string Folder, string Nonce, string Parent, string Slot);

    private void OpenStore(string statePath, string slotKey, bool owned)
    {
        try
        {
            if (!_request.VerifyOnly) Hold(EnsureDirectory(_local));
            else if (Directory.Exists(_local)) Hold(Pin(_local));
            var missing = Inspect(statePath) is null;
            if (missing && !_request.VerifyOnly && owned)
                throw new IOException("The copy inventory is missing. Verify the existing copy before selecting a new destination.");
            if (!missing) Hold(FolderCopyFileSystem.PinControlFile(statePath));
            _store = Hold(new FolderCopyStore(missing && _request.VerifyOnly ? ":memory:" : statePath, slotKey));
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (_request.VerifyOnly && e.SqliteErrorCode is 11 or 26)
        { _store = Hold(new FolderCopyStore(":memory:", slotKey)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { throw new FolderCopyException(FolderCopyIssue.From("staging", "inventory", "", e), e); }
    }

    private static CopyOwnership ReadOwnership(string path)
    {
        using var stream = OpenContent(path);
        if (stream.Length > 16 * 1024) throw new InvalidDataException("Invalid copy ownership marker.");
        return JsonSerializer.Deserialize<CopyOwnership>(stream) ?? throw new InvalidDataException("Missing copy ownership.");
    }

    private static void EnsureOwnership(string path, CopyOwnership owner)
    {
        if (Inspect(path) is not null)
        {
            if (ReadOwnership(path) != owner) throw new IOException("A different owner already claimed this copy slot.");
            return;
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string identity;
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            identity = Key(stream.SafeFileHandle);
            JsonSerializer.Serialize(stream, owner);
            stream.Flush(true);
        }
        try { File.Move(temp, path, overwrite: false); }
        finally { DeleteOwnedScratch(temp, identity); }
    }

    private void RecordPhase(string phase) => _store.Stage(_request.RunId, phase, _candidates.Count, _bytesRead, _result);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_runRecorded && !_finished) RecordPhase(_installed ? "interrupted-install" : "discarded-capture");
            foreach (var (name, identity) in _sealedFiles)
            {
                if (_confirmedNames.Contains(name)) continue;
                try
                {
                    DeleteOwnedScratch(Path.Combine(_local, name), identity);
                    _store.ForgetScratch(name);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        finally
        {
            for (int i = _leases.Count - 1; i >= 0; i--) _leases[i].Dispose();
        }
    }
}

