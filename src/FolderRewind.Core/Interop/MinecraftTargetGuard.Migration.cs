using System.Text.Json.Nodes;
using FolderRewind.History.Storage;
using FolderRewind.Services;

namespace FolderRewind.Interop;

internal sealed partial class MinecraftTargetGuard
{
    private const string OpenProofSuffix = ".open-target";

    internal static void MigratePrivateGuards(string legacy, string shared)
    {
        var legacyIdentity = WindowsRestoreFileSystem.TryIdentity(legacy);
        if (legacyIdentity is null) return;
        if (!legacyIdentity.Directory) throw new InteropError("target_unverified");
        Directory.CreateDirectory(shared);
        if (legacyIdentity == WindowsRestoreFileSystem.Identity(shared)) return;

        Locked(shared, () => Locked(legacy, () =>
        {
            var records = Directory.GetFiles(legacy, "*.json");
            var names = records.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var proof in Directory.EnumerateFiles(legacy, "*.json" + OpenProofSuffix))
                if (!names.Contains(proof[..^OpenProofSuffix.Length]))
                    throw new InteropError("target_unverified");

            foreach (var path in records)
                MigratePrivateRecord(path, Path.Combine(shared, Path.GetFileName(path)));
        }));
    }

    private static void MigratePrivateRecord(string source, string destination)
    {
        var record = ReadRecord(source, out var roots);
        if (record.Required("product") != "folderrewind") throw new InteropError("target_unverified");
        using var owner = OpenOwner(source);

        var sourceProof = source + OpenProofSuffix;
        var destinationProof = destination + OpenProofSuffix;
        var proof = ReadOptionalRecord(sourceProof);
        var current = ReadOptionalRecord(destination);
        var currentProof = ReadOptionalRecord(destinationProof);
        if (current is not null && !JsonNode.DeepEquals(record, current) ||
            currentProof is not null && (current is null || proof is not null && !JsonNode.DeepEquals(proof, currentProof)))
            throw new InteropError("request_conflict");

        if (proof is not null) VerifyOpenProof(record, roots, proof);
        if (currentProof is not null) VerifyOpenProof(record, roots, currentProof);

        if ((string?)record["access"] == "read")
        {
            // A read reservation has no recoverable write intent once its private owner is gone.
            if (proof is not null || current is not null) throw new InteropError("request_conflict");
            File.Delete(source);
            return;
        }

        // Keep the private exclusion until the shared exclusion and its open proof are durable.
        if (current is null) WriteMigratedRecord(destination, record);
        if (proof is not null)
        {
            if (currentProof is null) WriteMigratedRecord(destinationProof, proof);
            File.Delete(sourceProof);
        }
        File.Delete(source);
    }

    private static JsonObject? ReadOptionalRecord(string path)
    {
        try { return MinecraftWire.Parse(File.ReadAllText(path, MinecraftWire.Utf8)); }
        catch (FileNotFoundException) { return null; }
    }

    private static void VerifyOpenProof(JsonObject record, JsonArray roots, JsonObject proof)
    {
        var identity = proof.Required("object");
        if (roots.Count != 1 || proof.Required("domainId") != record.Required("domainId") ||
            proof.Uuid("operationId") != record.Uuid("operationId") || !string.Equals(proof.Required("root"),
                roots[0]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase) ||
            identity.Length != 50 || identity[16] != '/' || identity[33] != '/' ||
            !identity.Where((_, index) => index is not (16 or 33)).All(Uri.IsHexDigit))
            throw new InteropError("target_unverified");
    }

    private static void WriteMigratedRecord(string path, JsonObject record) =>
        AtomicFileService.Write(path, stream => stream.Write(MinecraftWire.Utf8.GetBytes(MinecraftWire.Encode(record))));
}
