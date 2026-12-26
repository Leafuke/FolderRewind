using FolderRewind.Recipes;

namespace FolderRewind.Tests;

[TestClass]
public sealed class DiscoveryRuleEngineTests
{
    private string _root = null!;

    [TestInitialize]
    public void Initialize() => _root = Directory.CreateTempSubdirectory("DiscoveryRules-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    private static DiscoveryDefinition Definition(params DiscoveryRule[] rules) =>
        new() { Id = "game", Name = "Game", Version = "1.0.0", Rules = [.. rules] };

    [TestMethod]
    public void InferenceRedactsTheMachineAccountAndMatchesAnotherDeviceWithoutExpandingInclude()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "A", "Game", "Profiles", "123456789")).FullName;
        File.WriteAllText(Path.Combine(source, "level.dat"), "");
        var target = Directory.CreateDirectory(Path.Combine(_root, "B", "Game", "Profiles", "other")).FullName;
        File.WriteAllText(Path.Combine(target, "level.dat"), "");
        Directory.CreateDirectory(Path.Combine(_root, "B", "Game", "Profiles", "unused"));
        var rule = DiscoveryRuleEngine.Infer(source, "save", ["*.sav"],
            new Dictionary<string, string> { ["documents"] = Path.Combine(_root, "A") }, default);

        Assert.AreEqual("documents", rule.Root);
        Assert.AreEqual("Game/Profiles/*", rule.Path);
        Assert.AreEqual("level.dat", rule.Markers.Single());
        var portable = RecipeCodec.Write(RecipeCodec.DefinitionPackage(Definition(rule)));
        Assert.IsFalse(System.Text.Encoding.UTF8.GetString(portable).Contains("123456789"));
        var scan = DiscoveryRuleEngine.Resolve(RecipeCodec.Read(portable).Definitions,
            _ => [new RuleLocation(Path.Combine(_root, "B"), "other-profile")], default);

        var hit = scan.Hits.Single();
        Assert.AreEqual(target, hit.Path);
        Assert.AreEqual("*.sav", hit.Rule.Include.Single());
        Assert.IsTrue(hit.RequiresReview);
    }

    [TestMethod]
    public void UnknownRootStaysManualAndOfflineProcessIsReported()
    {
        var inferred = DiscoveryRuleEngine.Infer(_root, "data", [], new Dictionary<string, string>(), default);
        Assert.AreEqual("manual", inferred.Root);
        Assert.IsEmpty(inferred.Path);
        var process = inferred with { Root = "process", Hint = "example.exe", Path = "Saves" };
        var scan = DiscoveryRuleEngine.Resolve([Definition(inferred, process)],
            rule => rule.Root == "manual" ? [new RuleLocation(_root, "chosen")] : [], default);
        Assert.AreEqual(_root, scan.Hits.Single().Path);
        Assert.AreEqual(RuleIssue.NoRoot, scan.Diagnostics.Single().Issue);
    }

    [TestMethod]
    public void ManuallyLocatingAnOfflineProcessStillChecksPathAndMarkersAndNeedsReview()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "Saves")).FullName;
        var def = Definition(new DiscoveryRule
        {
            Root = "process", Role = "save", Hint = "example.exe", Path = "Saves",
            Markers = ["profile.json"], Include = ["*.sav"]
        });
        RuleScan Scan() => DiscoveryRuleEngine.Resolve([def], _ => [new(_root, "manual", ManualOverride: true)], default);
        Assert.IsEmpty(Scan().Hits);
        File.WriteAllText(Path.Combine(target, "profile.json"), "");
        var hit = Scan().Hits.Single();
        Assert.AreEqual(target, hit.Path);
        Assert.IsTrue(hit.RequiresReview);
        Assert.AreEqual("*.sav", hit.Rule.Include.Single());
    }

    [TestMethod]
    public void InvalidExpressionsDoNotEvenInvokeALocator()
    {
        foreach (var path in new[] { "../outside", @"C:\Absolute", "$unknown/game", "%unknown%/game", "**/saves", "s*/saves" })
        {
            var rule = new DiscoveryRule { Root = "manual", Role = "save", Path = path };
            var result = DiscoveryRuleEngine.Resolve([Definition(rule)], _ => throw new AssertFailedException(), default);
            Assert.AreEqual(RuleIssue.Invalid, result.Diagnostics.Single().Issue, path);
            Assert.IsEmpty(result.Hits);
        }
    }

    [TestMethod]
    public void MarkerGlobsAreConjunctiveAndOnlyInspectDirectFiles()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        File.WriteAllText(Path.Combine(first, "save.001"), "");
        File.WriteAllText(Path.Combine(first, "profile.json"), "");
        var nested = Directory.CreateDirectory(Path.Combine(_root, "second", "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "profile.json"), "");
        File.WriteAllText(Path.Combine(_root, "second", "save.002"), "");
        var def = Definition(new DiscoveryRule { Root = "manual", Role = "save", Path = "*", Markers = ["save.???", "profile.json"] });
        var scan = DiscoveryRuleEngine.Resolve([def], _ => [new(_root, "test")], default);
        Assert.AreEqual(first, scan.Hits.Single().Path);
    }

    [TestMethod]
    public void BudgetAndCancellationStopBeforeFurtherEnumeration()
    {
        Directory.CreateDirectory(Path.Combine(_root, "one"));
        Directory.CreateDirectory(Path.Combine(_root, "two"));
        var def = Definition(new DiscoveryRule { Root = "manual", Role = "save", Path = "*" });
        var result = DiscoveryRuleEngine.Resolve([def], _ => [new(_root, "test")], default, hitLimit: 1);
        Assert.HasCount(1, result.Hits);
        Assert.IsTrue(result.Diagnostics.Any(item => item.Issue == RuleIssue.Truncated));
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsExactly<OperationCanceledException>(() => DiscoveryRuleEngine.Resolve([def], _ =>
        {
            cancel.Cancel();
            return [new(_root, "test")];
        }, cancel.Token));
    }
}
