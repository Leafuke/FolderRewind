using System.Text.Json;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.Activation;
using FolderRewind.Plugin.Runtime.Operations;

namespace FolderRewind.Plugin.Runtime.Tests;

public sealed partial class PluginRuntimeManagerTests
{
    [TestMethod]
    public async Task ToolDirectoryListsOnlyExplicitEntriesAndRunsTheChosenOwnerOnDemand()
    {
        var runtime = new PluginRuntimeManager();
        var directory = new PluginToolCommands(runtime);
        var label = new LocalizedText("Inspect", new Dictionary<string, string>());
        var presentation = new PluginToolPresentation(label, label);
        var schema = Json("{}");
        async Task<DirectoryCommands> Enable(PluginId id)
        {
            var capability = new DirectoryCommands([
                new(new(id, "inspect"), "Inspect", schema) { Tool = presentation },
                new(new(id, "shortcut"), "Shortcut", schema) { DefaultHotkey = "Ctrl+I" }]);
            var plugin = new FakePlugin(ctx => { ctx.RegisterCapability<IPluginCommandCapability>(capability); return PluginActivationResult.Empty; });
            var manifest = new PluginManifestContract(id, "1.0.0", new(3, 24), "fixture.dll", "Fixture", label, label,
                [], "settings.json", [], [PluginCapabilityKind.PluginCommand], [], [], [], false);
            Assert.IsTrue((await runtime.ActivateAsync(Candidate(id, plugin, new FakeStore()) with { Manifest = manifest })).Success);
            return capability;
        }

        Assert.IsEmpty(directory.List(PluginOneId));
        var first = await Enable(PluginOneId);
        var second = await Enable(PluginTwoId);
        var chosen = directory.List(PluginTwoId).Single();
        Assert.AreEqual(PluginOneId, directory.List(PluginOneId).Single().Id.PluginId);
        Assert.AreEqual("inspect", chosen.Id.CommandId);
        Assert.AreEqual(0, second.Runs);
        Assert.IsNull(await directory.TryRunAsync(chosen with { Id = new(PluginTwoId, "shortcut") }, default));
        Assert.IsNull(await directory.TryRunAsync(chosen with { Version = "0.9.0" }, default));
        Assert.AreEqual(OperationOutcome.Success, (await directory.TryRunAsync(chosen, default))!.Outcome);
        Assert.AreEqual(1, second.Runs);
        Assert.AreEqual(0, first.Runs);
        Assert.IsTrue((await runtime.DeactivateAsync(PluginTwoId)).Success);
        Assert.IsEmpty(directory.List(PluginTwoId));
        Assert.IsNull(await directory.TryRunAsync(chosen, default));
    }

    private sealed class DirectoryCommands(IReadOnlyList<PluginCommandDescriptor> commands) : IPluginCommandCapability
    {
        public IReadOnlyList<PluginCommandDescriptor> Commands => commands;
        public int Runs { get; private set; }

        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandRequest request, PluginInvocationContext context)
        {
            Assert.IsEmpty(request.Arguments);
            Runs++;
            return ValueTask.FromResult(new PluginCommandResult(OperationOutcome.Success, new Dictionary<string, JsonElement>(), []));
        }
    }
}
