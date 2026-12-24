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
        await VerifyStandaloneToolsAsync(root, token);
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
            var sparse = await folder.CompareAsync("sparse.txt", provider.Key, token)
                ?? throw new InvalidDataException("Missing sparse comparison.");
            var layout = await folder.LayoutAsync("sparse.txt", sparse, token);
            if (!layout.CanExpand || layout.Expanded.Rows.Count != 6000 ||
                !layout.Compact.Changes.Select(i => layout.Compact.Rows[i].Line!.LeftNumber).SequenceEqual(new int?[] { 200, 3000, 5900 }))
                throw new InvalidDataException("Sparse changes or verified context disappeared from the comparison.");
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
        MergeConflict[] Units(string file) => store.FileUnitsFor(session, conflicts.First(c => c.SemanticSubject?.Presentation?.OutputPath == file), token)
            .Select(unit => unit.Conflict).ToArray();
        void Choose(MergeConflict unit, MergeResolutionChoice choice)
            => session = store.Resolve(session, new(session.Plan.Revision, unit.Id, unit.InputSignature, choice));
        async Task CheckIncompleteAsync(MergeConflict unit)
        {
            var pending = await SemanticFilePreview.ReadAsync(config, session, unit, token);
            if (pending.Candidate is not null || session.State == MergeSessionState.Ready)
                throw new InvalidDataException("An incomplete group offered a candidate or a ready session.");
            using var output = new MemoryStream();
            try { await SemanticFilePreview.ExportCandidateAsync(config, session, unit, output, token); }
            catch (InvalidOperationException) when (output.Length == 0) { return; }
            throw new InvalidDataException("Export succeeded for an incomplete group.");
        }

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
        var text = Units(path);
        var preferencesPath = Field("jsonConflictPath");
        var jsonUnits = Units(preferencesPath);
        var formatUnits = Units(Field("formatPath")).ToDictionary(c => c.SemanticSubject!.Presentation!.Data.GetProperty("unitKind").GetString()!);
        var fallback = Units(Field("fallbackPath")).Single();
        if (text.Length != 2 || jsonUnits.Length != 2 || formatUnits.Count != 4 || !conflicts.Any(c => c.IsTextUnit))
            throw new InvalidDataException("Expected independent text, JSON and formatting decisions.");
        var filePage = store.QueryFileReview(session, path, "Unresolved", 0, 100);
        if (filePage.Matching != 1 || filePage.Rows.Single().File is not { Required: 2, Decided: 0 })
            throw new InvalidDataException("The file list split or omitted decisions from a single file.");
        await CheckIncompleteAsync(text[0]);
        var mixed = await File.ReadAllBytesAsync(Field("expectedMixedFile"), token);
        Choose(text[0], MergeResolutionChoice.Ours);
        await CheckIncompleteAsync(text[0]);
        Choose(text[1], MergeResolutionChoice.Theirs);
        var mixedSha = await CheckCandidateAsync(text[0], mixed);
        var grouped = store.QueryFileReview(session, path, "Resolved", 0, 1);
        if (grouped.Rows.Single().File is not { Required: 2, Decided: 2, Manual: false })
            throw new InvalidDataException("Resolved file progress lost an individual choice.");
        session = store.SetResolutions(session, text.ToDictionary(c => c.Id, c => (MergeResolution?)new MergeResolution(session.Plan.Revision,c.Id,c.InputSignature,MergeResolutionChoice.Ours)));
        await CheckCandidateAsync(text[0], await File.ReadAllBytesAsync(Field("expectedOursFile"), token));
        Choose(text[1], MergeResolutionChoice.Theirs);
        var manualBytes = await File.ReadAllBytesAsync(Field("manualFile"), token);
        session = await service.ImportManualAsync(session,text[0],Field("manualFile"),token);
        session = store.Load(session.Id);
        await CheckCandidateAsync(text[1],manualBytes);
        if (store.QueryFileReview(session,path,"Resolved",0,1).Rows.Single().File is not { Manual: true }
            || store.ReviewDecisions(session).OtherDecisions != 1)
            throw new InvalidDataException("A single imported file must count as one decision.");
        session = store.ClearGroupFile(session,text[0]);
        if (await CheckCandidateAsync(text[0],mixed) != mixedSha) throw new InvalidDataException("Removing the import did not restore the mixed decisions.");
        session = store.SetResolutions(session, new System.Collections.Generic.Dictionary<string,MergeResolution?> { [text[1].Id] = null });
        await CheckIncompleteAsync(text[0]);
        Choose(text[1], MergeResolutionChoice.Theirs);
        string? Pointer(MergeConflict c) => c.SemanticSubject!.Presentation!.Data.GetProperty("conflicts")[0].GetProperty("pointer").GetString();
        Choose(jsonUnits.Single(c => Pointer(c) == Field("jsonConflictPointer")),MergeResolutionChoice.Ours);
        Choose(jsonUnits.Single(c => Pointer(c) == Field("secondJsonPointer")),MergeResolutionChoice.Theirs);
        var mixedJson = Encoding.UTF8.GetBytes(Field("expectedConflictJson"));
        var jsonSha = await CheckCandidateAsync(jsonUnits[0],mixedJson);
        Choose(formatUnits["line"], MergeResolutionChoice.Theirs);
        Choose(formatUnits["encoding"], MergeResolutionChoice.Ours);
        Choose(formatUnits["lineEndings"], MergeResolutionChoice.Base);
        Choose(formatUnits["finalNewline"], MergeResolutionChoice.Ours);
        var formatBytes = await File.ReadAllBytesAsync(Field("expectedFormatFile"),token);
        var formatSha = await CheckCandidateAsync(formatUnits["line"],formatBytes);
        Choose(fallback, MergeResolutionChoice.Base);
        await CheckCandidateAsync(fallback,"name: base\n"u8.ToArray());
        session = await service.ImportManualAsync(session,fallback,Field("manualConfigFile"),token);
        var fallbackBytes = await File.ReadAllBytesAsync(Field("manualConfigFile"),token);
        var fallbackSha = await CheckCandidateAsync(fallback,fallbackBytes);
        session = store.Load(session.Id);
        if (session.State != MergeSessionState.Ready) throw new InvalidDataException("All decisions were saved but the session is incomplete.");
        var review = await NativeHistoryApplicationService.PrepareMergeReviewAsync(config, session, _ => { }, token);
        var applied = await NativeHistoryApplicationService.ApplyMergeAsync(config, session, token, review);
        var expectedJson = Encoding.UTF8.GetBytes(Field("expectedJson"));
        async Task<string> CheckTreeAsync(string directory)
        {
            if (!(await File.ReadAllBytesAsync(Path.Combine(directory, path), token)).SequenceEqual(mixed)
                || await File.ReadAllTextAsync(Path.Combine(directory, "sparse.txt"), token) != SparseText(200, 3000, 5900)
                || !(await File.ReadAllBytesAsync(Path.Combine(directory, "settings.json"), token)).SequenceEqual(expectedJson)
                || !(await File.ReadAllBytesAsync(Path.Combine(directory,Field("formatPath")),token)).SequenceEqual(formatBytes)
                || !(await File.ReadAllBytesAsync(Path.Combine(directory,Field("fallbackPath")),token)).SequenceEqual(fallbackBytes))
                throw new InvalidDataException("Committed content differs from a verified file candidate.");
            var bytes = await File.ReadAllBytesAsync(Path.Combine(directory,preferencesPath),token);
            var sha = Convert.ToHexString(SHA256.HashData(bytes));
            if (!bytes.SequenceEqual(mixedJson) || sha != jsonSha)
                throw new InvalidDataException("The final JSON file differs from the mixed field candidate.");
            return sha;
        }
        if (!applied.Succeeded) throw new InvalidDataException(applied.Diagnostic);
        var appliedJsonSha = await CheckTreeAsync(target);
        var version = (await history.WorkspaceStore.LoadAsync(token)).Value!.GetSourceState(source).BaseVersionId!.Value;
        await using var restored = await NativeHistoryApplicationService.PrepareHistoricalInputAsync(config, source.Value, version, null, false, token);
        var restoredJsonSha = await CheckTreeAsync(restored.DirectoryPath);
        await File.WriteAllTextAsync(Path.Combine(root, "textrewind-semantics-result.json"), JsonSerializer.Serialize(new
        {
            success = true, sourceId = source.ToString(), resultVersion = version.ToString(), mixedTextSha256 = mixedSha,
            parentsCompared = mergeVersion.ParentVersionIds.Length, workspaceUnchangedDuringComparison = true,
            jsonConflict = new { path = preferencesPath, pointers = jsonUnits.Select(Pointer), candidateSha256 = jsonSha,
                appliedSha256 = appliedJsonSha, restoredSha256 = restoredJsonSha },
            formatSha256 = formatSha, manualFallbackSha256 = fallbackSha
        }), token);
    }
}
#endif
