using System.Text;
using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Settings;

namespace FolderRewind.Plugin.Runtime.Tests;

[TestClass]
public sealed class PluginSettingsSchemaTests
{
    private static readonly PluginId PluginId = new("com.folderrewind.settings-test");

    [TestMethod]
    public void AllV3SettingTypesValidateAndDefaultsAreApplied()
    {
        var schema = Parse("""
            {
              "schemaVersion": 1,
              "settings": [
                { "key": "name", "type": "string", "required": true },
                { "key": "enabled", "type": "boolean", "default": true },
                { "key": "count", "type": "integer", "default": 3 },
                { "key": "notes", "type": "multiline" },
                { "key": "folder", "type": "folderPath" },
                { "key": "file", "type": "filePath" },
                { "key": "mode", "type": "enum", "enumValues": ["safe", "fast"], "default": "safe" }
              ]
            }
            """);
        var candidate = Snapshot(new Dictionary<string, JsonElement>
        {
            ["name"] = Json("\"MineRewind\""),
            ["notes"] = Json("\"line one\\nline two\""),
            ["folder"] = Json("\"C:/Games\""),
            ["file"] = Json("\"C:/Games/options.txt\"")
        });

        var result = schema.Validate(candidate);

        Assert.IsTrue(result.IsValid);
        Assert.IsTrue(result.NormalizedSettings.Values["enabled"].GetBoolean());
        Assert.AreEqual(3, result.NormalizedSettings.Values["count"].GetInt32());
        Assert.AreEqual("safe", result.NormalizedSettings.Values["mode"].GetString());
    }

    [TestMethod]
    public void RequiredTypeAndEnumViolationsAreErrors()
    {
        var schema = Parse("""
            {
              "schemaVersion": 1,
              "settings": [
                { "key": "required", "type": "string", "required": true },
                { "key": "count", "type": "integer" },
                { "key": "mode", "type": "enum", "enumValues": ["safe", "fast"] }
              ]
            }
            """);
        var candidate = Snapshot(new Dictionary<string, JsonElement>
        {
            ["count"] = Json("1.5"),
            ["mode"] = Json("\"unknown\"")
        });

        var result = schema.Validate(candidate);

        Assert.IsFalse(result.IsValid);
        CollectionAssert.AreEquivalent(
            new[] { "required", "count", "mode" },
            result.Issues.Where(issue => issue.Severity == DiagnosticSeverity.Error).Select(issue => issue.Key).ToArray());
    }

    [TestMethod]
    public void CanonicalSettingsPreserveLegacyKeysAndExplicitEditsWinOverPaddedAliases()
    {
        var schema = Parse("""
            { "schemaVersion": 1, "settings": [
              { "key": " count ", "type": "integer", "default": 1 },
              { "key": "enabled", "type": "boolean", "default": true }
            ] }
            """);
        var persisted = Snapshot(new Dictionary<string, JsonElement>
        {
            [" count "] = Json("7"),
            [" future "] = Json("""{"schema":12}""")
        });
        var opened = schema.Validate(persisted);
        Assert.IsTrue(opened.IsValid);
        Assert.AreEqual(7, opened.NormalizedSettings.Values["count"].GetInt32());
        Assert.IsTrue(opened.NormalizedSettings.Values["enabled"].GetBoolean());
        Assert.IsFalse(opened.NormalizedSettings.Values.ContainsKey("future"));
        Assert.IsFalse(persisted.Values.ContainsKey("count"));
        var edits = opened.NormalizedSettings.Values.ToDictionary();
        edits["count"] = Json("10");
        var saved = schema.Validate(Snapshot(edits));
        var restarted = schema.Validate(saved.NormalizedSettings);
        Assert.AreEqual(10, restarted.NormalizedSettings.Values["count"].GetInt32());
        Assert.AreEqual(7, restarted.NormalizedSettings.Values[" count "].GetInt32());
        Assert.AreEqual(12, restarted.NormalizedSettings.Values[" future "].GetProperty("schema").GetInt32());
    }

    [TestMethod]
    public void MistypedLegacyValueRemainsEditableAndCannotBeSilentlyReplacedWithADefault()
    {
        var schema = Parse("""
            { "schemaVersion": 1, "settings": [
              { "key": "count", "type": "integer", "default": 3 }
            ] }
            """);
        var validation = schema.Validate(Snapshot(new Dictionary<string, JsonElement> { [" count "] = Json("\"bad\"") }));
        Assert.IsFalse(validation.IsValid);
        Assert.AreEqual("bad", validation.NormalizedSettings.Values["count"].GetString());
        var edits = validation.NormalizedSettings.Values.ToDictionary();
        edits["count"] = Json("4");
        Assert.IsTrue(schema.Validate(Snapshot(edits)).IsValid);
    }

    [TestMethod]
    public void AmbiguousLegacyKeysRequireAnExplicitCanonicalValue()
    {
        var schema = Parse("""
            { "schemaVersion": 1, "settings": [ { "key": "mode", "type": "string" } ] }
            """);
        var values = new Dictionary<string, JsonElement> { ["mode "] = Json("\"a\""), [" mode"] = Json("\"b\"") };
        var validation = schema.Validate(Snapshot(values));
        Assert.IsTrue(validation.Issues.Any(issue => issue.Code == "settings.ambiguous_legacy_key"));
        Assert.IsFalse(validation.IsValid);
        values["mode"] = Json("\"chosen\"");
        Assert.IsTrue(schema.Validate(Snapshot(values)).IsValid);
    }

    [TestMethod]
    public void UnknownLegacyValuesArePreservedWithWarning()
    {
        var schema = Parse("""{ "schemaVersion": 1, "settings": [] }""");
        var candidate = Snapshot(new Dictionary<string, JsonElement> { ["FutureSetting"] = Json("42") });

        var result = schema.Validate(candidate);

        Assert.IsTrue(result.IsValid);
        Assert.AreEqual(42, result.NormalizedSettings.Values["FutureSetting"].GetInt32());
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "settings.unknown_preserved"));
    }

    [TestMethod]
    public void LocalizedPresentationMetadataIsParsedWithoutAffectingValidation()
    {
        var schema = Parse("""
            {
              "schemaVersion": 1,
              "settings": [
                {
                  "key": "enabled",
                  "type": "boolean",
                  "default": true,
                  "displayName": "Enabled",
                  "description": "Default description",
                  "localizedDisplayName": { "zh-CN": "启用" },
                  "localizedDescription": { "zh-CN": "中文说明" }
                }
              ]
            }
            """);

        var definition = schema.Settings.Single();

        Assert.AreEqual("Enabled", definition.DisplayName);
        Assert.AreEqual("启用", definition.LocalizedDisplayName["zh-CN"]);
        Assert.AreEqual("中文说明", definition.LocalizedDescription["zh-CN"]);
        Assert.IsTrue(schema.Validate(Snapshot(new Dictionary<string, JsonElement>())).IsValid);
    }

    [TestMethod]
    [DataRow("{ \"schemaVersion\": 2, \"settings\": [] }")]
    [DataRow("{ \"schemaVersion\": 1, \"settings\": [{ \"key\": \"x\", \"type\": \"number\" }] }")]
    [DataRow("{ \"schemaVersion\": 1, \"settings\": [{ \"key\": \"x\", \"type\": \"enum\", \"enumValues\": [] }] }")]
    [DataRow("{ \"schemaVersion\": 1, \"settings\": [{ \"key\": \"same\", \"type\": \"string\" }, { \"key\": \"same\", \"type\": \"string\" }] }")]
    [DataRow("{ \"schemaVersion\": 1, \"settings\": [{ \"key\": \"x\", \"type\": \"string\", \"localizedDisplayName\": \"invalid\" }] }")]
    public void InvalidStaticSchemaIsRejected(string json)
        => Assert.ThrowsExactly<InvalidDataException>(() => Parse(json));

    private static PluginSettingsSchema Parse(string json)
        => PluginSettingsSchema.Parse(Encoding.UTF8.GetBytes(json));

    private static PluginSettingsSnapshot Snapshot(IReadOnlyDictionary<string, JsonElement> values)
        => new(PluginId, values);

    private static JsonElement Json(string json)
        => JsonDocument.Parse(json).RootElement.Clone();
}
