using FolderRewind.Models;
using FolderRewind.Recipes;
using System.Text.Json;

namespace FolderRewind.Tests;

[TestClass]
public sealed class DiscoveryTrackingTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void MigratesIndependentSwitchesOnlyOnceBeforePluginDefaultsAreWritten(bool sibling, bool instance)
    {
        var settings = new DiscoveryTrackingSettings();
        var legacy = new Dictionary<string, JsonElement>
        {
            ["AutoDiscoverSaves"] = JsonSerializer.SerializeToElement(sibling),
            ["AutoCreateConfigs"] = JsonSerializer.SerializeToElement(instance)
        };
        Assert.IsTrue(settings.Initialize(false, true, legacy));
        Assert.IsTrue(settings.UpgradeNoticePending);
        settings.UpgradeNoticePending = false;
        var restored = settings.Copy();
        legacy.Clear();
        Assert.IsFalse(restored.Initialize(false, true, legacy));
        Assert.IsFalse(restored.UpgradeNoticePending);
        Assert.AreEqual(sibling ? DiscoveryTrackingMode.Notify : DiscoveryTrackingMode.Fixed, restored.ExistingResources);
        Assert.AreEqual(instance ? DiscoveryTrackingMode.Notify : DiscoveryTrackingMode.Fixed, restored.NewInstances);
    }

    [TestMethod]
    public void NewAndUnboundInstallationsNeverAssumeAutomaticAccess()
    {
        foreach (var isNew in new[] { true, false })
        {
            var settings = new DiscoveryTrackingSettings();
            settings.Initialize(isNew, false, null);
            Assert.AreEqual(DiscoveryTrackingMode.Notify, settings.ForProject("unbound"));
            Assert.AreEqual(DiscoveryTrackingMode.Notify, settings.NewInstances);
            Assert.IsFalse(settings.UpgradeNoticePending);
        }
        var existing = new DiscoveryTrackingSettings();
        existing.Initialize(false, true, null);
        Assert.AreEqual(DiscoveryTrackingMode.Notify, existing.ExistingResources);
        Assert.AreEqual(DiscoveryTrackingMode.Fixed, existing.NewInstances);
    }

    [TestMethod]
    public void ExclusionsAndGrantedAccessAreDeviceLocal()
    {
        var settings = new DiscoveryTrackingSettings { ExistingResources = DiscoveryTrackingMode.Automatic };
        settings.ProjectModes["game"] = DiscoveryTrackingMode.Automatic;
        settings.ProjectModes["fixed"] = DiscoveryTrackingMode.Fixed;
        var id = new DiscoverySetIdentity { ProviderId = "test", DefinitionId = "Game", SetId = "instance" };
        settings.Exclude(@"C:\Game\Saves\B");
        settings.ForgetInstance(id);
        var copy = settings.Copy();
        Assert.IsTrue(copy.WasDeleted(id));
        Assert.IsTrue(copy.WasExcluded("c:/game/saves/B/"));
        Assert.IsFalse(copy.WasExcluded("c:/game/saves/C"));
        var transferred = copy.ForTransfer();
        Assert.IsFalse(transferred.WasDeleted(id));
        Assert.IsFalse(transferred.WasExcluded("c:/game/saves/B/"));
        Assert.AreEqual(DiscoveryTrackingMode.Notify, transferred.ForProject("game"));
        Assert.AreEqual(DiscoveryTrackingMode.Fixed, transferred.ForProject("fixed"));
    }

    [TestMethod]
    public void NewResourcePartitionInKnownInstanceUsesProjectConsentAndDeletionSurvivesTheLastProject()
    {
        var settings = new DiscoveryTrackingSettings { NewInstances = DiscoveryTrackingMode.Fixed };
        settings.ProjectModes["one"] = DiscoveryTrackingMode.Automatic;
        var a = new RecipeMatch("worlds", "one", @"C:\saves\A", []);
        var b = a with { Path = @"C:\saves\B" };
        var c = a with { Path = @"C:\saves\C" };
        var instance = new RecipeInstance
        {
            Name = "Game", PackageDigest = "package",
            Bindings = [new RecipeBinding("world", "a", RecipeBindingStatus.Created, "one")
                { Resources = [new BoundResource("worlds", "one", a.Path, [], "source")] }],
            Exclusions = [RecipeComposition.MatchKey("world", b)]
        };
        var state = new RecipeState { Instances = [instance] };
        Assert.IsFalse(RecipeTrackingPolicy.IsNew(instance, "world", a));
        Assert.IsFalse(RecipeTrackingPolicy.IsNew(instance, "world", b));
        Assert.IsTrue(RecipeTrackingPolicy.IsNew(instance, "world", c));
        Assert.AreEqual(DiscoveryTrackingMode.Automatic, RecipeTrackingPolicy.Mode(settings, instance, "world", "one", "c"));
        Assert.AreEqual(DiscoveryTrackingMode.Fixed, RecipeTrackingPolicy.Mode(settings, instance, "world", "two", "c"));
        var detached = RecipeTrackingPolicy.Detach(state, "one").Instances.Single();
        Assert.AreEqual(RecipeBindingStatus.Created, instance.Bindings.Single().Status);
        Assert.AreEqual(RecipeBindingStatus.Detached, detached.Bindings.Single().Status);
        Assert.AreNotEqual(instance.Revision, detached.Revision);
        settings.NewInstances = DiscoveryTrackingMode.Automatic;
        Assert.AreEqual(DiscoveryTrackingMode.Fixed, RecipeTrackingPolicy.Mode(settings, detached, "world", "one", "c"));
        Assert.AreEqual(DiscoveryTrackingMode.Fixed, RecipeTrackingPolicy.Mode(settings, detached, "world", "two", "new"));
    }
}
