using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FolderRewind.Services;

internal sealed class FolderCopyStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly string _slot;

    internal FolderCopyStore(string path, string slot)
    {
        _slot = slot;
        _db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            _db.Open();
            Execute("""
                PRAGMA synchronous=FULL;
                CREATE TABLE IF NOT EXISTS binding(
                    slot TEXT PRIMARY KEY, owner TEXT NOT NULL, source_identity TEXT, boundary TEXT, last_complete TEXT);
                CREATE TABLE IF NOT EXISTS initializing(slot TEXT PRIMARY KEY, owner TEXT NOT NULL, parent TEXT NOT NULL, physical TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS entry(
                    slot TEXT NOT NULL, key TEXT NOT NULL, path TEXT NOT NULL, directory INTEGER NOT NULL,
                    size INTEGER NOT NULL, source_ticks INTEGER NOT NULL, hash TEXT NOT NULL, target_ticks INTEGER NOT NULL, identity TEXT NOT NULL,
                    PRIMARY KEY(slot,key));
                CREATE TABLE IF NOT EXISTS intent(
                    slot TEXT NOT NULL, key TEXT NOT NULL, path TEXT NOT NULL, token TEXT NOT NULL, old_hash TEXT, old_identity TEXT,
                    new_identity TEXT NOT NULL, size INTEGER NOT NULL, source_ticks INTEGER NOT NULL, new_hash TEXT NOT NULL, boundary TEXT NOT NULL,
                    PRIMARY KEY(slot,key));
                CREATE TABLE IF NOT EXISTS scratch(
                    slot TEXT NOT NULL, name TEXT NOT NULL, local INTEGER NOT NULL, identity TEXT NOT NULL,
                    PRIMARY KEY(slot,name));
                CREATE TABLE IF NOT EXISTS confirmed(
                    slot TEXT NOT NULL, key TEXT NOT NULL, path TEXT NOT NULL, name TEXT NOT NULL, identity TEXT NOT NULL,
                    size INTEGER NOT NULL, ticks INTEGER NOT NULL, hash TEXT NOT NULL, boundary TEXT NOT NULL, PRIMARY KEY(slot,key));
                CREATE TABLE IF NOT EXISTS source_run(
                    slot TEXT NOT NULL, run TEXT NOT NULL, phase TEXT NOT NULL, source_identity TEXT NOT NULL, boundary TEXT NOT NULL,
                    observed TEXT NOT NULL, files INTEGER NOT NULL DEFAULT 0, source_bytes INTEGER NOT NULL DEFAULT 0,
                    installed INTEGER NOT NULL DEFAULT 0, issues INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(slot,run));
                """);
        }
        catch { _db.Dispose(); throw; }
    }

    internal (string Owner, string? SourceIdentity, string? Boundary, DateTimeOffset? LastComplete)? Binding()
    {
        using var cmd = Command("SELECT owner,source_identity,boundary,last_complete FROM binding WHERE slot=$slot");
        using var row = cmd.ExecuteReader();
        return row.Read() ? (row.GetString(0), Maybe(row, 1), Maybe(row, 2),
            Maybe(row, 3) is { } stamp ? DateTimeOffset.Parse(stamp, CultureInfo.InvariantCulture) : null) : null;
    }

    internal (string Owner, string Parent, string Physical)? Initializing()
    {
        using var cmd = Command("SELECT owner,parent,physical FROM initializing WHERE slot=$slot");
        using var row = cmd.ExecuteReader();
        return row.Read() ? (row.GetString(0), row.GetString(1), row.GetString(2)) : null;
    }
    internal void StartBinding(string owner, string parent, string physical) => Execute(
        "INSERT INTO initializing(slot,owner,parent,physical) VALUES($slot,$p0,$p1,$p2)", owner, parent, physical);
    internal void Bind(string owner)
    {
        using var transaction = _db.BeginTransaction();
        using var cmd = Command("INSERT INTO binding(slot,owner) VALUES($slot,$p0); DELETE FROM initializing WHERE slot=$slot", owner);
        cmd.Transaction = transaction;
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }
    internal void InvalidateBaseline() => Execute("UPDATE binding SET source_identity=NULL,boundary=NULL WHERE slot=$slot");
    internal void RequireFreshRead(string path) => Execute("""
        UPDATE entry SET source_ticks=-1 WHERE slot=$slot AND key=$p0;
        UPDATE confirmed SET boundary='' WHERE slot=$slot AND key=$p0;
        UPDATE intent SET boundary='' WHERE slot=$slot AND key=$p0;
        """, path.ToUpperInvariant());
    internal void BeginRun(Guid run, string sourceIdentity, string boundary)
    {
        Execute("UPDATE source_run SET phase='interrupted-' || phase WHERE slot=$slot AND phase IN ('capturing','sealed','installing')");
        Execute("INSERT OR REPLACE INTO source_run(slot,run,phase,source_identity,boundary,observed) VALUES($slot,$p0,'capturing',$p1,$p2,$p3)",
            run.ToString("N"), sourceIdentity, boundary, DateTimeOffset.UtcNow.ToString("O"));
    }

    internal void Stage(Guid run, string phase, int files, long readBytes, FolderCopyResult result) =>
        Execute("UPDATE source_run SET phase=$p0,files=$p1,source_bytes=$p2,installed=$p3,issues=$p4,observed=$p5 WHERE slot=$slot AND run=$p6",
            phase, files, readBytes, result.Added + result.Updated + result.CreatedDirectories, result.Issues.Count,
            DateTimeOffset.UtcNow.ToString("O"), run.ToString("N"));

    internal void AddScratch(string name, bool local, string identity) =>
        Execute("INSERT INTO scratch(slot,name,local,identity) VALUES($slot,$p0,$p1,$p2)", name, local, identity);
    internal void ForgetScratch(string name) => Execute("DELETE FROM scratch WHERE slot=$slot AND name=$p0", name);
    internal Dictionary<string, ConfirmedCopyFile> Confirmed()
    {
        using var cmd = Command("SELECT path,name,identity,size,ticks,hash,boundary FROM confirmed WHERE slot=$slot");
        using var row = cmd.ExecuteReader();
        var result = new Dictionary<string, ConfirmedCopyFile>(StringComparer.OrdinalIgnoreCase);
        while (row.Read())
        {
            var entry = new ConfirmedCopyFile(row.GetString(0),row.GetString(1),row.GetString(2),row.GetInt64(3),row.GetInt64(4),row.GetString(5),row.GetString(6));
            result.Add(entry.Path,entry);
        }
        return result;
    }
    internal void Confirm(ConfirmedCopyFile file) => Execute("""
        INSERT OR REPLACE INTO confirmed(slot,key,path,name,identity,size,ticks,hash,boundary)
        VALUES($slot,$p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
        """, file.Path.ToUpperInvariant(),file.Path,file.Name,file.Identity,file.Size,file.Ticks,file.Hash,file.Boundary);
    internal void ForgetConfirmed(ConfirmedCopyFile file) =>
        Execute("DELETE FROM confirmed WHERE slot=$slot AND key=$p0 AND name=$p1", file.Path.ToUpperInvariant(), file.Name);
    internal List<(string Name, bool Local, string Identity)> Scratch()
    {
        using var cmd = Command("SELECT name,local,identity FROM scratch WHERE slot=$slot");
        using var row = cmd.ExecuteReader();
        var list = new List<(string, bool, string)>();
        while (row.Read()) list.Add((row.GetString(0), row.GetBoolean(1), row.GetString(2)));
        return list;
    }
    internal void Finish(string identity, string boundary, DateTimeOffset complete) => Execute(
        "UPDATE binding SET source_identity=$p0,boundary=$p1,last_complete=$p2 WHERE slot=$slot",
        identity, boundary, complete.ToString("O", CultureInfo.InvariantCulture));

    internal Dictionary<string, CopyEntry> Entries()
    {
        var entries = new Dictionary<string, CopyEntry>(StringComparer.OrdinalIgnoreCase);
        using var cmd = Command("SELECT path,directory,size,source_ticks,hash,target_ticks,identity FROM entry WHERE slot=$slot");
        using var row = cmd.ExecuteReader();
        while (row.Read())
        {
            var entry = new CopyEntry(row.GetString(0), row.GetBoolean(1), row.GetInt64(2), row.GetInt64(3), row.GetString(4), row.GetInt64(5), row.GetString(6));
            entries.Add(entry.Path, entry);
        }
        return entries;
    }

    internal void Save(CopyEntry item) => Execute("""
        INSERT OR REPLACE INTO entry(slot,key,path,directory,size,source_ticks,hash,target_ticks,identity)
        VALUES($slot,$p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
        """, item.Path.ToUpperInvariant(), item.Path, item.Directory, item.Size, item.SourceTicks, item.Hash, item.TargetTicks, item.Identity);

    internal Dictionary<string, CopyIntent> Intents()
    {
        var intents = new Dictionary<string, CopyIntent>(StringComparer.OrdinalIgnoreCase);
        using var cmd = Command("SELECT path,token,old_hash,old_identity,new_identity,size,source_ticks,new_hash,boundary FROM intent WHERE slot=$slot");
        using var row = cmd.ExecuteReader();
        while (row.Read())
        {
            var intent = new CopyIntent(row.GetString(0), row.GetString(1), Maybe(row, 2), Maybe(row, 3), row.GetString(4),
                row.GetInt64(5), row.GetInt64(6), row.GetString(7), row.GetString(8));
            intents.Add(intent.Path, intent);
        }
        return intents;
    }

    internal void Record(CopyIntent item) => Execute("""
        INSERT INTO intent(slot,key,path,token,old_hash,old_identity,new_identity,size,source_ticks,new_hash,boundary)
        VALUES($slot,$p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9)
        """, item.Path.ToUpperInvariant(), item.Path, item.Token, item.OldHash, item.OldIdentity, item.NewIdentity,
        item.Size, item.SourceTicks, item.NewHash, item.Boundary);

    internal void Clear(CopyIntent intent) => Execute("DELETE FROM intent WHERE slot=$slot AND key=$p0 AND token=$p1",
        intent.Path.ToUpperInvariant(), intent.Token);

    private static string? Maybe(SqliteDataReader row, int index) => row.IsDBNull(index) ? null : row.GetString(index);
    private void Execute(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }
    private SqliteCommand Command(string sql, params object?[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        if (sql.Contains("$slot", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$slot", _slot);
        for (int index = 0; index < args.Length; index++) cmd.Parameters.AddWithValue("$p" + index, args[index] ?? DBNull.Value);
        return cmd;
    }
    public void Dispose() => _db.Dispose();
}

