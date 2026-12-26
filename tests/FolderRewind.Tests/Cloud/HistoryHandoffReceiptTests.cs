using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using System.Collections.Immutable;

namespace FolderRewind.Tests;

[TestClass]
public sealed class HistoryHandoffReceiptTests
{
    [TestMethod]
    public void ReceiptRoundTripsOnlyAtItsCanonicalKey()
    {
        var receipt = Create();
        var bytes = HistoryHandoffReceiptCodec.Encode(receipt);
        var read = HistoryHandoffReceiptCodec.Decode(bytes, receipt.ConfigId, receipt.SourceId, receipt.BranchId, receipt.ReceiptId);
        Assert.AreEqual(receipt.RepresentationId, read.RepresentationId);
        CollectionAssert.AreEqual(bytes, HistoryHandoffReceiptCodec.Encode(read));
        Assert.EndsWith($"/{receipt.SourceId}/{receipt.BranchId}/{receipt.ReceiptId:N}.json", HistoryHandoffReceiptCodec.Key(receipt));
        Assert.ThrowsExactly<InvalidDataException>(() => HistoryHandoffReceiptCodec.Decode(bytes, receipt.ConfigId, SourceId.New(), receipt.BranchId, receipt.ReceiptId));
        Assert.ThrowsExactly<InvalidDataException>(() => HistoryHandoffReceiptCodec.Decode([.. bytes, (byte)' '], receipt.ConfigId, receipt.SourceId, receipt.BranchId, receipt.ReceiptId));
    }

    [TestMethod]
    public void ReceiptRejectsPrivateDevicePathsAndUndeclaredEnvironmentData()
    {
        var receipt = Create();
        Assert.ThrowsExactly<InvalidDataException>(() => HistoryHandoffReceiptCodec.Encode(receipt with { DeviceAlias = @"C:\Users\fixture" }));
        Assert.ThrowsExactly<InvalidDataException>(() => HistoryHandoffReceiptCodec.Encode(receipt with
            { Observations = receipt.Observations.Add("account.name", "fixture") }));
        Assert.ThrowsExactly<InvalidDataException>(() => HistoryHandoffReceiptCodec.Encode(receipt with
            { Observations = receipt.Observations.Add("minecraft.modpack", @"D:\private") }));
    }

    private static HistoryHandoffReceipt Create() => new(1, Guid.NewGuid(), new HistoryConfigId(Guid.NewGuid().ToString("N")),
        SourceId.New(), BranchId.New(), BranchUpdateId.New(), CheckpointId.New(), VersionId.New(), RepresentationId.New(),
        Guid.NewGuid(), "Player A", DateTimeOffset.UtcNow, ImmutableSortedDictionary<string, string>.Empty.Add("minecraft.dataVersion", "4671"));
}
