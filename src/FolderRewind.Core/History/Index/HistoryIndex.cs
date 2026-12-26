using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Services;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace FolderRewind.History.Index;

public enum ReplicaAvailabilityObservation
{
    Unknown = 0,
    Available = 1,
    Missing = 2,
    Inaccessible = 3
}

public enum ReplicaIntegrityObservation
{
    Unknown = 0,
    Verified = 1,
    Corrupt = 2
}

public sealed record HistoryReplicaObservation(
    string ReplicaKey,
    ReplicaAvailabilityObservation Availability,
    ReplicaIntegrityObservation Integrity,
    DateTimeOffset ObservedAtUtc,
    string Evidence);

public sealed class HistoryIndex : IDisposable
{
    public const int CurrentSchemaVersion = 5;
    private const string BranchParentIndex = "CREATE INDEX IX_BranchUpdateParents_Parent ON BranchUpdateParents(ParentUpdateId, UpdateId)";
    private const string ObjectsSchema = "CREATE TABLE Objects(Kind TEXT NOT NULL, ObjectId TEXT NOT NULL, SchemaVersion INTEGER NOT NULL, PayloadHash TEXT NOT NULL, PRIMARY KEY(Kind, ObjectId))";
    private const string LegacyObjectsSchema = "CREATE TABLE Objects(Kind TEXT NOT NULL, ObjectId TEXT NOT NULL, SchemaVersion INTEGER NOT NULL, PayloadHash TEXT NOT NULL, PackId TEXT NOT NULL, IsSupported INTEGER NOT NULL, PayloadJson TEXT NOT NULL, PRIMARY KEY(Kind, ObjectId))";
    private const string LegacyRelationsSchema = """
        CREATE TABLE VersionParents(VersionId TEXT NOT NULL, ParentVersionId TEXT NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(VersionId, Ordinal));
        CREATE TABLE CheckpointParents(CheckpointId TEXT NOT NULL, ParentCheckpointId TEXT NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(CheckpointId, Ordinal));
        CREATE TABLE CheckpointSources(CheckpointId TEXT NOT NULL, SourceId TEXT NOT NULL, VersionId TEXT NULL, Disposition INTEGER NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(CheckpointId, SourceId));
        CREATE TABLE AnnotationParents(UpdateId TEXT NOT NULL, ParentUpdateId TEXT NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(UpdateId, Ordinal));
        CREATE TABLE ReplicaLifecycleParents(UpdateId TEXT NOT NULL, ParentUpdateId TEXT NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(UpdateId, Ordinal));
        CREATE TABLE MaterializationPolicyParents(UpdateId TEXT NOT NULL, ParentUpdateId TEXT NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(UpdateId, Ordinal));
        """;
    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web);
    private const string Schema = $"""
        PRAGMA foreign_keys = OFF;
        CREATE TABLE IndexedPacks(PackId TEXT PRIMARY KEY, PayloadSha256 TEXT NOT NULL, FileLength INTEGER NOT NULL DEFAULT 0, LastWriteUtcTicks INTEGER NOT NULL DEFAULT 0);
        {ObjectsSchema};
        CREATE TABLE Versions(VersionId TEXT PRIMARY KEY, ConfigId TEXT NOT NULL, SourceId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, CaptureScope INTEGER NOT NULL, Outcome INTEGER NOT NULL, CreationKind INTEGER NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE Representations(RepresentationId TEXT PRIMARY KEY, VersionId TEXT NOT NULL, Kind INTEGER NOT NULL, Format TEXT NOT NULL, Fidelity INTEGER NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE RepresentationDependencies(RepresentationId TEXT NOT NULL, DependencyRepresentationId TEXT NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(RepresentationId, Ordinal));
        CREATE TABLE Checkpoints(CheckpointId TEXT PRIMARY KEY, ConfigId TEXT NOT NULL, SourceId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, CreatedByRunId TEXT NULL, CreationKind INTEGER NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE Runs(RunId TEXT PRIMARY KEY, ConfigId TEXT NOT NULL, StartedAtUtc TEXT NOT NULL, CompletedAtUtc TEXT NOT NULL, Outcome INTEGER NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE BranchUpdates(UpdateId TEXT PRIMARY KEY, BranchId TEXT NOT NULL, SourceId TEXT NOT NULL, Name TEXT NOT NULL, TargetCheckpointId TEXT NULL, IsDeleted INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, Reason INTEGER NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE BranchUpdateParents(UpdateId TEXT NOT NULL, ParentUpdateId TEXT NOT NULL, Ordinal INTEGER NOT NULL, PRIMARY KEY(UpdateId, Ordinal));
        CREATE TABLE BranchTips(BranchId TEXT NOT NULL, UpdateId TEXT NOT NULL, PRIMARY KEY(BranchId, UpdateId));
        CREATE TABLE Annotations(UpdateId TEXT PRIMARY KEY, TargetKind INTEGER NOT NULL, TargetId TEXT NOT NULL, AnnotationKind INTEGER NOT NULL, Value TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE SharedReplicas(ReplicaId TEXT PRIMARY KEY, RepresentationId TEXT NOT NULL, ProviderKind INTEGER NOT NULL, ObjectKey TEXT NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE ReplicaLifecycle(UpdateId TEXT PRIMARY KEY, ReplicaId TEXT NOT NULL, State INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE MaterializationPolicies(UpdateId TEXT PRIMARY KEY, VersionId TEXT NOT NULL, State INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE MigrationRecords(RecordId TEXT PRIMARY KEY, PayloadJson TEXT NOT NULL);
        CREATE TABLE SafetySnapshots(SnapshotId TEXT PRIMARY KEY, CreatedAtUtc TEXT NOT NULL, Reason INTEGER NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE SafetySnapshotReleases(ReleaseId TEXT PRIMARY KEY, SnapshotId TEXT NOT NULL, ReleasedAtUtc TEXT NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE VersionMetadataSnapshots(MetadataSnapshotId TEXT PRIMARY KEY, VersionId TEXT NOT NULL, ProducerPluginId TEXT NOT NULL, SchemaId TEXT NOT NULL, SchemaVersion INTEGER NOT NULL, CapturedAtUtc TEXT NOT NULL, PayloadJson TEXT NOT NULL);
        CREATE TABLE ReplicaObservations(ReplicaKey TEXT PRIMARY KEY, Availability INTEGER NOT NULL, Integrity INTEGER NOT NULL, ObservedAtUtc TEXT NOT NULL, Evidence TEXT NOT NULL);
        CREATE INDEX IX_Versions_Source ON Versions(SourceId, CreatedAtUtc);
        CREATE INDEX IX_Representations_Version ON Representations(VersionId);
        CREATE INDEX IX_VersionMetadataSnapshots_Version ON VersionMetadataSnapshots(VersionId, ProducerPluginId, SchemaId, SchemaVersion);
        CREATE INDEX IX_Checkpoints_Created ON Checkpoints(CreatedAtUtc);
        CREATE INDEX IX_Checkpoints_Source ON Checkpoints(SourceId, CreatedAtUtc);
        CREATE INDEX IX_BranchUpdates_Source ON BranchUpdates(SourceId, Name);
        CREATE INDEX IX_BranchUpdates_Branch ON BranchUpdates(BranchId, CreatedAtUtc);
        CREATE INDEX IX_BranchUpdateParents_Parent ON BranchUpdateParents(ParentUpdateId, UpdateId);
        """;

    private readonly string _indexPath;
    private readonly HistoryPackCodec _codec;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _factsRevision;
    private bool _disposed;

    public HistoryIndex(string indexPath, HistoryPackCodec? codec = null)
    {
        _indexPath = Path.GetFullPath(indexPath ?? throw new ArgumentNullException(nameof(indexPath)));
        _codec = codec ?? new HistoryPackCodec();
    }

    public string IndexPath => _indexPath;
    internal long FactsRevision => Interlocked.Read(ref _factsRevision);

    // Only verified schema-3/4 layouts are upgraded in place. Keep device observations;
    // immutable facts can be rebuilt, but those observations cannot be recovered from packs.
    internal async Task<bool> EnsureCurrentSchemaAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version == CurrentSchemaVersion) return true;
            if (version is not (3 or 4)) return false;
            token.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction();
            command.Transaction = transaction;
            version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version == CurrentSchemaVersion) return true;
            if (version is not (3 or 4)) return false;

            command.CommandText = "SELECT name,sql FROM sqlite_master WHERE sql IS NOT NULL";
            var definitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var reader = command.ExecuteReader())
                while (reader.Read()) definitions.Add(reader.GetString(0), NormalizeSql(reader.GetString(1)));
            var expected = Schema.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Concat(LegacyRelationsSchema.Split(';', StringSplitOptions.RemoveEmptyEntries));
            foreach (var statement in expected)
            {
                var sql = NormalizeSql(statement);
                if (!sql.StartsWith("CREATE ", StringComparison.Ordinal)
                    || version == 3 && sql == NormalizeSql(BranchParentIndex)) continue;
                if (sql.StartsWith("CREATE TABLE Objects(", StringComparison.Ordinal)) sql = NormalizeSql(LegacyObjectsSchema);
                var name = sql.Split(' ')[2].Split('(')[0];
                if (!definitions.TryGetValue(name, out var actual) || actual != sql) return false;
            }
            command.CommandText = "PRAGMA integrity_check";
            if (!StringComparer.Ordinal.Equals(Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture), "ok")) return false;
            foreach (var statement in LegacyRelationsSchema.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                token.ThrowIfCancellationRequested();
                command.CommandText = "DROP TABLE " + NormalizeSql(statement).Split(' ')[2].Split('(')[0];
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            command.CommandText = $"""
                ALTER TABLE Objects RENAME TO LegacyObjects;
                {ObjectsSchema};
                INSERT INTO Objects(Kind,ObjectId,SchemaVersion,PayloadHash)
                    SELECT Kind,ObjectId,SchemaVersion,PayloadHash FROM LegacyObjects;
                DROP TABLE LegacyObjects;
                """;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            if (version == 3)
            {
                command.CommandText = BranchParentIndex;
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            command.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion}";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        finally { _gate.Release(); }

        static string NormalizeSql(string sql)
            => string.Join(' ', sql.Trim().TrimEnd(';').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task RebuildAsync(
        IReadOnlyList<HistoryPackReadResult> packs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packs);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporaryPath = string.Empty;
        try
        {
            var directory = Path.GetDirectoryName(_indexPath)
                ?? throw new InvalidOperationException("History index has no parent directory.");
            Directory.CreateDirectory(directory);
            // SQLite also appends journal suffixes. Keep the owned temporary name short
            // so rebuilding does not reject a directory where the final database fits.
            temporaryPath = ReserveTemporaryDatabasePath(directory);
            BuildDatabase(temporaryPath, packs, cancellationToken);

            InstallRebuiltDatabase(temporaryPath, _indexPath);
            Interlocked.Increment(ref _factsRevision);
        }
        finally
        {
            try
            {
                if (!string.IsNullOrEmpty(temporaryPath) && File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch
            {
            }

            _gate.Release();
        }
    }

    private static string ReserveTemporaryDatabasePath(string directory)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var candidate = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                using var reserved = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate)) { }
        }
        throw new IOException("Unable to reserve a temporary History index.");
    }

    internal async Task<bool> MatchesFilesAsync(IReadOnlyList<HistoryPackFile> files, CancellationToken token,
        IReadOnlyList<HistoryPackReadResult>? verified = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT PackId, FileLength, LastWriteUtcTicks, PayloadSha256 FROM IndexedPacks";
            using var reader = command.ExecuteReader();
            var indexed = new Dictionary<PackId, (long Length, long Ticks, string Hash)>();
            while (reader.Read()) indexed.Add(PackId.Parse(reader.GetString(0)), (reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3)));
            return indexed.Count == files.Count && files.All(file => indexed.TryGetValue(file.PackId, out var row)
                && row.Length == file.Length && row.Ticks == file.LastWriteUtcTicks)
                && (verified is null || verified.Count == indexed.Count && verified.All(pack => indexed.TryGetValue(pack.Pack.PackId, out var row)
                    && row.Hash == HistoryPackCodec.ComputeSha256(pack.OriginalBytes)));
        }
        finally { _gate.Release(); }
    }

    internal async Task RecordFilesAsync(IReadOnlyList<HistoryPackFile> files, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var transaction = connection.BeginTransaction();
            foreach (var file in files)
                Execute(connection, transaction, "UPDATE IndexedPacks SET FileLength=$length,LastWriteUtcTicks=$ticks WHERE PackId=$id",
                    ("$length", file.Length), ("$ticks", file.LastWriteUtcTicks), ("$id", file.PackId.ToString()));
            transaction.Commit();
            HistoryOperationDiagnostics.Current?.Count("history-index-inventory-updates", files.Count);
        }
        finally { _gate.Release(); }
    }

    public async Task ApplyPacksAsync(IReadOnlyList<HistoryPackReadResult> packs, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var transaction = connection.BeginTransaction();
            var branches = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pack in packs)
            {
                token.ThrowIfCancellationRequested();
                var hash = HistoryPackCodec.ComputeSha256(pack.OriginalBytes);
                using var find = connection.CreateCommand();
                find.Transaction = transaction;
                find.CommandText = "SELECT PayloadSha256 FROM IndexedPacks WHERE PackId=$id";
                find.Parameters.AddWithValue("$id", pack.Pack.PackId.ToString());
                if (find.ExecuteScalar() is string previous)
                {
                    if (previous != hash) throw new HistoryIntegrityConflictException("Indexed PackId has different bytes.");
                    continue;
                }
                Execute(connection, transaction, "INSERT INTO IndexedPacks(PackId,PayloadSha256) VALUES($id,$hash)",
                    ("$id", pack.Pack.PackId.ToString()), ("$hash", hash));
                foreach (var item in pack.Pack.Objects)
                {
                    using var existing = connection.CreateCommand();
                    existing.Transaction = transaction;
                    existing.CommandText = "SELECT PayloadHash,SchemaVersion FROM Objects WHERE Kind=$kind AND ObjectId=$id";
                    existing.Parameters.AddWithValue("$kind", item.Kind); existing.Parameters.AddWithValue("$id", item.Id);
                    using (var reader = existing.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            if (reader.GetString(0) != item.PayloadHash || reader.GetInt32(1) != item.SchemaVersion)
                                throw new HistoryIntegrityConflictException("Indexed object has conflicting content.");
                            continue;
                        }
                    }
                    Execute(connection, transaction,
                        "INSERT INTO Objects(Kind,ObjectId,SchemaVersion,PayloadHash) VALUES($kind,$id,$schema,$hash)",
                        ("$kind", item.Kind), ("$id", item.Id), ("$schema", item.SchemaVersion), ("$hash", item.PayloadHash));
                    if (!HistoryObjectKinds.IsKnown(item.Kind) || item.SchemaVersion != 1) continue;
                    var payload = Encoding.UTF8.GetString(item.CanonicalPayload);
                    var value = _codec.DeserializeKnown(item);
                    IndexKnownObject(connection, transaction, value, payload);
                    if (value is BranchUpdate branch) branches.Add(branch.BranchId.ToString());
                }
            }
            foreach (var branch in branches)
            {
                Execute(connection, transaction, "DELETE FROM BranchTips WHERE BranchId=$branch", ("$branch", branch));
                Execute(connection, transaction, """
                    INSERT INTO BranchTips SELECT u.BranchId,u.UpdateId FROM BranchUpdates u
                    WHERE u.BranchId=$branch AND NOT EXISTS(SELECT 1 FROM BranchUpdateParents p
                    JOIN BranchUpdates child ON child.UpdateId=p.UpdateId
                    WHERE p.ParentUpdateId=u.UpdateId AND child.BranchId=u.BranchId)
                    """, ("$branch", branch));
            }
            transaction.Commit();
            Interlocked.Increment(ref _factsRevision);
        }
        finally { _gate.Release(); }
    }

    internal static void InstallRebuiltDatabase(
        string temporaryPath,
        string indexPath,
        Action<string, string>? replaceExisting = null)
    {
        if (!File.Exists(indexPath))
        {
            File.Move(temporaryPath, indexPath);
            return;
        }

        try
        {
            if (replaceExisting is not null) replaceExisting(temporaryPath, indexPath);
            else File.Replace(temporaryPath, indexPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070497))
        {
            // ERROR_UNABLE_TO_REMOVE_REPLACED leaves both filenames intact. The
            // completed database is in the same directory; overwrite by rename
            // without first deleting the old index. Other I/O failures propagate.
            File.Move(temporaryPath, indexPath, overwrite: true);
        }
    }

    public async Task<IReadOnlyList<BranchUpdateId>> GetBranchTipsAsync(
        BranchId branchId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT UpdateId FROM BranchTips WHERE BranchId = $branchId ORDER BY UpdateId";
            command.Parameters.AddWithValue("$branchId", branchId.ToString());
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var result = new List<BranchUpdateId>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(BranchUpdateId.Parse(reader.GetString(0)));
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> GetObjectCountAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Objects";
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal Task<IReadOnlyList<T>> ReadSourceFactsAsync<T>(SourceId source, CancellationToken token) where T : class
    {
        const string versions = "SELECT VersionId FROM Versions WHERE SourceId=$source";
        const string representations = "WITH RECURSIVE selected(Id) AS (SELECT RepresentationId FROM Representations WHERE VersionId IN (" + versions + ") UNION SELECT d.DependencyRepresentationId FROM RepresentationDependencies d JOIN selected s ON d.RepresentationId=s.Id) SELECT Id FROM selected";
        var sql = typeof(T) == typeof(SourceVersion) ? "SELECT PayloadJson FROM Versions WHERE SourceId=$source"
            : typeof(T) == typeof(SourceCheckpoint) ? "SELECT PayloadJson FROM Checkpoints WHERE SourceId=$source"
            : typeof(T) == typeof(BranchUpdate) ? "SELECT PayloadJson FROM BranchUpdates WHERE SourceId=$source"
            : typeof(T) == typeof(VersionRepresentation) ? "SELECT PayloadJson FROM Representations WHERE RepresentationId IN (" + representations + ")"
            : typeof(T) == typeof(MaterializationPolicyUpdate) ? "SELECT PayloadJson FROM MaterializationPolicies WHERE VersionId IN (" + versions + ")"
            : typeof(T) == typeof(StorageReplica) ? "SELECT PayloadJson FROM SharedReplicas WHERE RepresentationId IN (" + representations + ")"
            : typeof(T) == typeof(ReplicaLifecycleUpdate) ? "SELECT PayloadJson FROM ReplicaLifecycle WHERE ReplicaId IN (SELECT ReplicaId FROM SharedReplicas WHERE RepresentationId IN (" + representations + "))"
            : typeof(T) == typeof(HistoryAnnotationUpdate) ? "SELECT PayloadJson FROM Annotations WHERE TargetId IN (" + versions + " UNION SELECT CheckpointId FROM Checkpoints WHERE SourceId=$source)"
            : throw new ArgumentException("Unsupported source fact type.");
        return ReadPayloadsAsync<T>(sql, [("$source", source.ToString())], token);
    }

    public Task<IReadOnlyList<SourceVersion>> GetVersionsForSourceAsync(
        SourceId sourceId,
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<SourceVersion>(
            "SELECT PayloadJson FROM Versions WHERE SourceId = $source ORDER BY CreatedAtUtc DESC, VersionId DESC",
            [("$source", sourceId.ToString())],
            cancellationToken);

    public Task<IReadOnlyList<SourceVersion>> GetAllVersionsAsync(
        CancellationToken cancellationToken = default)
    {
        HistoryOperationDiagnostics.Current?.Count("history-all-versions-queries");
        return ReadPayloadsAsync<SourceVersion>(
            "SELECT PayloadJson FROM Versions ORDER BY CreatedAtUtc DESC, VersionId DESC",
            [],
            cancellationToken);
    }

    public async Task<SourceVersion?> GetVersionAsync(
        VersionId versionId,
        CancellationToken cancellationToken = default)
        => (await ReadPayloadsAsync<SourceVersion>(
            "SELECT PayloadJson FROM Versions WHERE VersionId = $id",
            [("$id", versionId.ToString())],
            cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    public async Task<SourceCheckpoint?> GetCheckpointAsync(
        CheckpointId checkpointId,
        CancellationToken cancellationToken = default)
        => (await ReadPayloadsAsync<SourceCheckpoint>(
            "SELECT PayloadJson FROM Checkpoints WHERE CheckpointId = $id",
            [("$id", checkpointId.ToString())],
            cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    public Task<IReadOnlyList<SourceCheckpoint>> GetAllCheckpointsAsync(
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<SourceCheckpoint>(
            "SELECT PayloadJson FROM Checkpoints ORDER BY CreatedAtUtc DESC, CheckpointId DESC",
            [],
            cancellationToken);

    public Task<IReadOnlyList<BranchUpdate>> GetBranchTipsWithFactsAsync(
        BranchId branchId,
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<BranchUpdate>(
            """
            SELECT updateRow.PayloadJson
            FROM BranchTips tip
            JOIN BranchUpdates updateRow ON updateRow.UpdateId = tip.UpdateId
            WHERE tip.BranchId = $branchId
            ORDER BY updateRow.CreatedAtUtc DESC, updateRow.UpdateId DESC
            """,
            [("$branchId", branchId.ToString())],
            cancellationToken);

    public Task<IReadOnlyList<BranchUpdate>> GetAllBranchUpdatesAsync(
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<BranchUpdate>(
            "SELECT PayloadJson FROM BranchUpdates ORDER BY CreatedAtUtc, UpdateId",
            [],
            cancellationToken);

    public async Task<BranchUpdate?> GetBranchUpdateAsync(
        BranchUpdateId updateId,
        CancellationToken cancellationToken = default)
        => (await ReadPayloadsAsync<BranchUpdate>(
            "SELECT PayloadJson FROM BranchUpdates WHERE UpdateId = $id",
            [("$id", updateId.ToString())],
            cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    public Task<IReadOnlyList<BackupRun>> GetRunsAsync(
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<BackupRun>(
            "SELECT PayloadJson FROM Runs ORDER BY CompletedAtUtc DESC, RunId DESC",
            [],
            cancellationToken);

    public async Task<BackupRun?> GetLatestRunAsync(CancellationToken cancellationToken = default)
        => (await ReadPayloadsAsync<BackupRun>(
            "SELECT PayloadJson FROM Runs ORDER BY CompletedAtUtc DESC, RunId DESC LIMIT 1", [],
            cancellationToken).ConfigureAwait(false)).FirstOrDefault();

    public async Task<BackupRun?> GetRunAsync(
        RunId runId,
        CancellationToken cancellationToken = default)
        => (await ReadPayloadsAsync<BackupRun>(
            "SELECT PayloadJson FROM Runs WHERE RunId = $id",
            [("$id", runId.ToString())],
            cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    public Task<IReadOnlyList<VersionRepresentation>> GetRepresentationsAsync(
        VersionId versionId,
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<VersionRepresentation>(
            "SELECT PayloadJson FROM Representations WHERE VersionId = $version ORDER BY RepresentationId",
            [("$version", versionId.ToString())],
            cancellationToken);

    public async Task<VersionRepresentation?> GetRepresentationAsync(
        RepresentationId representationId,
        CancellationToken cancellationToken = default)
        => (await ReadPayloadsAsync<VersionRepresentation>(
            "SELECT PayloadJson FROM Representations WHERE RepresentationId = $id",
            [("$id", representationId.ToString())],
            cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    public Task<IReadOnlyList<VersionRepresentation>> GetAllRepresentationsAsync(
        CancellationToken cancellationToken = default)
    {
        HistoryOperationDiagnostics.Current?.Count("history-all-representations-queries");
        return ReadPayloadsAsync<VersionRepresentation>(
            "SELECT PayloadJson FROM Representations ORDER BY RepresentationId",
            [],
            cancellationToken);
    }

    public async Task<IReadOnlyList<MaterializationPolicyUpdate>> GetMaterializationPolicyTipsAsync(
        VersionId versionId,
        CancellationToken cancellationToken = default)
    {
        var updates = await ReadPayloadsAsync<MaterializationPolicyUpdate>(
            "SELECT PayloadJson FROM MaterializationPolicies WHERE VersionId = $version ORDER BY CreatedAtUtc, UpdateId",
            [("$version", versionId.ToString())],
            cancellationToken).ConfigureAwait(false);
        var parentIds = updates.SelectMany(update => update.ParentUpdateIds).ToHashSet();
        return updates.Where(update => !parentIds.Contains(update.UpdateId)).ToImmutableArray();
    }

    public Task<IReadOnlyList<MaterializationPolicyUpdate>> GetAllMaterializationPolicyUpdatesAsync(CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<MaterializationPolicyUpdate>("SELECT PayloadJson FROM MaterializationPolicies ORDER BY VersionId, CreatedAtUtc, UpdateId", [], cancellationToken);

    public Task<IReadOnlyList<StorageReplica>> GetAllStorageReplicasAsync(CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<StorageReplica>("SELECT PayloadJson FROM SharedReplicas ORDER BY RepresentationId, ReplicaId", [], cancellationToken);

    public Task<IReadOnlyList<ReplicaLifecycleUpdate>> GetAllReplicaLifecycleUpdatesAsync(CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<ReplicaLifecycleUpdate>("SELECT PayloadJson FROM ReplicaLifecycle ORDER BY ReplicaId, CreatedAtUtc, UpdateId", [], cancellationToken);

    public Task<IReadOnlyList<HistoryAnnotationUpdate>> GetAnnotationUpdatesAsync(
        HistoryAnnotationTarget target,
        HistoryAnnotationKind? kind = null,
        CancellationToken cancellationToken = default)
        => kind is { } annotationKind
            ? ReadPayloadsAsync<HistoryAnnotationUpdate>(
                "SELECT PayloadJson FROM Annotations WHERE TargetKind = $targetKind AND TargetId = $targetId AND AnnotationKind = $kind ORDER BY CreatedAtUtc, UpdateId",
                [
                    ("$targetKind", (int)target.Kind),
                    ("$targetId", target.TargetId.ToString("N")),
                    ("$kind", (int)annotationKind)
                ],
                cancellationToken)
            : ReadPayloadsAsync<HistoryAnnotationUpdate>(
                "SELECT PayloadJson FROM Annotations WHERE TargetKind = $targetKind AND TargetId = $targetId ORDER BY AnnotationKind, CreatedAtUtc, UpdateId",
                [
                    ("$targetKind", (int)target.Kind),
                    ("$targetId", target.TargetId.ToString("N"))
                ],
                cancellationToken);

    public Task<IReadOnlyList<HistoryAnnotationUpdate>> GetAllAnnotationUpdatesAsync(
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<HistoryAnnotationUpdate>(
            "SELECT PayloadJson FROM Annotations ORDER BY TargetKind, TargetId, AnnotationKind, CreatedAtUtc, UpdateId",
            [],
            cancellationToken);

    public Task<IReadOnlyList<LegacyMigrationRecord>> GetMigrationRecordsAsync(
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<LegacyMigrationRecord>(
            "SELECT PayloadJson FROM MigrationRecords ORDER BY RecordId",
            [],
            cancellationToken);

    public Task<IReadOnlyList<SafetySnapshot>> GetSafetySnapshotsAsync(
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<SafetySnapshot>(
            "SELECT PayloadJson FROM SafetySnapshots ORDER BY CreatedAtUtc, SnapshotId",
            [],
            cancellationToken);

    public Task<IReadOnlyList<SafetySnapshotRelease>> GetSafetySnapshotReleasesAsync(
        SafetySnapshotId? snapshotId = null,
        CancellationToken cancellationToken = default)
        => snapshotId is { } id
            ? ReadPayloadsAsync<SafetySnapshotRelease>(
                "SELECT PayloadJson FROM SafetySnapshotReleases WHERE SnapshotId = $id ORDER BY ReleasedAtUtc, ReleaseId",
                [("$id", id.ToString())],
                cancellationToken)
            : ReadPayloadsAsync<SafetySnapshotRelease>(
                "SELECT PayloadJson FROM SafetySnapshotReleases ORDER BY ReleasedAtUtc, ReleaseId",
                [],
                cancellationToken);

    public Task<IReadOnlyList<VersionMetadataSnapshot>> GetVersionMetadataSnapshotsAsync(
        VersionId? versionId = null,
        CancellationToken cancellationToken = default)
        => versionId is { } id
            ? ReadPayloadsAsync<VersionMetadataSnapshot>(
                "SELECT PayloadJson FROM VersionMetadataSnapshots WHERE VersionId = $id ORDER BY ProducerPluginId, SchemaId, SchemaVersion",
                [("$id", id.ToString())],
                cancellationToken)
            : ReadPayloadsAsync<VersionMetadataSnapshot>(
                "SELECT PayloadJson FROM VersionMetadataSnapshots ORDER BY VersionId, ProducerPluginId, SchemaId, SchemaVersion",
                [],
                cancellationToken);

    public Task<IReadOnlyList<VersionMetadataSnapshot>> GetBackupSizeSnapshotsAsync(
        SourceId? sourceId = null, CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<VersionMetadataSnapshot>(
            "SELECT m.PayloadJson FROM VersionMetadataSnapshots m JOIN Versions v ON v.VersionId = m.VersionId "
                + "WHERE m.ProducerPluginId = $producer AND m.SchemaId = $schema AND m.SchemaVersion = $version"
                + (sourceId is null ? string.Empty : " AND v.SourceId = $source"),
            sourceId is { } source
                ? [("$producer", BackupSizeMetadata.ProducerId), ("$schema", BackupSizeMetadata.SchemaId),
                    ("$version", BackupSizeMetadata.SchemaVersion), ("$source", source.ToString())]
                : [("$producer", BackupSizeMetadata.ProducerId), ("$schema", BackupSizeMetadata.SchemaId),
                    ("$version", BackupSizeMetadata.SchemaVersion)], cancellationToken);

    public Task<IReadOnlyList<StorageReplica>> GetStorageReplicasAsync(
        RepresentationId representationId,
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<StorageReplica>(
            "SELECT PayloadJson FROM SharedReplicas WHERE RepresentationId = $id ORDER BY ReplicaId",
            [("$id", representationId.ToString())],
            cancellationToken);

    public Task<IReadOnlyList<ReplicaLifecycleUpdate>> GetReplicaLifecycleUpdatesAsync(
        ReplicaId replicaId,
        CancellationToken cancellationToken = default)
        => ReadPayloadsAsync<ReplicaLifecycleUpdate>(
            "SELECT PayloadJson FROM ReplicaLifecycle WHERE ReplicaId = $id ORDER BY CreatedAtUtc, UpdateId",
            [("$id", replicaId.ToString())],
            cancellationToken);

    public async Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            return Convert.ToInt32(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> GetIndexedPackCountAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM IndexedPacks";
            return Convert.ToInt32(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertObservationAsync(
        HistoryReplicaObservation observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO ReplicaObservations(ReplicaKey, Availability, Integrity, ObservedAtUtc, Evidence)
                VALUES($key, $availability, $integrity, $observed, $evidence)
                ON CONFLICT(ReplicaKey) DO UPDATE SET
                    Availability=excluded.Availability,
                    Integrity=excluded.Integrity,
                    ObservedAtUtc=excluded.ObservedAtUtc,
                    Evidence=excluded.Evidence
                """;
            command.Parameters.AddWithValue("$key", observation.ReplicaKey);
            command.Parameters.AddWithValue("$availability", (int)observation.Availability);
            command.Parameters.AddWithValue("$integrity", (int)observation.Integrity);
            command.Parameters.AddWithValue("$observed", Utc(observation.ObservedAtUtc));
            command.Parameters.AddWithValue("$evidence", observation.Evidence);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
    }

    private async Task<IReadOnlyList<T>> ReadPayloadsAsync<T>(
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
        where T : class
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = OpenExisting();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var parameter in parameters)
            {
                command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
            }

            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var results = new List<T>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), PayloadJsonOptions)
                    ?? throw new HistoryRepositoryValidationException(
                        $"History index returned a null {typeof(T).Name} payload."));
            }

            return results.ToImmutableArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void BuildDatabase(
        string path,
        IReadOnlyList<HistoryPackReadResult> packs,
        CancellationToken cancellationToken)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        connection.Open();
        using (var schema = connection.CreateCommand())
        {
            schema.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};\n" + Schema;
            schema.ExecuteNonQuery();
        }

        using var transaction = connection.BeginTransaction();
        var indexedObjects = new HashSet<HistoryObjectKey>();
        foreach (var pack in packs.OrderBy(item => item.Pack.PackId.ToString(), StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Execute(connection, transaction,
                "INSERT INTO IndexedPacks(PackId, PayloadSha256) VALUES($id, $hash)",
                ("$id", pack.Pack.PackId.ToString()),
                ("$hash", HistoryPackCodec.ComputeSha256(pack.OriginalBytes)));
            foreach (var item in pack.Pack.Objects)
            {
                Execute(connection, transaction,
                    "INSERT OR IGNORE INTO Objects(Kind,ObjectId,SchemaVersion,PayloadHash) VALUES($kind,$id,$schema,$hash)",
                    ("$kind", item.Kind), ("$id", item.Id), ("$schema", item.SchemaVersion), ("$hash", item.PayloadHash));
                if (!indexedObjects.Add(item.Key)
                    || !HistoryObjectKinds.IsKnown(item.Kind)
                    || item.SchemaVersion != 1)
                {
                    continue;
                }

                IndexKnownObject(connection, transaction, _codec.DeserializeKnown(item), Encoding.UTF8.GetString(item.CanonicalPayload));
            }
        }

        Execute(connection, transaction, """
            INSERT INTO BranchTips(BranchId, UpdateId)
            SELECT updateRow.BranchId, updateRow.UpdateId
            FROM BranchUpdates updateRow
            WHERE NOT EXISTS(
                SELECT 1
                FROM BranchUpdateParents parentRow
                JOIN BranchUpdates childRow ON childRow.UpdateId = parentRow.UpdateId
                WHERE parentRow.ParentUpdateId = updateRow.UpdateId
                  AND childRow.BranchId = updateRow.BranchId)
            """);
        transaction.Commit();
        using var verify = connection.CreateCommand();
        verify.CommandText = "PRAGMA integrity_check";
        var result = Convert.ToString(verify.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!StringComparer.Ordinal.Equals(result, "ok"))
        {
            throw new HistoryRepositoryValidationException($"Rebuilt History index failed integrity_check: {result}");
        }
    }

    private static void IndexKnownObject(
        SqliteConnection connection,
        SqliteTransaction transaction,
        object value,
        string payloadJson)
    {
        switch (value)
        {
            case SourceVersion item:
                Execute(connection, transaction,
                    "INSERT INTO Versions VALUES($id,$config,$source,$created,$scope,$outcome,$creationKind,$payload)",
                    ("$id", item.VersionId.ToString()), ("$config", item.ConfigId.Value),
                    ("$source", item.SourceId.ToString()), ("$created", Utc(item.CreatedAtUtc)),
                    ("$scope", (int)item.CaptureScope), ("$outcome", (int)item.Outcome),
                    ("$creationKind", (int)item.CreationKind), ("$payload", payloadJson));
                break;
            case VersionRepresentation item:
                Execute(connection, transaction,
                    "INSERT INTO Representations VALUES($id,$version,$kind,$format,$strategy,$payload)",
                    ("$id", item.RepresentationId.ToString()), ("$version", item.VersionId.ToString()),
                    ("$kind", (int)item.Kind), ("$format", item.Format),
                    ("$strategy", (int)item.Fidelity), ("$payload", payloadJson));
                InsertEdges(connection, transaction, "RepresentationDependencies", "RepresentationId", item.RepresentationId.ToString(), "DependencyRepresentationId", item.DependencyRepresentationIds.Select(id => id.ToString()));
                break;
            case SourceCheckpoint item:
                Execute(connection, transaction,
                    "INSERT INTO Checkpoints VALUES($id,$config,$source,$created,$run,$creationKind,$payload)",
                    ("$id", item.CheckpointId.ToString()), ("$config", item.ConfigId.Value), ("$source", item.SourceId.ToString()),
                    ("$created", Utc(item.CreatedAtUtc)), ("$run", item.CreatedByRunId?.ToString()),
                    ("$creationKind", (int)item.CreationKind),
                    ("$payload", payloadJson));
                break;
            case BackupRun item:
                Execute(connection, transaction,
                    "INSERT INTO Runs VALUES($id,$config,$started,$completed,$outcome,$payload)",
                    ("$id", item.RunId.ToString()), ("$config", item.ConfigId.Value),
                    ("$started", Utc(item.StartedAtUtc)), ("$completed", Utc(item.CompletedAtUtc)),
                    ("$outcome", (int)item.Outcome),
                    ("$payload", payloadJson));
                break;
            case BranchUpdate item:
                Execute(connection, transaction,
                    "INSERT INTO BranchUpdates VALUES($id,$branch,$source,$name,$target,$deleted,$created,$reason,$payload)",
                    ("$id", item.UpdateId.ToString()), ("$branch", item.BranchId.ToString()), ("$source", item.SourceId.ToString()),
                    ("$name", item.Name), ("$target", item.TargetCheckpointId?.ToString()),
                    ("$deleted", item.IsDeleted ? 1 : 0), ("$created", Utc(item.CreatedAtUtc)),
                    ("$reason", (int)item.Reason), ("$payload", payloadJson));
                InsertEdges(connection, transaction, "BranchUpdateParents", "UpdateId", item.UpdateId.ToString(), "ParentUpdateId", item.ParentUpdateIds.Select(id => id.ToString()));
                break;
            case HistoryAnnotationUpdate item:
                Execute(connection, transaction,
                    "INSERT INTO Annotations VALUES($id,$targetKind,$target,$kind,$value,$created,$payload)",
                    ("$id", item.UpdateId.ToString()), ("$targetKind", (int)item.Target.Kind),
                    ("$target", item.Target.TargetId.ToString("N")), ("$kind", (int)item.AnnotationKind),
                    ("$value", item.Value), ("$created", Utc(item.CreatedAtUtc)), ("$payload", payloadJson));
                break;
            case StorageReplica item:
                Execute(connection, transaction,
                    "INSERT INTO SharedReplicas VALUES($id,$representation,$provider,$objectKey,$payload)",
                    ("$id", item.ReplicaId.ToString()), ("$representation", item.RepresentationId.ToString()),
                    ("$provider", (int)item.ProviderKind), ("$objectKey", item.ObjectKey), ("$payload", payloadJson));
                break;
            case ReplicaLifecycleUpdate item:
                Execute(connection, transaction,
                    "INSERT INTO ReplicaLifecycle VALUES($id,$replica,$state,$created,$payload)",
                    ("$id", item.UpdateId.ToString()), ("$replica", item.ReplicaId.ToString()),
                    ("$state", (int)item.State), ("$created", Utc(item.CreatedAtUtc)), ("$payload", payloadJson));
                break;
            case MaterializationPolicyUpdate item:
                Execute(connection, transaction,
                    "INSERT INTO MaterializationPolicies VALUES($id,$version,$state,$created,$payload)",
                    ("$id", item.UpdateId.ToString()), ("$version", item.VersionId.ToString()),
                    ("$state", (int)item.State), ("$created", Utc(item.CreatedAtUtc)), ("$payload", payloadJson));
                break;
            case LegacyMigrationRecord item:
                Execute(connection, transaction,
                    "INSERT INTO MigrationRecords VALUES($id,$payload)",
                    ("$id", item.RecordId.ToString()), ("$payload", payloadJson));
                break;
            case SafetySnapshot item:
                Execute(connection, transaction,
                    "INSERT INTO SafetySnapshots VALUES($id,$created,$reason,$payload)",
                    ("$id", item.SnapshotId.ToString()),
                    ("$created", Utc(item.CreatedAtUtc)), ("$reason", (int)item.Reason),
                    ("$payload", payloadJson));
                break;
            case SafetySnapshotRelease item:
                Execute(connection, transaction,
                    "INSERT INTO SafetySnapshotReleases VALUES($id,$snapshot,$released,$payload)",
                    ("$id", item.ReleaseId.ToString()), ("$snapshot", item.SnapshotId.ToString()),
                    ("$released", Utc(item.ReleasedAtUtc)), ("$payload", payloadJson));
                break;
            case VersionMetadataSnapshot item:
                Execute(connection, transaction,
                    "INSERT INTO VersionMetadataSnapshots VALUES($id,$version,$producer,$schema,$schemaVersion,$captured,$payload)",
                    ("$id", item.MetadataSnapshotId.ToString()), ("$version", item.VersionId.ToString()),
                    ("$producer", item.ProducerPluginId), ("$schema", item.SchemaId),
                    ("$schemaVersion", item.SchemaVersion), ("$captured", Utc(item.CapturedAtUtc)),
                    ("$payload", payloadJson));
                break;
        }
    }

    private static void InsertEdges(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string ownerColumn,
        string ownerId,
        string targetColumn,
        IEnumerable<string> targets)
    {
        var ordinal = 0;
        foreach (var target in targets)
        {
            Execute(connection, transaction,
                $"INSERT INTO {table}({ownerColumn},{targetColumn},Ordinal) VALUES($owner,$target,$ordinal)",
                ("$owner", ownerId), ("$target", target), ("$ordinal", ordinal++));
        }
    }

    private static void Execute(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }
        command.ExecuteNonQuery();
    }

    private SqliteConnection OpenExisting()
    {
        if (!File.Exists(_indexPath))
        {
            throw new FileNotFoundException("History index is missing and must be rebuilt.", _indexPath);
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _indexPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static string Utc(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
