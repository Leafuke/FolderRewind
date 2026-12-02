using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace FolderRewind.Interop;

/// <summary>One receipt database per Host configuration domain. No operation is replayed on startup.</summary>
internal sealed class MinecraftReceipts : IDisposable
{
    private readonly object _gate = new();
    private readonly SqliteConnection _db;
    private readonly TimeProvider _clock;
    private readonly int _capacity;
    internal string DomainId { get; }

    internal MinecraftReceipts(string directory, TimeProvider? clock = null, int capacity = 16384)
    {
        Directory.CreateDirectory(directory);
        _clock = clock ?? TimeProvider.System;
        _capacity = capacity;
        _db = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "receipts.sqlite"),
            Pooling = false }.ToString());
        _db.Open();
        try
        {
            Execute("PRAGMA synchronous=FULL");
            Execute("PRAGMA foreign_keys=ON");
            Execute("CREATE TABLE IF NOT EXISTS domain(id TEXT PRIMARY KEY)");
            Execute("CREATE TABLE IF NOT EXISTS receipts(id TEXT PRIMARY KEY,intent TEXT NOT NULL,snapshot TEXT NOT NULL,closed INTEGER)");
            Execute("CREATE INDEX IF NOT EXISTS receipts_closed ON receipts(closed)");
            Execute("CREATE TABLE IF NOT EXISTS acknowledgements(id TEXT NOT NULL REFERENCES receipts(id) ON DELETE CASCADE,step TEXT NOT NULL,body TEXT NOT NULL,PRIMARY KEY(id,step))");
            Execute("CREATE INDEX IF NOT EXISTS handoff_ack ON acknowledgements(json_extract(body,'$.handoffId')) WHERE json_extract(body,'$.outcome')='scriptStarted'");
            DomainId = Scalar("SELECT id FROM domain") ?? Guid.NewGuid().ToString("D");
            Execute("INSERT OR IGNORE INTO domain VALUES($id)", ("$id", DomainId));
            // Rev belongs to an instance. Preserve proven file results but revoke all old action rights.
            var ids = new List<string>();
            using (var cmd = Command("SELECT id FROM receipts WHERE closed IS NULL"))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) ids.Add(reader.GetString(0));
            foreach (var id in ids)
                Change(id, s =>
                {
                    if ((string?)s["state"] != "finished") s["state"] = "unresolved";
                    s.Remove("step");
                    if ((string?)s["kind"] is "restore" or "checkout")
                    {
                        s["reopen"] = "blocked";
                        if ((string?)s["state"] == "unresolved")
                        {
                            s["recoveryPending"] = true;
                            if (s["disk"] is null) s["disk"] = "unknown";
                        }
                    }
                });
        }
        catch { _db.Dispose(); throw; }
    }

    internal (JsonObject Snapshot, bool New) Reserve(string id, JsonObject intent,
        Func<JsonObject> newSnapshot)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction(deferred: false);
            using (var find = Command("SELECT intent,snapshot FROM receipts WHERE id=$id", ("$id",id)))
            {
                find.Transaction = tx;
                using var reader = find.ExecuteReader();
                if (reader.Read())
                {
                    if (!JsonNode.DeepEquals(JsonNode.Parse(reader.GetString(0)), intent))
                        throw new InteropError("request_conflict");
                    return (MinecraftWire.Parse(reader.GetString(1)), false);
                }
            }
            using var cleanup = Command("DELETE FROM receipts WHERE closed <= $cutoff",
                ("$cutoff", _clock.GetUtcNow().AddHours(-24).ToUnixTimeSeconds()));
            cleanup.Transaction = tx;
            cleanup.ExecuteNonQuery();
            using var count = Command("SELECT COUNT(*) FROM receipts");
            count.Transaction = tx;
            if ((long)count.ExecuteScalar()! >= _capacity) throw new InteropError("busy");
            var snapshot = newSnapshot();
            using var insert = Command("INSERT INTO receipts(id,intent,snapshot) VALUES($id,$i,$s)",
                ("$id",id), ("$i",MinecraftWire.Encode(intent)), ("$s",MinecraftWire.Encode(snapshot)));
            insert.Transaction = tx;
            insert.ExecuteNonQuery();
            tx.Commit();
            return (snapshot, true);
        }
    }

    internal JsonObject? Find(string id, JsonObject intent)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT intent,snapshot FROM receipts WHERE id=$id", ("$id",id));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            if (!JsonNode.DeepEquals(JsonNode.Parse(reader.GetString(0)), intent)) throw new InteropError("request_conflict");
            return MinecraftWire.Parse(reader.GetString(1));
        }
    }

    internal JsonObject Get(string id)
    {
        lock (_gate)
        {
            var text = Scalar("SELECT snapshot FROM receipts WHERE id=$id", ("$id",id));
            return text is null ? throw new InteropError("result_unknown") : MinecraftWire.Parse(text);
        }
    }

    internal IReadOnlyList<(string Id, JsonObject Intent, JsonObject Snapshot)> UnresolvedBackups()
    {
        lock (_gate)
        {
            var rows = new List<(string, JsonObject, JsonObject)>();
            using var cmd = Command("SELECT id,intent,snapshot FROM receipts WHERE closed IS NULL");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var entry = MinecraftWire.Parse(reader.GetString(2));
                if (entry.Required("state") == "unresolved" && entry.Required("kind") is "backup" or "backupAll")
                    rows.Add((reader.GetString(0), MinecraftWire.Parse(reader.GetString(1)), entry));
            }
            return rows;
        }
    }

    internal JsonObject? PriorAck(string id, JsonObject request)
    {
        lock (_gate)
        {
            var saved = Scalar("SELECT body FROM acknowledgements WHERE id=$id AND step=$step",
                ("$id",id), ("$step",request.Uuid("stepId")));
            if (saved is null) return null;
            if (!JsonNode.DeepEquals(MinecraftWire.Parse(saved),request)) throw new InteropError("step_conflict");
            return Get(id);
        }
    }

    internal JsonObject Change(string id, Action<JsonObject> update, JsonObject? ack = null)
    {
        lock (_gate)
        {
            var snapshot = Get(id);
            var oldResult = snapshot["result"]?.DeepClone();
            update(snapshot);
            if (oldResult is not null && !JsonNode.DeepEquals(snapshot["result"], oldResult))
                throw new InvalidOperationException("An interop business result cannot be revised.");
            snapshot["rev"] = snapshot["rev"]!.GetValue<long>() + 1;
            var closed = (string?)snapshot["state"] == "finished" && snapshot["step"] is null
                && ((string?)snapshot["followUp"] != "scriptStarted" || (bool?)snapshot["handoffConfirmed"] == true);
            using var tx = _db.BeginTransaction(deferred:false);
            if (ack is not null)
            {
                using var add = Command("INSERT INTO acknowledgements(id,step,body) VALUES($id,$step,$body)",
                    ("$id",id), ("$step",ack.Uuid("stepId")), ("$body",MinecraftWire.Encode(ack)));
                add.Transaction = tx;
                add.ExecuteNonQuery();
            }
            using var change = Command("UPDATE receipts SET snapshot=$s,closed=$c WHERE id=$id",
                ("$s",MinecraftWire.Encode(snapshot)), ("$c",closed ? _clock.GetUtcNow().ToUnixTimeSeconds() : (object)DBNull.Value),
                ("$id",id));
            change.Transaction = tx;
            change.ExecuteNonQuery();
            tx.Commit();
            return snapshot;
        }
    }

    internal string? FindRestartedOperation(string handoffId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT id FROM acknowledgements WHERE json_extract(body,'$.outcome')='scriptStarted' AND json_extract(body,'$.handoffId')=$handoff LIMIT 2",
                ("$handoff",handoffId));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var id = reader.GetString(0);
            return reader.Read() ? null : id;
        }
    }

    private SqliteCommand Command(string sql, params (string Key, object Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
        return cmd;
    }
    private string? Scalar(string sql, params (string Key, object Value)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteScalar() as string;
    }
    private void Execute(string sql, params (string Key, object Value)[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }
    public void Dispose() { lock (_gate) _db.Dispose(); }
}
