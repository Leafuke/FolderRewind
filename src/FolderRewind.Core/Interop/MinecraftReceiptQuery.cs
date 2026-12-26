using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace FolderRewind.Interop;

internal static class MinecraftReceiptQuery
{
    /// <summary>Inspection only. An offline query must never create the database or run startup reconciliation.</summary>
    internal static IReadOnlyList<JsonObject> Read(string directory, string prefix)
    {
        prefix = prefix.Trim().ToLowerInvariant();
        if (prefix.Length > 36 || prefix.Length > 0 && (prefix.Length < 6 || prefix.Any(c => !char.IsAsciiHexDigit(c) && c != '-')))
            throw new ArgumentException("invalid_operation_id", nameof(prefix));
        var path = Path.Combine(directory, "receipts.sqlite");
        if (!File.Exists(path)) return [];
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT snapshot FROM receipts WHERE id LIKE $prefix ORDER BY rowid DESC LIMIT 10";
        query.Parameters.AddWithValue("$prefix", prefix + "%");
        using var reader = query.ExecuteReader();
        var result = new List<JsonObject>();
        while (reader.Read()) result.Add(MinecraftWire.Parse(reader.GetString(0)));
        return result;
    }
}
