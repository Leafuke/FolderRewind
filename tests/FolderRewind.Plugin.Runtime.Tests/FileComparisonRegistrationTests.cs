using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Plugin.Runtime.Tests;

public sealed partial class PluginRuntimeManagerTests
{
    [TestMethod]
    public async Task ComparisonProvidersCanShareCoreKindButCannotMismatchManifestIdentityOrApi()
    {
        var kind = new ConfigKindRef(new("folderrewind.core"), "default");
        var name = new LocalizedText("Text", new Dictionary<string, string>());
        var manager = new PluginRuntimeManager();
        foreach (var id in new[] { PluginOneId, new PluginId("com.test.second-compare") })
        {
            var provider = new ComparisonCapability();
            var plugin = new FakePlugin(context => { context.RegisterCapability<IFileComparisonCapability>(provider); return PluginActivationResult.Empty; });
            var manifest = new PluginManifestContract(id, "1.0.0", new(3, 26), "fixture.dll", "Fixture", name, name, [],
                "settings.json", [], [PluginCapabilityKind.FileComparison], [], [], [], false)
                { FileComparisonProviders = [new("text", name, [kind])] };
            var candidate = Candidate(id, plugin, new FakeStore()) with { Manifest = manifest };
            foreach (var invalid in new[] { manifest with { RequiredApi = new(3, 25) }, manifest with { Capabilities = [] },
                manifest with { FileComparisonProviders = [new("different", name, [kind])] } })
                Assert.IsFalse((await manager.ActivateAsync(candidate with { Manifest = invalid })).Success);
            Assert.IsTrue((await manager.ActivateAsync(candidate)).Success);
            using var lease = manager.TryAcquire<IFileComparisonCapability>(id, capability => capability.ProviderId == "text");
            Assert.IsNotNull(lease);
        }
    }

    private sealed class ComparisonCapability : IFileComparisonCapability
    {
        public string ProviderId => "text";
        public ValueTask<FileComparisonResult?> CompareAsync(FileComparisonRequest request, PluginInvocationContext context)
            => ValueTask.FromResult<FileComparisonResult?>(null);
    }
}
