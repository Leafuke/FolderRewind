using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FolderRewind.Interop;

internal sealed class InteropError(string code) : Exception(code);

internal static class MinecraftWire
{
    internal const int MaxBytes = 256 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    internal static JsonObject Parse(string text)
    {
        if (Utf8.GetByteCount(text) > MaxBytes) throw new InteropError("invalid_message");
        try
        {
            return JsonNode.Parse(text, documentOptions: Strict) as JsonObject ?? throw new InteropError("invalid_message");
        }
        catch (JsonException) { throw new InteropError("invalid_message"); }
    }

    internal static string Encode(JsonObject value, int limit = MaxBytes)
    {
        var json = value.ToJsonString().Replace("&", @"\u0026", StringComparison.Ordinal);
        if (Utf8.GetByteCount(json) > limit) throw new InteropError("invalid_message");
        return json;
    }

    internal static string Required(this JsonObject body, string key)
        => body[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0
            ? s : throw new InteropError("invalid_message");

    internal static string Uuid(this JsonObject body, string key)
    {
        var id = body.Required(key);
        return Guid.TryParseExact(id, "D", out var parsed) && parsed != Guid.Empty && parsed.ToString("D") == id
            ? id : throw new InteropError("invalid_message");
    }

    internal static void Only(this JsonObject body, params string[] keys)
    {
        foreach (var field in body)
            if (field.Value is null || !keys.Contains(field.Key, StringComparer.Ordinal))
                throw new InteropError("unsupported_option");
    }

    internal static JsonArray Array(IEnumerable<string> values)
        => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
}
