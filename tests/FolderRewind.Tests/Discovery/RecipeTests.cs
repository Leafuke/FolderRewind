using FolderRewind.Recipes;
using FolderRewind.Services;
using System.Text;

namespace FolderRewind.Tests;

[TestClass]
public sealed class RecipeTests
{
    private static RecipePackage Example()
    {
        var definition = new DiscoveryDefinition
        {
            Id = "example", Version = "1.0.0", Name = "Example",
            Rules = [new DiscoveryRule { Role = "save", Root = "manual", Path = "users/*", Include = ["*.sav"] }]
        };
        return new RecipePackage
        {
            Format = RecipeCodec.Format,
            Definitions = [definition],
            Recipe = new Recipe
            {
                Id = "save-files", Name = "Save files", Version = "1.1.0",
                Outputs = [new RecipeOutput
                {
                    Id = "world", Name = "World",
                    Groups = [new RecipeGroup
                    {
                        Id = "saves", Name = "Saves", ProviderId = "recipe", Role = "save",
                        DefinitionId = definition.Id, DefinitionVersion = definition.Version
                    }]
                }]
            }
        };
    }

    [TestMethod]
    public void PortablePackageRoundTripsAndLimitsSelectionToOneAccount()
    {
        var bytes = RecipeCodec.Write(Example());
        var decoded = RecipeCodec.Read(bytes);
        CollectionAssert.AreEqual(bytes, RecipeCodec.Write(decoded));
        var include = decoded.Definitions.Single().Rules.Single().Include;
        var selection = RecipeComposition.Partition(decoded.Recipe!.Outputs.Single(),
        [
            new("saves", "A", Path.GetFullPath("users/A"), include),
            new("saves", "B", Path.GetFullPath("users/B"), include, false)
        ]).Single();
        Assert.IsTrue(selection.Ready);
        Assert.AreEqual("A", selection.Key);
        var scope = BackupSourceScopePatternSet.Compile(selection.Matches.Single().Include);
        CollectionAssert.AreEqual(new[] { "slot.sav" }, new[] { "settings.ini", "slot.sav", "nested/other.sav" }.Where(scope.IsMatch).ToArray());
    }

    [TestMethod]
    [DataRow("users/*", "../private")]
    [DataRow("users/*", "C:/data")]
    [DataRow("users/*", "{Documnts}/files")]
    [DataRow("*.sav", "a/../b")]
    [DataRow("\"role\": \"save\"", "\"role\": \"save\", \"reserved\": true")]
    [DataRow("\"name\": \"World\"", "\"name\": \"World\", \"name\": \"alt\"")]
    [DataRow("\"definitionVersion\": \"1.0.0\"", "\"definitionVersion\": \"2.0.0\"")]
    public void InvalidFilesNeverCreateDefaultProjects(string part, string replacement)
    {
        var bytes = Encoding.UTF8.GetString(RecipeCodec.Write(Example())).Replace(part, replacement);
        Assert.Throws<InvalidDataException>(() => RecipeCodec.Read(Encoding.UTF8.GetBytes(bytes)));
    }

    [TestMethod]
    public void MissingRequiredGroupAndScopeExpansionBlockCreation()
    {
        var output = Example().Recipe!.Outputs[0];
        Assert.IsFalse(RecipeComposition.Partition(output, []).Single().Ready);
        var path = Path.GetFullPath("project");
        Assert.IsTrue(RecipeComposition.Partition(output, [new("saves", "A", path, ["*.sav"]),
            new("saves", "A", path, [])]).Single().NeedsReview);
    }

    [TestMethod]
    public void OrganizationChangesNumberOfIndependentOutputs()
    {
        var output = Example().Recipe!.Outputs[0];
        RecipeMatch[] resources = [new("saves","A",Path.GetFullPath("one"),[]),
            new("saves","B",Path.GetFullPath("two"),[]), new("saves","A",Path.GetFullPath("three"),[])];
        Assert.HasCount(2, RecipeComposition.Partition(output, resources));
        Assert.HasCount(1, RecipeComposition.Partition(output with { Organization = "aggregate" }, resources));
        Assert.HasCount(3, RecipeComposition.Partition(output with { Organization = "resource" }, resources));
    }

    [TestMethod]
    public void SelectiveUpdatePreservesCustomRetentionAndFlagsCleanup()
    {
        var baseline = new RecipePolicy { KeepCount = 20, CompressionLevel = 5 };
        var local = baseline with { KeepCount = 50 };
        var next = baseline with { KeepCount = 10, CompressionLevel = 3 };
        var edits = RecipeSync.Changes(baseline, local, next).ToArray();
        Assert.IsTrue(edits.Single(x => x.Field == PolicyField.Retention).RequiresConsent);
        var merged = RecipeSync.Merge(local, next, edits.Where(x => !x.Customized).Select(x => x.Field));
        Assert.AreEqual(50, merged.KeepCount);
        Assert.AreEqual(3, merged.CompressionLevel);
        Assert.IsTrue(RecipeSync.Changes(baseline, baseline with { KeepCount = 0 }, next)
            .Single(x => x.Field == PolicyField.Retention).RequiresConsent);
    }

    [TestMethod]
    public void OmittedOptionalFieldsUsePortableDefaults()
    {
        var package = RecipeCodec.Read("""
            {"format":"FolderRewind.Recipe/1","recipe":{"id":"notes","version":"1.0.0","name":"Notes",
             "outputs":[{"id":"main","name":"Notes","groups":[{"id":"files","name":"Files"}]}]}}
            """u8.ToArray());
        var output = package.Recipe!.Outputs.Single();
        Assert.AreEqual("history", output.Storage);
        Assert.AreEqual("manual", output.Groups[0].ProviderId);
        Assert.IsTrue(output.Groups[0].Required);
    }

    [TestMethod]
    public void SameRootScopesKeepIndependentChoicesAndStableProjectIdentity()
    {
        var output = Example().Recipe!.Outputs.Single() with { Organization = "resource" };
        var saves = new RecipeMatch("saves", "A", Path.GetFullPath("account"), ["*.sav"]);
        var prefs = saves with { Include = ["settings.ini"] };
        Assert.AreNotEqual(RecipeComposition.MatchKey(output.Id, saves), RecipeComposition.MatchKey(output.Id, prefs));
        Assert.AreEqual(RecipeComposition.Partition(output, [saves]).Single().Key,
            RecipeComposition.Partition(output, [prefs]).Single().Key);
        Assert.HasCount(2, RecipeComposition.Partition(output, [saves, prefs]).Single().Matches);
    }

    [TestMethod]
    public void DefinitionOrderDoesNotChangePackageIdentityOrModifyTheEditor()
    {
        var package = Example();
        var def = package.Definitions.First() with { Id = "another" };
        package.Definitions.Add(def);
        var groups = package.Recipe!.Outputs.First().Groups;
        groups.Add(groups.First() with { Id = "prefs", DefinitionId = def.Id });
        var before = RecipeCodec.Write(package);
        Assert.AreEqual("example", package.Definitions.First().Id);
        package.Definitions.Reverse();
        CollectionAssert.AreEqual(before, RecipeCodec.Write(package));
        groups.Reverse();
        CollectionAssert.AreNotEqual(before, RecipeCodec.Write(package));
    }

    [TestMethod]
    public void RetiredOrMissingBodyRejected()
    {
        Assert.Throws<InvalidDataException>(() => RecipeCodec.Read("""{"format":"FolderRewind.Recipe/1"}"""u8.ToArray()));
        Assert.Throws<InvalidDataException>(() => RecipeCodec.Read("[]"u8.ToArray()));
        Assert.Throws<InvalidDataException>(() => RecipeCodec.Read("""{"Magic":"FolderRewindBackupPreset","SchemaVersion":"2.0"}"""u8.ToArray()));
    }
}
