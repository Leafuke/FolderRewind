using FolderRewind.Plugin.Runtime.Configuration;
using System.Text.Json.Nodes;

namespace FolderRewind.Plugin.Runtime.Tests;

[TestClass]
public sealed class ConfigFileMigrationServiceTests
{
    private readonly List<string> _temporaryDirectories = [];

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var directory in _temporaryDirectories)
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [TestMethod]
    public void MissingConfigurationDoesNotCreateFiles()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "config.json");

        var result = new ConfigFileMigrationService().Prepare(path);

        Assert.AreEqual(ConfigFilePreparationStatus.Missing, result.Status);
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(directory));
    }

    [TestMethod]
    [DataRow("malformed.json", "config_json_malformed")]
    [DataRow("newer-schema.json", "config_schema_newer_than_host")]
    public void UnreadableConfigurationEntersRecoveryWithoutWriting(string fixture, string expectedCode)
    {
        var (path, original) = CreateConfig(fixture);

        var result = new ConfigFileMigrationService().Prepare(path);

        Assert.AreEqual(ConfigFilePreparationStatus.RecoveryRequired, result.Status);
        Assert.AreEqual(expectedCode, result.Diagnostic!.Code);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        Assert.AreEqual(1, Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Count());
    }

    [TestMethod]
    public void SuccessfulMigrationCreatesFsyncedRecoveryCopyAndValidatesFormalFile()
    {
        var (path, original) = CreateConfig("legacy-representative.json");
        var service = new ConfigFileMigrationService(
            utcNow: () => new DateTimeOffset(2026, 8, 12, 1, 2, 3, TimeSpan.Zero));

        var result = service.Prepare(path);

        Assert.AreEqual(
            ConfigFilePreparationStatus.Migrated,
            result.Status,
            $"{result.Diagnostic?.Code}: {result.Diagnostic?.Message}");
        Assert.IsNotNull(result.RecoveryCopyPath);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(result.RecoveryCopyPath));
        Assert.AreEqual(ConfigDocumentKind.Current, ConfigDocumentParser.Parse(File.ReadAllBytes(path)).Kind);
        Assert.AreEqual(2, Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Count());
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void UpgradeProtectsOriginalConfigurationAndPreservesExistingHistoryIdentities(int previousSchema)
    {
        var path = Path.Combine(CreateDirectory(), "config.json");
        var document = JsonNode.Parse("""
            { "schemaVersion": 2, "GlobalSettings": {}, "BackupConfigs": [{
                "Id": "existing-world", "Name": "World", "DestinationPath": "D:/backups",
                "Kind": { "OwnerId": "folderrewind.core", "KindId": "default" },
                "BackupScope": { "OwnerId": "", "ScopeId": "", "Parameters": {} },
                "ProviderStates": {}, "Cloud": { "Enabled": true, "RemoteBasePath": "drive:archive" },
                "SourceFolders": [{ "Id": "36679ea5-eaba-470f-948b-8c361942cc11", "Path": "D:/world", "ProviderStates": {} }]
            }] }
            """)!;
        document["schemaVersion"] = previousSchema;
        File.WriteAllText(path, document.ToJsonString());
        var before = File.ReadAllBytes(path);
        var service = new ConfigFileMigrationService();
        var result = service.Prepare(path);
        Assert.AreEqual(ConfigFilePreparationStatus.Migrated, result.Status, result.Diagnostic?.Message);
        Assert.IsNotNull(result.RecoveryCopyPath);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(result.RecoveryCopyPath));
        var upgraded = JsonNode.Parse(File.ReadAllBytes(path))!;
        Assert.AreEqual(3, upgraded["schemaVersion"]!.GetValue<int>());
        var project = upgraded["BackupConfigs"]![0]!;
        Assert.AreEqual("existing-world", (string?)project["Id"]);
        Assert.AreEqual("D:/backups", (string?)project["DestinationPath"]);
        Assert.AreEqual("drive:archive", (string?)project["Cloud"]!["RemoteBasePath"]);
        Assert.AreEqual("36679ea5-eaba-470f-948b-8c361942cc11", (string?)project["SourceFolders"]![0]!["Id"]);
        Assert.AreEqual("D:/world", (string?)project["SourceFolders"]![0]!["Path"]);
        Assert.AreEqual(ConfigFilePreparationStatus.Current, service.Prepare(path).Status);
    }

    [TestMethod]
    [DataRow("Templates", "[{\"Name\":\"old\"}]")]
    [DataRow("BackupPresets", "[null,{\"SchemaVersion\":\"broken\"}]")]
    [DataRow("templates", "false")]
    public void RetiringTemplatesKeepsProjectAndVerifiableOriginal(string key, string obsolete)
    {
        var (path, _) = CreateConfig("legacy-representative.json");
        var doc = new ConfigDocumentGate().Prepare(File.ReadAllBytes(path)).Document!;
        doc[key] = JsonNode.Parse(obsolete);
        var first = doc["BackupConfigs"]![0]!;
        first["HistoryRepositoryBinding"] = new JsonObject { ["FormatVersion"] = 1 };
        var projects = doc["BackupConfigs"]!.DeepClone();
        File.WriteAllText(path, doc.ToJsonString());
        var before = File.ReadAllBytes(path);
        var service = new ConfigFileMigrationService();
        var result = service.Prepare(path);
        Assert.AreEqual(ConfigFilePreparationStatus.Migrated, result.Status, result.Diagnostic?.Message);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(result.RecoveryCopyPath!));
        var after = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        Assert.IsFalse(after.ContainsKey(key));
        Assert.IsTrue(JsonNode.DeepEquals(projects, after["BackupConfigs"]));
        Assert.AreEqual(ConfigFilePreparationStatus.Current, service.Prepare(path).Status);
        Assert.AreEqual(1, ConfigFileMigrationService.ListRecoveryCopies(path).Count);
    }

    [TestMethod]
    public void CurrentConfigurationIsReadOnlyAtTheSchemaGate()
    {
        var (path, _) = CreateConfig("legacy-representative.json");
        var first = new ConfigFileMigrationService().Prepare(path);
        var migratedBytes = File.ReadAllBytes(path);
        var filesBefore = Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Order().ToArray();

        var second = new ConfigFileMigrationService().Prepare(path);

        Assert.AreEqual(ConfigFilePreparationStatus.Current, second.Status);
        CollectionAssert.AreEqual(migratedBytes, File.ReadAllBytes(path));
        CollectionAssert.AreEqual(filesBefore, Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Order().ToArray());
        Assert.IsNotNull(first.RecoveryCopyPath);
    }

    [TestMethod]
    [DataRow(ConfigMigrationStage.RecoveryCopyFlushed)]
    [DataRow(ConfigMigrationStage.TemporaryFileFlushed)]
    [DataRow(ConfigMigrationStage.TemporaryFileValidated)]
    [DataRow(ConfigMigrationStage.AtomicReplaceCompleted)]
    [DataRow(ConfigMigrationStage.FormalFileValidated)]
    public void FaultAtEveryCommitStageLeavesOriginalFormalFile(ConfigMigrationStage stage)
    {
        var (path, original) = CreateConfig("legacy-representative.json");
        var observer = new ThrowingObserver(stage);

        var result = new ConfigFileMigrationService(observer: observer).Prepare(path);

        Assert.AreEqual(ConfigFilePreparationStatus.RecoveryRequired, result.Status, stage.ToString());
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path), stage.ToString());
        Assert.IsFalse(
            Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp").Any(),
            stage.ToString());
    }

    [TestMethod]
    public void RecoveryCopiesAreDiscoverableWithoutMutatingConfiguration()
    {
        var (path, original) = CreateConfig("legacy-representative.json");
        var migrated = new ConfigFileMigrationService().Prepare(path);
        var bytesBefore = File.ReadAllBytes(path);

        var copies = ConfigFileMigrationService.ListRecoveryCopies(path);

        Assert.HasCount(1, copies);
        Assert.AreEqual(migrated.RecoveryCopyPath, copies[0]);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(copies[0]));
        CollectionAssert.AreEqual(bytesBefore, File.ReadAllBytes(path));
    }

    [TestMethod]
    public void HostPayloadValidationFailureOccursBeforeAtomicReplace()
    {
        var (path, original) = CreateConfig("legacy-representative.json");
        var service = new ConfigFileMigrationService(
            payloadValidator: _ => "Host model rejected the document.");

        var result = service.Prepare(path);

        Assert.AreEqual(ConfigFilePreparationStatus.RecoveryRequired, result.Status);
        Assert.AreEqual("config_migration_commit_failed", result.Diagnostic!.Code);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        Assert.IsNotNull(result.RecoveryCopyPath);
    }

    [TestMethod]
    public void CurrentPayloadValidationFailureIsReadOnly()
    {
        var (path, _) = CreateConfig("legacy-representative.json");
        var initialMigration = new ConfigFileMigrationService().Prepare(path);
        Assert.AreEqual(
            ConfigFilePreparationStatus.Migrated,
            initialMigration.Status,
            $"{initialMigration.Diagnostic?.Code}: {initialMigration.Diagnostic?.Message}");
        var current = File.ReadAllBytes(path);
        var filesBefore = Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Order().ToArray();

        var result = new ConfigFileMigrationService(
            payloadValidator: _ => "Host model rejected the current document.").Prepare(path);

        Assert.AreEqual(ConfigFilePreparationStatus.RecoveryRequired, result.Status);
        Assert.AreEqual("config_payload_invalid", result.Diagnostic!.Code);
        CollectionAssert.AreEqual(current, File.ReadAllBytes(path));
        CollectionAssert.AreEqual(filesBefore, Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Order().ToArray());
    }

    [TestMethod]
    public void FaultImmediatelyAfterReadCreatesNoRecoveryArtifacts()
    {
        var (path, original) = CreateConfig("legacy-representative.json");

        var result = new ConfigFileMigrationService(
            observer: new ThrowingObserver(ConfigMigrationStage.OriginalRead)).Prepare(path);

        Assert.AreEqual(ConfigFilePreparationStatus.RecoveryRequired, result.Status);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        Assert.AreEqual(1, Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Count());
    }

    private (string Path, byte[] Original) CreateConfig(string fixture)
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "config.json");
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        File.WriteAllBytes(path, bytes);
        return (path, bytes);
    }

    private string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "FolderRewind.Plugin.Runtime.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _temporaryDirectories.Add(path);
        return path;
    }

    private sealed class ThrowingObserver(ConfigMigrationStage target) : IConfigMigrationObserver
    {
        public void OnStage(ConfigMigrationStage stage)
        {
            if (stage == target)
            {
                throw new IOException($"Injected failure at {stage}.");
            }
        }
    }
}
