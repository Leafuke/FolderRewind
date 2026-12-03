using FolderRewind.Services;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FolderRewind.Tests;

[TestClass]
[DoNotParallelize]
public sealed class LocalizationQualityTests
{
    [TestMethod]
    public void ResourceKeySetsAreSymmetricAndUnique()
    {
        var repositoryRoot = FindRepositoryRoot();
        var englishKeys = ReadResourceKeys(
            Path.Combine(repositoryRoot, "src", "FolderRewind", "Strings", "en-US", "Resources.resw"));
        var chineseKeys = ReadResourceKeys(
            Path.Combine(repositoryRoot, "src", "FolderRewind", "Strings", "zh-CN", "Resources.resw"));

        CollectionAssert.AreEquivalent(englishKeys, chineseKeys);
    }

    [TestMethod]
    [DataRow("GameDiscovery_BroadRootConfirm_Content")]
    [DataRow("FolderManager_SourceDestinationOverlap_Content")]
    public void PathListsStartOnANewLineInBothLanguages(string key)
    {
        var strings = Path.Combine(FindRepositoryRoot(), "src", "FolderRewind", "Strings");
        foreach (var language in new[] { "zh-CN", "en-US" })
        {
            var resource = XDocument.Load(Path.Combine(strings, language, "Resources.resw"))
                .Root!.Elements("data").Single(element => (string?)element.Attribute("name") == key);
            var template = resource.Element("value")!.Value;
            var paths = "first-path\nsecond-path";
            var text = string.Format(CultureInfo.InvariantCulture, template, paths);

            Assert.IsTrue(text.EndsWith("\n" + paths, StringComparison.Ordinal), $"{language}: {key}");
            Assert.IsFalse(text.Contains(@"\n", StringComparison.Ordinal), $"{language}: {key}");
        }
    }

    [TestMethod]
    public void ResourceValueCannotAlsoBeAPropertyScope()
    {
        var strings = Path.Combine(FindRepositoryRoot(), "src", "FolderRewind", "Strings");
        foreach (var directory in Directory.EnumerateDirectories(strings))
        {
            var keys = ReadResourceKeys(Path.Combine(directory, "Resources.resw"))
                .Select(key => key.Replace('.', '/')).ToHashSet(StringComparer.Ordinal);
            foreach (var key in keys)
                for (var separator = key.IndexOf('/'); separator >= 0; separator = key.IndexOf('/', separator + 1))
                    Assert.DoesNotContain(key[..separator], keys,
                        $"PRI resource/scope collision in {directory}: {key[..separator]} and {key}");
        }
    }

    [TestMethod]
    public void LiteralCodeResourceKeysExistInEveryLanguage()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projectRoot = Path.Combine(repositoryRoot, "src", "FolderRewind");
        // Only complete literal arguments are checked; concatenated/dynamic keys are excluded.
        var resourceCallPattern = new Regex(
            "(?:I18n\\.(?:GetString|Format)|(?:resources|resourceLoader)\\.GetString)\\(\\s*\"(?<key>[^\"]+)\"\\s*[,)]",
            RegexOptions.CultureInvariant);
        var references = Directory.EnumerateFiles(projectRoot, "*.cs", SearchOption.AllDirectories)
            .Where(IsSourceFile)
            .SelectMany(path => resourceCallPattern.Matches(File.ReadAllText(path))
                .Select(match => (path, key: match.Groups["key"].Value)))
            .ToArray();

        foreach (var languageDirectory in Directory.EnumerateDirectories(Path.Combine(projectRoot, "Strings")))
        {
            var resourcePath = Path.Combine(languageDirectory, "Resources.resw");
            var keys = ReadResourceKeys(resourcePath).ToHashSet(StringComparer.Ordinal);
            var missingKeys = references
                .Where(reference => !keys.Contains(reference.key.Replace('/', '.')))
                .Select(reference => $"{Path.GetRelativePath(repositoryRoot, reference.path)}: {reference.key}")
                .Distinct()
                .ToArray();

            Assert.HasCount(0, missingKeys,
                $"Missing resources in {resourcePath}:{Environment.NewLine}{string.Join(Environment.NewLine, missingKeys)}");
        }
    }

    [TestMethod]
    public void UserDisplayFormatterUsesCurrentCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            var value = new DateTime(2026, 9, 2, 17, 8, 9);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var englishDate = UserDisplayFormatter.Date(value);
            var englishDateTime = UserDisplayFormatter.LongDateTime(value);
            var englishNumber = UserDisplayFormatter.Number(12345.5, 1);
            var englishPersisted = UserDisplayFormatter.PersistedLocalDateTime(
                "2026/09/02 17:08",
                "yyyy/MM/dd HH:mm");

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("zh-CN");
            var chineseDate = UserDisplayFormatter.Date(value);
            var chineseDateTime = UserDisplayFormatter.LongDateTime(value);
            var chineseNumber = UserDisplayFormatter.Number(12345.5, 1);
            var chinesePersisted = UserDisplayFormatter.PersistedLocalDateTime(
                "2026/09/02 17:08",
                "yyyy/MM/dd HH:mm");

            Assert.AreEqual(value.ToString("d", CultureInfo.GetCultureInfo("en-US")), englishDate);
            Assert.AreEqual(value.ToString("G", CultureInfo.GetCultureInfo("en-US")), englishDateTime);
            Assert.AreEqual(12345.5.ToString("N1", CultureInfo.GetCultureInfo("en-US")), englishNumber);
            Assert.AreEqual(value.ToString("g", CultureInfo.GetCultureInfo("en-US")), englishPersisted);
            Assert.AreEqual(value.ToString("d", CultureInfo.GetCultureInfo("zh-CN")), chineseDate);
            Assert.AreEqual(value.ToString("G", CultureInfo.GetCultureInfo("zh-CN")), chineseDateTime);
            Assert.AreEqual(12345.5.ToString("N1", CultureInfo.GetCultureInfo("zh-CN")), chineseNumber);
            Assert.AreEqual(value.ToString("g", CultureInfo.GetCultureInfo("zh-CN")), chinesePersisted);
            Assert.AreNotEqual(englishDate, chineseDate);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [TestMethod]
    [DataRow("zh-CN", "Never backed up")]
    [DataRow("en-US", "从未备份")]
    public void SourceBackupSummaryPrefersReceiptAndLocalizesLegacyFallback(string language, string oldNeverBackedUp)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        var originalCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try
        {
            var resources = XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "FolderRewind", "Strings", language, "Resources.resw"));
            string Text(string key) => resources.Root!.Elements("data").Single(el => (string?)el.Attribute("name") == key).Element("value")!.Value;
            var finished = new DateTimeOffset(2026, 12, 1, 13, 34, 15, TimeSpan.Zero);
            var summary = Text("BackupReceipt_Summary");

            Assert.AreEqual(string.Format(culture, summary, Text("BackupReceipt_Completed"), finished.LocalDateTime.ToString("G", culture)),
                UserDisplayFormatter.SourceBackupSummary("Completed", finished, oldNeverBackedUp, Text));
            Assert.AreEqual(string.Format(culture, summary, Text("BackupReceipt_Failed"), finished.LocalDateTime.ToString("G", culture)),
                UserDisplayFormatter.SourceBackupSummary("Failed", finished, "2026/11/28 08:00", Text));
            Assert.AreEqual(string.Format(culture, summary, Text("BackupReceipt_Completed"), new DateTime(2026, 11, 28, 8, 0, 0).ToString("g", culture)),
                UserDisplayFormatter.SourceBackupSummary(null, null, "2026/11/28 08:00", Text));
            Assert.AreEqual(Text("FolderManager_NeverBackedUp"),
                UserDisplayFormatter.SourceBackupSummary(null, null, oldNeverBackedUp, Text));
            Assert.AreEqual(Text("FolderManager_NeverBackedUp"),
                UserDisplayFormatter.SourceBackupSummary(null, null, null, Text));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [TestMethod]
    public void XamlDoesNotContainHardCodedChineseUiAttributes()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projectRoot = Path.Combine(repositoryRoot, "src", "FolderRewind");
        var visibleTextPattern = new Regex(
            "(?:Content|Text|Header|PlaceholderText|Title|Description|AutomationProperties\\.(?:Name|HelpText))=\"[^\"]*\\p{IsCJKUnifiedIdeographs}",
            RegexOptions.CultureInvariant);

        var violations = Directory.EnumerateFiles(projectRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (path, line, lineNumber: index + 1)))
            .Where(item => visibleTextPattern.IsMatch(item.line))
            .Select(item => $"{Path.GetRelativePath(repositoryRoot, item.path)}:{item.lineNumber}: {item.line.Trim()}")
            .ToArray();

        Assert.HasCount(0, violations, string.Join(Environment.NewLine, violations));
    }

    private static string[] ReadResourceKeys(string path)
    {
        var keys = XDocument.Load(path)
            .Root!
            .Elements("data")
            .Select(element => (string?)element.Attribute("name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToArray();
        Assert.AreEqual(keys.Length, keys.Distinct(StringComparer.Ordinal).Count(), $"Duplicate resource key in {path}");
        return keys;
    }

    private static bool IsSourceFile(string path) =>
        !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "FolderRewind.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the FolderRewind repository root.");
    }
}
