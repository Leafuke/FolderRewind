#if TEXTREWIND_ACCEPTANCE
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private static async Task RunTextSemanticsAsync(BackupConfig config, string root, CancellationToken token)
    {
        using var seed = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "textrewind-ui.json"), token));
        string Field(string key) => seed.RootElement.GetProperty(key).GetString() ?? throw new InvalidDataException("Missing seed field: " + key);
        var source = new SourceId(Guid.Parse(Field("sourceId")));
        var left = VersionId.Parse(Field("referenceVersionId")); var right = VersionId.Parse(Field("selectedVersionId"));
        var mergeId = VersionId.Parse(Field("mergeVersionId"));
        var path = Field("relativePath");
        var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config, token);
        var store = history.MergeSessions;
        var sessions = store.List().Count;
        var count = (await history.Query.GetAllVersionsAsync(token)).Count;
        var workspace = (await history.WorkspaceStore.LoadAsync(token)).Value!;
        var target = config.SourceFolders.Single(f => Guid.Parse(f.Id) == source.Value).Path;
        var live = await MergeTreeManifest.ReadAsync(target, _ => true, token);
        var folder = await HistoryFileComparison.OpenAsync(config, source.Value, left, right, token);
        await using (folder)
        {
            if (!folder.Changes.Any(c => c.Path == path && c.Kind == HistoryFileChangeKind.Modified))
                throw new InvalidDataException("The cross-branch comparison missed the changed text.");
            var provider = folder.Providers.Single(p => p.PluginId.Value == "com.folderrewind.textrewind");
            var result = await folder.CompareAsync(path, provider.Key, token);
            if (result is null || !result.Lines.Any(line => line.LeftText == Field("expectedOldLine"))
                || !result.Lines.Any(line => line.RightText == Field("expectedNewLine")))
                throw new InvalidDataException("The installed comparison provider returned different cross-branch lines.");
            var json = await folder.CompareAsync("settings.json", provider.Key, token);
            var format = await folder.CompareAsync("format.txt", provider.Key, token);
            if (json is null || !json.Fields.Any(field => field.Pointer == Field("jsonPointer"))
                || format?.LeftFormat?.HasBom != false || format.RightFormat?.HasBom != true)
                throw new InvalidDataException("Expected a JSON field position and a BOM-only change.");
            if (await folder.CompareAsync("binary.dat", provider.Key, token) is not null)
                throw new InvalidDataException("Binary file was claimed for text comparison.");
        }
        var rangeA = VersionId.Parse(Field("rangeReferenceVersionId"));
        await using (var filtered = await HistoryFileComparison.OpenAsync(config, source.Value, rangeA, VersionId.Parse(Field("rangeComparedVersionId")), token))
        {
            var rows = filtered.Changes.ToDictionary(row => row.Path);
            if (rows["notes.txt"].Kind != HistoryFileChangeKind.Deleted || rows["logs/a.txt"].Right != MergePathPresence.Filtered)
                throw new InvalidDataException("Excluded and deleted files were confused.");
        }
        await using (var legacy = await HistoryFileComparison.OpenAsync(config, source.Value, rangeA, VersionId.Parse(Field("unknownVersionId")), token))
        {
            if (legacy.Changes.Single(row => row.Path == "notes.txt").Right != MergePathPresence.Unknown)
                throw new InvalidDataException("Legacy absence was presented as a deletion.");
            var provider = legacy.Providers.Single(p => p.PluginId.Value == TextPluginId);
            var lines = await legacy.CompareAsync(path, provider.Key, token);
            if (lines is null || !lines.Lines.Any(line => line.RightText == "# Legacy notes"))
                throw new InvalidDataException("A present file in an old partial representation was not readable.");
        }
        var mergeVersion = await history.Query.GetVersionAsync(mergeId, token) ?? throw new InvalidDataException("Two-parent fixture is missing.");
        if (mergeVersion.ParentVersionIds.Length != 2 || !mergeVersion.ParentVersionIds.Contains(VersionId.Parse(Field("otherParentVersionId"))))
            throw new InvalidDataException("The merge fixture does not expose both semantic parents.");
        foreach (var parent in mergeVersion.ParentVersionIds)
        {
            await using var parentComparison = await HistoryFileComparison.OpenAsync(config, source.Value, parent, mergeId, token);
            if (parentComparison.Changes.Count == 0) throw new InvalidDataException("Expected changes against each merge parent.");
        }
        if (store.List().Count != sessions || (await history.Query.GetAllVersionsAsync(token)).Count != count
            || !HistoryRestoreTransactionJournalStore.WorkspaceEquals(workspace, (await history.WorkspaceStore.LoadAsync(token)).Value!)
            || (await MergeTreeManifest.ReadAsync(target, _ => true, token)).Digest != live.Digest)
            throw new InvalidDataException("The read-only comparison changed history, workspace or working files.");

        var binding = PluginV3SemanticMerge.Options(config).Single(p => p.Binding.ProviderId.PluginId.Value == "com.folderrewind.textrewind").Binding;
        var session = await NativeHistoryApplicationService.StartMergeAsync(config, new(Guid.Parse(Field("sourceBranchId"))), token, binding)
            ?? throw new InvalidDataException("Expected a three-way text merge.");
        var restore = await NativeHistoryApplicationService.CreateRestoreServiceAsync(config);
        var service = NativeHistoryApplicationService.MergeCore(history, restore, session);
        var conflicts = service.AllConflicts(session).Select(row => row.Conflict).ToArray();
        var conflict = conflicts.Single(c => c.SemanticSubject?.Presentation?.OutputPath == path);
        var unresolved = await SemanticFilePreview.ReadAsync(config, session, conflict, token);
        if (unresolved.Candidate is not null || unresolved.Descriptor.Data.GetProperty("conflicts").GetArrayLength() < 2)
            throw new InvalidDataException("Expected two unresolved text conflict sections.");

        async Task<string> CheckCandidateAsync(MergeConflict selected, byte[] expected)
        {
            var preview = await SemanticFilePreview.ReadAsync(config, session, selected, token);
            using var expectedStream = new MemoryStream(expected, false);
            if (preview.Candidate is not { } candidate || candidate.Length != expected.LongLength
                || candidate.ContentDigest != await SemanticMergeSourceView.DigestAsync(expectedStream, token))
                throw new InvalidDataException("The displayed candidate identity differs from the exact expected bytes.");
            using var output = new MemoryStream();
            await SemanticFilePreview.ExportCandidateAsync(config, session, selected, output, token);
            var actual = output.ToArray();
            if (!actual.SequenceEqual(expected)) throw new InvalidDataException("Candidate export changed bytes.");
            return Convert.ToHexString(SHA256.HashData(actual));
        }
        var preferencesPath = Field("jsonConflictPath");
        var preferences = conflicts.Single(c => c.SemanticSubject?.Presentation?.OutputPath == preferencesPath);
        var beforeChoice = await SemanticFilePreview.ReadAsync(config, session, preferences, token);
        var preferenceConflicts = beforeChoice.Descriptor.Data.GetProperty("conflicts").EnumerateArray().ToArray();
        if (beforeChoice.Candidate is not null || beforeChoice.Descriptor.Data.GetProperty("mode").GetString() != "json"
            || preferenceConflicts.Length != 1 || preferenceConflicts[0].GetProperty("pointer").GetString() != Field("jsonConflictPointer"))
            throw new InvalidDataException("Expected a single JSON conflict for the entire plugins array.");
        var oursJson = Encoding.UTF8.GetBytes(Field("expectedConflictJson"));
        var theirsJson = Encoding.UTF8.GetBytes(Field("expectedSourceConflictJson"));
        session = store.Resolve(session, new(session.Plan.Revision, preferences.Id, preferences.InputSignature, MergeResolutionChoice.Ours));
        var oursPreviewSha = await CheckCandidateAsync(preferences, oursJson);
        session = store.Resolve(session, new(session.Plan.Revision, preferences.Id, preferences.InputSignature, MergeResolutionChoice.Theirs));
        var theirsPreviewSha = await CheckCandidateAsync(preferences, theirsJson);
        session = store.Resolve(session, new(session.Plan.Revision, preferences.Id, preferences.InputSignature, MergeResolutionChoice.Ours));
        foreach (var (choice, expectedFile) in new[] { (MergeResolutionChoice.Ours, "expectedOursFile"), (MergeResolutionChoice.Theirs, "expectedTheirsFile") })
        {
            session = store.Resolve(session, new(session.Plan.Revision, conflict.Id, conflict.InputSignature, choice));
            await CheckCandidateAsync(conflict, await File.ReadAllBytesAsync(Field(expectedFile), token));
        }
        var manualBytes = await File.ReadAllBytesAsync(Field("manualFile"), token);
        var firstImport = Path.Combine(root, "semantics-manual-first.txt");
        var firstBytes = Encoding.UTF8.GetBytes("First import\r\n");
        await File.WriteAllBytesAsync(firstImport, firstBytes, token);
        session = await service.ImportManualAsync(session, conflict, firstImport, token);
        await CheckCandidateAsync(conflict, firstBytes);
        session = await service.ImportManualAsync(session, conflict, Field("manualFile"), token);
        session = store.Load(session.Id);
        await CheckCandidateAsync(conflict, manualBytes);
        if (await CheckCandidateAsync(preferences, oursJson) != oursPreviewSha)
            throw new InvalidDataException("The resumed JSON choice produced a different candidate.");
        var review = await NativeHistoryApplicationService.PrepareMergeReviewAsync(config, session, _ => { }, token);
        var applied = await NativeHistoryApplicationService.ApplyMergeAsync(config, session, token, review);
        var expectedJson = Encoding.UTF8.GetBytes(Field("expectedJson"));
        async Task<string> CheckTreeAsync(string directory)
        {
            if (!(await File.ReadAllBytesAsync(Path.Combine(directory, path), token)).SequenceEqual(manualBytes)
                || !(await File.ReadAllBytesAsync(Path.Combine(directory, "settings.json"), token)).SequenceEqual(expectedJson))
                throw new InvalidDataException("Applied content differs from the candidate or reformatted unchanged JSON.");
            var bytes = await File.ReadAllBytesAsync(Path.Combine(directory, preferencesPath), token);
            var sha = Convert.ToHexString(SHA256.HashData(bytes));
            if (!bytes.SequenceEqual(oursJson) || sha != oursPreviewSha)
                throw new InvalidDataException("The plugins array choice or an independent JSON field changed after preview.");
            return sha;
        }
        if (!applied.Succeeded) throw new InvalidDataException(applied.Diagnostic);
        var appliedJsonSha = await CheckTreeAsync(target);
        var version = (await history.WorkspaceStore.LoadAsync(token)).Value!.GetSourceState(source).BaseVersionId!.Value;
        await using var restored = await NativeHistoryApplicationService.PrepareHistoricalInputAsync(config, source.Value, version, null, false, token);
        var restoredJsonSha = await CheckTreeAsync(restored.DirectoryPath);
        await File.WriteAllTextAsync(Path.Combine(root, "textrewind-semantics-result.json"), JsonSerializer.Serialize(new
        {
            success = true, sourceId = source.ToString(), resultVersion = version.ToString(), manualSha256 = Convert.ToHexString(SHA256.HashData(manualBytes)),
            parentsCompared = mergeVersion.ParentVersionIds.Length, workspaceUnchangedDuringComparison = true,
            jsonConflict = new { path = preferencesPath, pointer = Field("jsonConflictPointer"),
                oursPreviewSha256 = oursPreviewSha, theirsPreviewSha256 = theirsPreviewSha,
                appliedSha256 = appliedJsonSha, restoredSha256 = restoredJsonSha }
        }), token);
    }
}
#endif
