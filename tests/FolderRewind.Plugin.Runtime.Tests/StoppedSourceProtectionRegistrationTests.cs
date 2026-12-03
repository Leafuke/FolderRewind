using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;

namespace FolderRewind.Plugin.Runtime.Tests;

public sealed partial class PluginRuntimeManagerTests
{
    [TestMethod]
    public async Task StoppedSourceProtectionRequiresApi319AndMatchingOwnedDeclaration()
    {
        var kind = new ConfigKindRef(new(PluginOneId.Value), "world");
        var undeclared = new ConfigKindRef(kind.OwnerId, "another-kind");
        var foreign = new ConfigKindRef(new(PluginTwoId.Value), "world");
        var label = new LocalizedText("World", new Dictionary<string, string>());
        foreach (var (minor, declaresCapability, registeredKinds, expected) in new (int, bool, ConfigKindRef[], bool)[]
        {
            (19, true, [kind], true),
            (18, true, [kind], false),
            (19, true, [undeclared], false),
            (19, true, [foreign], false),
            (19, true, [kind, kind], false),
            (19, true, [], false),
            (19, false, [kind], false),
            (18, false, [], true)
        })
        {
            var manager = new PluginRuntimeManager();
            var plugin = new FakePlugin(context =>
            {
                foreach (var registeredKind in registeredKinds)
                    context.RegisterCapability<IStoppedSourceProtectionCapability>(new StoppedSourceProvider(registeredKind));
                return PluginActivationResult.Empty;
            });
            var capabilities = declaresCapability ? new[] { PluginCapabilityKind.StoppedSourceProtection } : [];
            var manifest = new PluginManifestContract(PluginOneId, "1.0.0", new(3, minor), "fixture.dll", "Fixture", label, label,
                [new(kind, label, label, "", BackupFallbackPolicy.RawWithWarnings, RestoreCoordinationPolicy.Required)],
                "settings.json", [], capabilities, [], [], [], false);

            var result = await manager.ActivateAsync(Candidate(PluginOneId, plugin, new FakeStore()) with { Manifest = manifest });
            Assert.AreEqual(expected, result.Success, $"API 3.{minor}, manifest {declaresCapability}, Kind(s) {string.Join(',', registeredKinds.AsEnumerable())}.");
            using (var lease = manager.TryAcquire<IStoppedSourceProtectionCapability>(PluginOneId, value => value.Kind == kind))
                Assert.AreEqual(expected && declaresCapability, lease is not null);
            if (result.Success) Assert.IsTrue((await manager.DeactivateAsync(PluginOneId)).Success);
        }
    }

    private sealed class StoppedSourceProvider(ConfigKindRef kind) : IStoppedSourceProtectionCapability
    {
        public ConfigKindRef Kind => kind;
        public ValueTask<StoppedSourceProtectionResult> AcquireAsync(StoppedSourceProtectionRequest request, PluginInvocationContext context)
            => throw new NotSupportedException();
    }
}
