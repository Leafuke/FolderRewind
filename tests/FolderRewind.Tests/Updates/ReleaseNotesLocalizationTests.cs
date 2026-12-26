using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class ReleaseNotesLocalizationTests
{
    [TestMethod]
    [DataRow("\n", "## English")]
    [DataRow("\r\n", "## English")]
    [DataRow("\n", "---")]
    [DataRow("\r\n", "---")]
    public void SelectsOnlyTheRequestedLanguage(string lineEnding, string separator)
    {
        var body = string.Join(lineEnding, "本次更新", "修复问题", separator, "This update", "Fixes");
        Assert.AreEqual("本次更新\n修复问题", ReleaseNotesLocalization.Select(body, true));
        Assert.AreEqual("This update\nFixes", ReleaseNotesLocalization.Select(body, false));
    }

    [TestMethod]
    [DataRow("## English\nThis update", "This update")]
    [DataRow("本次更新", "本次更新")]
    [DataRow("本次更新\n---", "本次更新")]
    [DataRow("", "")]
    public void BothLanguagesCanReadSingleLanguageNotes(string body, string expected)
    {
        Assert.AreEqual(expected, ReleaseNotesLocalization.Select(body, true));
        Assert.AreEqual(expected, ReleaseNotesLocalization.Select(body, false));
    }

    [TestMethod]
    public void ExplicitHeadingTakesPrecedenceOverHorizontalRule()
    {
        var body = "本次更新\n---\n修复问题\n## English\nFixes";
        Assert.AreEqual("本次更新\n---\n修复问题", ReleaseNotesLocalization.Select(body, true));
        Assert.AreEqual("Fixes", ReleaseNotesLocalization.Select(body, false));
    }
}
