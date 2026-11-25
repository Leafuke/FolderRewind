using System.Text.Json.Nodes;
using FolderRewind.Interop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FolderRewind.Tests.KnotLink;

[TestClass]
public sealed class MinecraftInteropReceiptTests
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fr-interop-test-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Clean() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private static JsonObject Intent(string target = "world") => new() { ["targetRef"] = target, ["kind"] = "backup" };
    private static JsonObject Snapshot(string id) => new() { ["operationId"] = id, ["kind"] = "backup", ["state"] = "queued", ["rev"] = 1L };

    [TestMethod]
    public void ConcurrentSameIntentOwnsOneSlotAndReopensAsUnresolved()
    {
        var id = Guid.NewGuid().ToString("D");
        string domain;
        using (var store = new MinecraftReceipts(_directory,capacity:1))
        {
            domain = store.DomainId;
            int owners = 0;
            Parallel.For(0, 12, _ =>
            {
                var reservation = store.Reserve(id,Intent(),() => Snapshot(id));
                if (reservation.New) Interlocked.Increment(ref owners);
            });
            Assert.AreEqual(1,owners);
            Assert.ThrowsExactly<InteropError>(() => store.Reserve(id,Intent("another"),() => Snapshot(id)));
            Assert.ThrowsExactly<InteropError>(() => store.Reserve("other",Intent(),() => Snapshot("other")));
        }
        using var reopened = new MinecraftReceipts(_directory);
        Assert.AreEqual(domain,reopened.DomainId);
        Assert.AreEqual("unresolved",reopened.Get(id).Required("state"));
        Assert.IsFalse(reopened.Reserve(id,Intent(),() => throw new Exception("must not be dispatched")).New);
    }

    [TestMethod]
    public void RetentionNeverEvictsActiveWorkAndDoesNotReviseCommittedResult()
    {
        var clock = new Clock();
        using var store = new MinecraftReceipts(_directory,clock,2);
        store.Reserve("active",Intent(),() => Snapshot("active"));
        store.Reserve("done",Intent(),() => Snapshot("done"));
        store.Change("done",s => { s["state"]="finished"; s["result"]=new JsonObject { ["outcome"]="succeeded" }; });
        Assert.ThrowsExactly<InvalidOperationException>(() => store.Change("done",s => s["result"]!["outcome"]="failed"));
        clock.Now = clock.Now.AddHours(23);
        Assert.ThrowsExactly<InteropError>(() => store.Reserve("new",Intent(),() => Snapshot("new")));
        clock.Now = clock.Now.AddHours(2);
        Assert.IsTrue(store.Reserve("new",Intent(),() => Snapshot("new")).New);
        Assert.AreEqual("queued",store.Get("active").Required("state"));
        Assert.ThrowsExactly<InteropError>(() => store.Get("done"));
    }

    [TestMethod]
    public void RestartPreservesTheDiskDecisionAndRejectsConflictingAcknowledgements()
    {
        var id = Guid.NewGuid().ToString("D");
        var ack = new JsonObject { ["operationId"] = id, ["stepId"] = Guid.NewGuid().ToString("D"),
            ["sessionId"] = Guid.NewGuid().ToString("D"), ["verb"] = "ack", ["outcome"] = "released" };
        using (var first = new MinecraftReceipts(_directory))
        {
            first.Reserve(id,Intent(),() => new JsonObject { ["operationId"] = id, ["kind"] = "restore",
                ["state"] = "running", ["rev"] = 1L, ["disk"] = "committed", ["reopen"] = "eligible" });
            first.Change(id,s => s["phase"] = "postAction",ack);
        }
        using var restarted = new MinecraftReceipts(_directory);
        var recovered = restarted.PriorAck(id,ack)!;
        Assert.AreEqual("committed",recovered.Required("disk"));
        Assert.AreEqual("blocked",recovered.Required("reopen"));
        Assert.AreEqual("unresolved",recovered.Required("state"));
        ack["outcome"] = "failed";
        Assert.ThrowsExactly<InteropError>(() => restarted.PriorAck(id,ack));
    }

    [TestMethod]
    public void SharedWireExamplesRoundTripWithoutBrokerDelimiters()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Fixtures","MinecraftInteropV3","wire.json")))!;
        foreach (var message in fixture["messages"]!.AsArray().Select(x => x!.AsObject()))
        {
            var wire = MinecraftWire.Encode(message);
            Assert.DoesNotContain("&",wire);
            Assert.IsTrue(JsonNode.DeepEquals(message,MinecraftWire.Parse(wire)));
        }
        foreach (var item in fixture["strings"]!.AsArray())
        {
            var message = new JsonObject { ["value"] = item?.DeepClone() };
            Assert.IsTrue(JsonNode.DeepEquals(message,MinecraftWire.Parse(MinecraftWire.Encode(message))));
        }
        foreach (var invalid in fixture["invalid"]!.AsArray())
            Assert.ThrowsExactly<InteropError>(() => MinecraftWire.Parse(invalid!.GetValue<string>()));
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
