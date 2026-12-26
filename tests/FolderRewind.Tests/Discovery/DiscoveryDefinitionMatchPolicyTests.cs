using FolderRewind.Services.Discovery;

namespace FolderRewind.Tests;

[TestClass]
public sealed class DiscoveryDefinitionMatchPolicyTests
{
    [TestMethod]
    public void DefinitionMatchingIgnoresProviderCaseButPreservesDefinitionCase()
    {
        Assert.IsTrue(DiscoveryDefinitionMatchPolicy.Matches(
            "COM.Example.Provider",
            "game-id",
            "com.example.provider",
            "game-id"));
        Assert.IsFalse(DiscoveryDefinitionMatchPolicy.Matches(
            "com.example.provider",
            "GAME-ID",
            "com.example.provider",
            "game-id"));
        Assert.IsFalse(DiscoveryDefinitionMatchPolicy.Matches(
            string.Empty,
            "game-id",
            "com.example.provider",
            "game-id"));
    }
}
