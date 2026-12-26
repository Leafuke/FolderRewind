using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services;
using System.Runtime.InteropServices;
using System.Text;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryStorageSiblingTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("fr-sibling-").FullName;
    private readonly HistoryConfigId _project = new(Guid.NewGuid().ToString());
    private readonly SourceId _source = new(Guid.NewGuid());

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    private HistoryArchiveStorageOwnership Ownership(params string[] siblings)
    {
        var project = new HistoryStorageProject(_project, "test", _root, HistoryRepositoryPaths.ForConfigDirectory(_root, _project),
            [new(_source, "selected", _root), .. siblings.Select(name => new HistoryStorageSource(new(Guid.NewGuid()), name, _root))]);
        return new(_ => Task.FromResult<IReadOnlyList<HistoryStorageProject>>([project]));
    }

    private Task<IDisposable> Pin(HistoryArchiveStorageOwnership ownership, params string[] paths)
        => ownership.PinAsync(_project, paths, default, _source, includeRegistrations: false);

    [TestMethod]
    public async Task OrdinaryAndFutureSlotsAreCheckedWithoutRepinningEveryAncestor()
    {
        var ownership = Ownership("existing", "future");
        Directory.CreateDirectory(Path.Combine(_root, "existing"));
        var archive = Path.Combine(_root, "selected");
        var metadata = Path.Combine(_root, "_metadata", "selected");
        using var diagnostics = HistoryOperationDiagnostics.Begin("slot-probe");
        using (await Pin(ownership, archive, metadata)) { }
        Directory.CreateDirectory(Path.Combine(_root, "_metadata", "existing"));
        using (await Pin(ownership, archive, metadata)) { }
        diagnostics.Dispose();
        Assert.AreEqual(8L, diagnostics.Summary!.Counters["storage-slot-comparisons"]);
        if (OperatingSystem.IsWindows() && !_root.StartsWith(@"\\", StringComparison.Ordinal)
            && DirectoryPathBoundary.FindRedirectedEntry(_root, Path.GetPathRoot(_root)!) is null)
            Assert.AreEqual(8L, diagnostics.Summary.Counters["storage-pinned-parent-comparisons"]);
    }

    [TestMethod]
    public async Task TargetIsPinnedButSiblingAndMetadataParentsAreReleasedBeforeReturning()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "selected")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var metadata = Directory.CreateDirectory(Path.Combine(_root, "_metadata")).FullName;
        var destination = Path.Combine(_root, "renamed-target");
        using (await Pin(Ownership("other"), target))
        {
            Directory.Move(sibling, Path.Combine(_root, "renamed-other"));
            Directory.Move(metadata, Path.Combine(_root, "renamed-metadata"));
            Assert.Throws<IOException>(() => Directory.Move(target, destination));
        }
        Directory.Move(target, destination);
    }

    [TestMethod]
    public async Task ExistingSlotCoversFutureChildrenIncludingShortNameAliases()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "folder with a long name"));
        var future = Path.Combine(directory.FullName, "future-child");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory.Name };
        var shortName = new StringBuilder(1024);
        var size = GetShortPathNameW(directory.FullName, shortName, (uint)shortName.Capacity);
        if (size > 0 && size < shortName.Capacity) names.Add(Path.GetFileName(shortName.ToString()));
        foreach (var name in names)
        {
            var conflict = await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() => Pin(Ownership(name), future));
            Assert.IsFalse(conflict.Conflict.OwnershipUnknown);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string path, StringBuilder shortPath, uint length);

    [TestMethod]
    public async Task MissingNamesCollideAfterSanitizationAndAtMetadataAncestors()
    {
        foreach (var (name, target) in new[]
        {
            ("case:name", Path.Combine(_root, "CASE_NAME")),
            ("case:name", Path.Combine(_root, "_metadata", "case_name")),
            ("_metadata", Path.Combine(_root, "_metadata", "selected"))
        })
        {
            var conflict = await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() => Pin(Ownership(name), target));
            Assert.IsFalse(conflict.Conflict.OwnershipUnknown);
        }
    }

    [TestMethod]
    public async Task NewLinkToTargetOrAncestorIsObservedOnNextPin()
    {
        var selected = Directory.CreateDirectory(Path.Combine(_root, "selected")).FullName;
        var leaf = Path.Combine(_root, "other");
        var ownership = Ownership("other");
        using (await Pin(ownership, selected)) { }
        Directory.CreateSymbolicLink(leaf, selected);
        var alias = await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() => Pin(ownership, selected));
        Assert.IsFalse(alias.Conflict.OwnershipUnknown);
        Directory.Delete(leaf);
        Directory.CreateSymbolicLink(leaf, _root);
        var ancestor = await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() => Pin(ownership, selected));
        Assert.IsFalse(ancestor.Conflict.OwnershipUnknown);
    }

    [TestMethod]
    public async Task MetadataRedirectionCreatedWhileReadingClaimsIsNotMissed()
    {
        var physical = Directory.CreateDirectory(Path.Combine(_root, "physical")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(physical, "other")).FullName;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownership = new HistoryArchiveStorageOwnership(async token =>
        {
            ready.SetResult();
            await resume.Task.WaitAsync(token);
            return [new(_project, "test", _root, HistoryRepositoryPaths.ForConfigDirectory(_root, _project),
                [new(_source, "selected", _root), new(new(Guid.NewGuid()), "other", _root)])];
        });
        var pending = Pin(ownership, target);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { Directory.CreateSymbolicLink(Path.Combine(_root, "_metadata"), physical); }
        finally { resume.SetResult(); }
        var conflict = await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() => pending);
        Assert.IsFalse(conflict.Conflict.OwnershipUnknown);
    }

    [TestMethod]
    public async Task InaccessibleSiblingIsNotInterpretedAsMissing()
    {
        var path = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        using var denied = WindowsRestoreFileSystem.Open(path, 0x81, 0);
        var conflict = await Assert.ThrowsExactlyAsync<HistoryStorageConflictException>(() =>
            Pin(Ownership("other"), Path.Combine(_root, "selected")));
        Assert.IsTrue(conflict.Conflict.OwnershipUnknown);
    }
}
