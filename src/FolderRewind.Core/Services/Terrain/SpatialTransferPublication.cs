using FolderRewind.History.Merge;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using System.Text.Json;

namespace FolderRewind.Services;

internal sealed class SpatialTransferPublication : IDisposable
{
    private sealed record Journal(Guid Id, string Parent, RestoreObjectIdentity ParentId, string Name,
        RestoreObjectIdentity StageId, RestoreObjectIdentity? WorldId, bool Ready);
    private readonly FileStream _active;
    private readonly string _journalPath;
    private readonly DirectoryPathLease _parent;
    private readonly DirectoryPathLease _stage;
    private readonly StreamWriter _ownership;
    private readonly Dictionary<string, RestoreObjectIdentity> _members = new(StringComparer.Ordinal);
    private Journal _journal;
    private bool _published;
    internal string? CleanupDiagnostic { get; private set; }
    internal string Stage => StagePath(_journal);
    internal string Result => Path.Combine(Stage, "world");
    private static string StagePath(Journal j) => Path.Combine(j.Parent, ".folderrewind-terrain-" + j.Id.ToString("N"));
    private static string RecordRoot(string state) => Path.Combine(state, "terrain-operations");

    internal static void ValidateDestination(string source, string target, string output, string state)
    {
        if (!Path.IsPathFullyQualified(output)) throw new IOException("The output path must be absolute.");
        var parent = Path.GetDirectoryName(output) ?? throw new IOException("Output parent is missing.");
        var name = Path.GetFileName(output);
        SemanticMergeSourceView.Canonical(name);
        if (name.StartsWith(".folderrewind-", StringComparison.OrdinalIgnoreCase)) throw new IOException("The output name is reserved.");
        using var p = new DirectoryPathLease(parent);
        using var s = new DirectoryPathLease(source);
        using var t = new DirectoryPathLease(target);
        var result = Path.Combine(p.PhysicalPath, name);
        static bool Overlap(string a, string b) => DirectoryPathBoundary.Contains(a, b) || DirectoryPathBoundary.Contains(b, a);
        if (s.Identity == t.Identity || Overlap(s.PhysicalPath, t.PhysicalPath) || Overlap(result, s.PhysicalPath)
            || Overlap(result, t.PhysicalPath) || !BackupPathOverlapPolicy.Validate(output, state).IsSafe
            || !BackupPathOverlapPolicy.Validate(state, source, target).IsSafe)
            throw new IOException("The world inputs, output and application state must be disjoint.");
        if (WindowsRestoreFileSystem.TryIdentity(result) is not null) throw new IOException("The output name is already occupied: " + output);
    }

    internal static SpatialTransferPublication Create(string state, string source, string target, string output, long requiredBytes)
    {
        ValidateDestination(source, target, output, state);
        return new(state, output, requiredBytes);
    }
    private SpatialTransferPublication(string state, string output, long requiredBytes)
    {
        _parent = new(Path.GetDirectoryName(output)!);
        try
        {
            var (parentId, available) = WindowsRestoreFileSystem.RequireLocalNtfs(_parent.PhysicalPath);
            if ((ulong)requiredBytes > available) throw new IOException("There is insufficient space to stage this world.");
            Guid id = Guid.NewGuid();
            var records = RecordRoot(state);
            Directory.CreateDirectory(records);
            _journalPath = Path.Combine(records, id.ToString("N") + ".json");
            _active = new(_journalPath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            try
            {
                var stage = Path.Combine(_parent.PhysicalPath, ".folderrewind-terrain-" + id.ToString("N"));
                var created = WindowsRestoreFileSystem.CreateDirectoryNew(stage, parentId);
                using (created.Handle)
                {
                    _stage = new(stage);
                    _journal = new(id, _parent.PhysicalPath, parentId, Path.GetFileName(output), created.Identity, null, false);
                    _ownership = new StreamWriter(new FileStream(_journalPath + ".members", FileMode.CreateNew, FileAccess.Write,
                        FileShare.Read, 65536, FileOptions.WriteThrough)) { AutoFlush = true };
                    Save();
                }
                try
                {
                    var world = WindowsRestoreFileSystem.CreateDirectoryNew(Result, _journal.StageId);
                    using (world.Handle) { Record(Result, world.Identity); _journal = _journal with { WorldId = world.Identity }; Save(); }
                }
                catch { _ownership.Dispose(); _stage.Dispose(); throw; }
            }
            catch { _active.Dispose(); throw; }
        }
        catch { _parent.Dispose(); throw; }
    }
    private void Save() => AtomicFileService.Write(_journalPath, stream => JsonSerializer.Serialize(stream, _journal));

    private sealed record Member(string Path, RestoreObjectIdentity Identity);
    private string Relative(string path)
    {
        var relative = Path.GetRelativePath(Stage, path).Replace('\\', '/');
        SemanticMergeSourceView.Canonical(relative);
        return relative;
    }
    private void Record(string path, RestoreObjectIdentity identity)
    {
        string relative = Relative(path);
        _ownership.WriteLine(JsonSerializer.Serialize(new Member(relative, identity)));
        _members[relative] = identity;
    }
    internal void EnsureDirectory(string path)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(Stage, path)) return;
        var key = Relative(path);
        if (_members.TryGetValue(key, out var existing))
        {
            if (!existing.Directory || WindowsRestoreFileSystem.TryIdentity(path) != existing)
                throw new IOException("A private transfer directory changed: " + key);
            return;
        }
        var parent = Path.GetDirectoryName(path)!;
        EnsureDirectory(parent);
        var expectedParent = parent == Stage ? _journal.StageId : _members[Relative(parent)];
        var created = WindowsRestoreFileSystem.CreateDirectoryNew(path, expectedParent);
        using (created.Handle) Record(path, created.Identity);
    }
    private DirectoryPathLease PinParent(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        EnsureDirectory(parent);
        var pin = new DirectoryPathLease(parent);
        var id = parent == Stage ? _journal.StageId : _members[Relative(parent)];
        if (StringComparer.OrdinalIgnoreCase.Equals(parent, pin.PhysicalPath) && WindowsRestoreFileSystem.Identity(parent) == id) return pin;
        pin.Dispose(); throw new IOException("Private transfer parent binding changed.");
    }
    internal FileStream CreateFile(string path)
    {
        using var parent = PinParent(path);
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        try { Record(path, WindowsRestoreFileSystem.Identity(file.SafeFileHandle)); return file; }
        catch { file.Dispose(); throw; }
    }
    internal void RemoveFile(string path)
    {
        using var pin = PinParent(path);
        var key = Relative(path);
        if (!_members.TryGetValue(key, out var id) || id.Directory) throw new IOException("Unowned private transfer file.");
        WindowsRestoreFileSystem.DeleteOwned(path, id);
        _members.Remove(key);
    }
    internal void InstallFile(string file, string target)
    {
        using var from = PinParent(file);
        using var to = PinParent(target);
        var id = _members[Relative(file)];
        if (_members.ContainsKey(Relative(target))) RemoveFile(target);
        // Retain both owned names in the append-only record across the rename crash boundary.
        Record(target, id);
        WindowsRestoreFileSystem.MoveOwnedNoReplace(file, target, id, WindowsRestoreFileSystem.Identity(from.PhysicalPath),
            WindowsRestoreFileSystem.Identity(to.PhysicalPath));
        _members.Remove(Relative(file));
    }

    internal void Publish(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _journal = _journal with { Ready = true };
        Save();
        token.ThrowIfCancellationRequested();
        // 一旦无覆盖移动开始，仅根据目录身份判断是否发布。玩家可能随即打开和修改该目录。
        WindowsRestoreFileSystem.MoveOwnedNoReplace(Result, Path.Combine(_journal.Parent, _journal.Name),
            _journal.WorldId!, _journal.StageId, _journal.ParentId);
        _published = true;
    }

    internal static IReadOnlyList<string> Recover(string state)
    {
        var dir = RecordRoot(state);
        var issues = new List<string>();
        if (!Directory.Exists(dir)) return issues;
        foreach (var path in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                FileStream exclusive;
                try { exclusive = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
                catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { continue; }
                using var operationLock = exclusive;
                if (!File.Exists(path)) continue;
                var record = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Empty publication record.");
                if (record.Id.ToString("N") != Path.GetFileNameWithoutExtension(path) || !Path.IsPathFullyQualified(record.Parent)
                    || Path.GetFileName(record.Name) != record.Name) throw new InvalidDataException("Invalid publication record.");
                SemanticMergeSourceView.Canonical(record.Name);
                Finish(record, path);
            }
            catch (Exception error) { issues.Add(path + " — " + error.Message); }
        }
        return issues;
    }

    private static void Finish(Journal record, string journalPath)
    {
        using var parent = new DirectoryPathLease(record.Parent);
        if (WindowsRestoreFileSystem.Identity(parent.PhysicalPath) != record.ParentId)
            throw new IOException("The publication parent was replaced.");
        var stage = StagePath(record);
        var occupied = WindowsRestoreFileSystem.TryIdentity(Path.Combine(record.Parent, record.Name));
        if (record.Ready && occupied is not null && occupied != record.WorldId)
            throw new IOException("A different directory or file occupies the publication name.");
        if (record.Ready && occupied != record.WorldId && WindowsRestoreFileSystem.TryIdentity(Path.Combine(stage, "world")) != record.WorldId)
            throw new IOException("Neither the staged world nor the published directory could be identified.");
        if (WindowsRestoreFileSystem.TryIdentity(stage) is { } current)
        {
            if (current != record.StageId) throw new IOException("The private staging directory was replaced.");
            var members = new HashSet<Member>();
            foreach (var line in File.ReadLines(journalPath + ".members"))
                members.Add(JsonSerializer.Deserialize<Member>(line) ?? throw new IOException("Incomplete staging ownership record."));
            DeleteStagingTree(stage, stage, current, members);
        }
        // Recovery never touches the final path, including a world that has since been edited or moved.
        File.Delete(journalPath + ".members");
        File.Delete(journalPath);
    }
    private static void DeleteStagingTree(string stage, string path, RestoreObjectIdentity expected, HashSet<Member> members)
    {
        using (var pin = new DirectoryPathLease(path))
        {
            if (WindowsRestoreFileSystem.Identity(path) != expected || !StringComparer.OrdinalIgnoreCase.Equals(pin.PhysicalPath, path))
                throw new IOException("The staging directory binding changed.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected staging link: " + entry);
                var id = WindowsRestoreFileSystem.Identity(entry);
                var relative = Path.GetRelativePath(stage, entry).Replace('\\', '/');
                if (!members.Contains(new(relative, id))) throw new IOException("Unexpected entry in private staging: " + relative);
                if (id.Directory) DeleteStagingTree(stage, entry, id, members);
                else WindowsRestoreFileSystem.DeleteOwned(entry, id);
            }
        }
        WindowsRestoreFileSystem.DeleteOwned(path, expected);
    }
    public void Dispose()
    {
        try
        {
            try
            {
                try { _ownership.Dispose(); }
                finally { _stage.Dispose(); }
                Finish(_journal, _journalPath);
            }
            finally { _active.Dispose(); _parent.Dispose(); }
        }
        catch (Exception error) when (_published)
        {
            // The no-replace move already committed. Keep the ready journal for recovery and tell the caller
            // about cleanup separately, so the player does not retry creation against their published world.
            CleanupDiagnostic = _journalPath + " — " + error.Message;
        }
    }
}
