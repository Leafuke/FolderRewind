using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;

namespace FolderRewind.Interop;

/// <summary>A durable reservation. Disposing process resources must not clear an uncertain restore.</summary>
internal sealed partial class MinecraftTargetGuard
{
    internal sealed record Claim(string DomainId, Guid OperationId, string[] Roots);
    private static readonly object ProcessGate = new();
    private readonly string _directory;
    private readonly string _path;
    private readonly JsonObject _record;
    private FileStream? _owner;
    internal Claim Identity { get; }

    internal bool Covers(IEnumerable<string> paths) =>
        paths.Select(Canonical).All(candidate => Identity.Roots.Any(root => Contains(root, candidate)));

    private MinecraftTargetGuard(string directory, Claim claim, JsonObject record)
    {
        _directory = directory;
        _path = Path.Combine(directory, claim.OperationId.ToString("D") + ".json");
        Identity = claim;
        _record = record;
    }

    internal static string Canonical(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InteropError("target_unverified");
        // Directory replacement changes object identity; the normalized publication location
        // and its ancestors remain part of the exclusion even while the leaf is absent.
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try
        {
            if ((File.GetAttributes(full) & FileAttributes.Directory) == 0) throw new InteropError("target_unverified");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            var parent = Path.GetDirectoryName(full) ?? throw new InteropError("target_unverified");
            return Path.Combine(Canonical(parent), Path.GetFileName(full));
        }
        using var directory = new DirectoryPathLease(full, protectFinal: false, allowNetwork: false);
        if (!OperatingSystem.IsWindows()) return Path.TrimEndingDirectorySeparator(directory.PhysicalPath);
        using var handle = WindowsRestoreFileSystem.Open(directory.PhysicalPath, 0x80, 7);
        return Path.TrimEndingDirectorySeparator(ResolveWindowsPath(handle));
    }

    internal static string ResolveWindowsPath(SafeFileHandle handle)
    {
        var buffer = new char[512];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length)
        {
            buffer = new char[checked((int)length + 1)];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }
        if (length == 0 || length >= buffer.Length) throw new InteropError("target_unverified");
        var physical = new string(buffer, 0, (int)length);
        if (physical.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) physical = @"\\" + physical[8..];
        else if (physical.StartsWith(@"\\?\", StringComparison.Ordinal)) physical = physical[4..];
        if (!Path.IsPathFullyQualified(physical)) throw new InteropError("target_unverified");
        return physical;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle directory, [Out] char[] buffer, uint length, uint flags);

    private static bool Contains(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool Overlap(string a, string b) => Contains(a, b) || Contains(b, a);

    internal static MinecraftTargetGuard Acquire(string directory, string domain, Guid id, IEnumerable<string> targets,
        bool readOnly = false)
        => Enter(directory, domain, id, targets, readOnly, replay: false);

    internal static MinecraftTargetGuard AcquireForReplay(string directory, Claim claim)
        => Enter(directory, claim.DomainId, claim.OperationId, claim.Roots, readOnly: false, replay: true);

    internal static bool TryFinishHandoff(string directory, string domain, Guid operationId, IEnumerable<string> targets)
    {
        // Caller has verified the persisted handoff and current world session; the record and owner must also agree.
        try
        {
            var guard = AcquireForReplay(directory, new(domain, operationId, targets.ToArray()));
            try
            {
                if (guard.Identity.Roots.Length != 1 || !guard.OpenProofMatches(guard.Identity.Roots[0])) return false;
                guard.Release();
                return true;
            }
            finally { guard.Detach(); }
        }
        catch (Exception error) when (error is IOException or InteropError or UnauthorizedAccessException) { return false; }
    }

    // The publication root can be atomically replaced by restore. Only the committed
    // successor may consume this handoff, even if a different world later reuses its path.
    internal void PrepareOpen(string physicalRoot)
    {
        Locked(() =>
        {
            var root = Canonical(physicalRoot);
            if (_owner is null || Identity.Roots.Length != 1 || !string.Equals(root, Identity.Roots[0], StringComparison.OrdinalIgnoreCase)
                || !JsonNode.DeepEquals(_record, MinecraftWire.Parse(File.ReadAllText(_path, MinecraftWire.Utf8))))
                throw new InteropError("target_unverified");
            var proof = OpenProof(root);
            if (File.Exists(_path + ".open-target"))
            {
                if (!OpenProofMatches(root)) throw new InteropError("target_unverified");
                return;
            }
            AtomicFileService.Write(_path + ".open-target", stream => stream.Write(MinecraftWire.Utf8.GetBytes(MinecraftWire.Encode(proof))));
        });
    }

    private JsonObject OpenProof(string root)
    {
        var identity = WindowsRestoreFileSystem.Identity(root);
        if (!identity.Directory) throw new InteropError("target_unverified");
        return new JsonObject { ["domainId"] = Identity.DomainId, ["operationId"] = Identity.OperationId.ToString("D"),
            ["root"] = root, ["object"] = $"{identity.Volume:x16}/{identity.High:x16}/{identity.Low:x16}" };
    }

    private bool OpenProofMatches(string root) => File.Exists(_path + ".open-target") &&
        JsonNode.DeepEquals(OpenProof(root), MinecraftWire.Parse(File.ReadAllText(_path + ".open-target", MinecraftWire.Utf8)));

    internal static MinecraftTargetGuard AcquireLegacyRecovery(string directory, string domain, Guid id, string[] paths)
    {
        var marker = Path.Combine(directory, id.ToString("D") + ".json");
        if (File.Exists(marker))
        {
            var old = MinecraftWire.Parse(File.ReadAllText(marker, MinecraftWire.Utf8));
            // Only an interrupted legacy recovery with the journal's deterministic transaction id can be claimed.
            return AcquireForReplay(directory, new(old.Uuid("domainId"), id, paths));
        }
        return Acquire(directory, domain, id, paths);
    }

    private static MinecraftTargetGuard Enter(string directory, string domain, Guid id, IEnumerable<string> targets,
        bool readOnly, bool replay)
    {
        var roots = targets.Select(Canonical).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length == 0 || id == Guid.Empty || !Guid.TryParse(domain, out _)) throw new InteropError("target_unverified");
        Directory.CreateDirectory(directory);
        var record = new JsonObject { ["format"] = 1, ["operationId"] = id.ToString("D"),
            ["domainId"] = domain, ["product"] = "folderrewind", ["roots"] = MinecraftWire.Array(roots) };
        if (readOnly) record["access"] = "read";
        var guard = new MinecraftTargetGuard(directory, new(domain, id, roots), record);
        guard.Locked(() =>
        {
            bool matched = false;
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                var other = ReadRecord(path, out var existing);
                if (path.Equals(guard._path, StringComparison.OrdinalIgnoreCase))
                {
                    if (!replay || !JsonNode.DeepEquals(record, other)) throw new InteropError("request_conflict");
                    matched = true;
                    continue;
                }
                var reading = (string?)other["access"] == "read";
                if (reading && (string?)other["product"] == "folderrewind" && (string?)other["domainId"] == domain &&
                    TryRetireAbandonedRead(path)) continue;
                if (reading && readOnly) continue;
                foreach (var item in existing)
                {
                    var peerRoot = Canonical(item!.GetValue<string>());
                    if (roots.Any(p => Overlap(peerRoot, p))) throw new InteropError("world_in_use");
                }
            }
            if (replay && !matched) throw new InteropError("target_unverified");
            // The marker survives a crash. Only its current process owner can release or replay it.
            guard._owner = OpenOwner(guard._path);
            try
            {
                if (!replay)
                    AtomicFileService.Write(guard._path, stream => stream.Write(MinecraftWire.Utf8.GetBytes(MinecraftWire.Encode(record))));
            }
            catch { guard.Detach(); throw; }
        });
        return guard;
    }

    private static JsonObject ReadRecord(string path, out JsonArray roots)
    {
        var record = MinecraftWire.Parse(File.ReadAllText(path, MinecraftWire.Utf8));
        if (record["format"]?.GetValue<int>() != 1 || record["roots"] is not JsonArray { Count: > 0 } paths ||
            !string.Equals(record.Uuid("operationId"), Path.GetFileNameWithoutExtension(path), StringComparison.Ordinal) ||
            !Guid.TryParseExact(record.Required("domainId"), "D", out _) || (string?)record["access"] is not (null or "read" or "write") ||
            paths.Any(item => item is not JsonValue value || !value.TryGetValue<string>(out var root) ||
                root is null || !Path.IsPathFullyQualified(root)))
            throw new InteropError("target_unverified");
        roots = paths;
        return record;
    }

    internal void Release()
    {
        Locked(() =>
        {
            if (_owner is null) return;
            try
            {
                if (!File.Exists(_path) || !JsonNode.DeepEquals(_record, MinecraftWire.Parse(File.ReadAllText(_path, MinecraftWire.Utf8))))
                    throw new InteropError("target_unverified");
                File.Delete(_path + ".open-target");
                File.Delete(_path);
            }
            finally { Detach(); }
        });
    }

    // Keep the durable exclusion when the operation or its handoff cannot be proved complete.
    internal void Detach() => Interlocked.Exchange(ref _owner, null)?.Dispose();

    private static FileStream OpenOwner(string record) => new(record + ".owner", FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    private static bool TryRetireAbandonedRead(string path)
    {
        FileStream owner;
        try { owner = OpenOwner(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        using (owner) File.Delete(path);
        return true;
    }

    private void Locked(Action action) => Locked(_directory, action);

    private static void Locked(string directory, Action action)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("FolderRewind target admission uses Windows file locks.");
        lock (ProcessGate)
        {
            using var file = new FileStream(Path.Combine(directory, "admission.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.ReadWrite);
            file.Lock(0, 1);
            try { action(); }
            finally { file.Unlock(0, 1); }
        }
    }
}
