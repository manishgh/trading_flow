using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingFlow.Domain.Research;

internal sealed record EconomicCatalogBinding(string Path, string OriginalSha256, string UsedSha256,
    string PriorReaderFieldsSha256, bool UsedPriorSchemaProjection, IReadOnlyDictionary<string, int> IntendedWarmupSessions)
{
    public string? OriginalSnapshotPath { get; init; }
    public int OriginalSchemaVersion { get; init; }
    public int UsedSchemaVersion { get; init; }
    // Only the old process receives a private schema adaptation. Current execution keeps the original research/warmup metadata.
    internal static EconomicCatalogBinding Create(string root, bool priorBuild)
    {
        var originalPath = System.IO.Path.Combine(root, "configs", "strategy-catalog.json");
        var bytes = File.ReadAllBytes(originalPath);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var projected = JsonNode.Parse(bytes)!.AsObject();
        var originalSchema = projected["schemaVersion"]!.GetValue<int>();
        var warmup = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in projected["strategies"]!.AsArray().OfType<JsonObject>())
        {
            if (item["research"] is JsonObject metadata && metadata["warmupSessions"] is JsonValue value)
                warmup.Add(System.IO.Path.GetFileName(item["sourcePath"]!.GetValue<string>()), value.GetValue<int>());
            item.Remove("research");
        }
        projected["schemaVersion"] = 1;
        var canonical = JsonSerializer.SerializeToElement(projected);
        var knownFieldsHash = EvidenceCanonicalJson.ComputeSha256(canonical);
        if (!priorBuild) return new(originalPath, hash, hash, knownFieldsHash, false, warmup)
        { OriginalSchemaVersion = originalSchema, UsedSchemaVersion = originalSchema };
        var folder = System.IO.Path.Combine(root, ".tmp", "economic-old-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, "catalog.json");
        var originalSnapshot = System.IO.Path.Combine(folder, "original-catalog.json");
        File.WriteAllBytes(originalSnapshot, bytes);
        var compatibleBytes = JsonSerializer.SerializeToUtf8Bytes(projected);
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        { output.Write(compatibleBytes); output.Flush(true); }
        using var verified = JsonDocument.Parse(File.ReadAllBytes(path));
        if (EvidenceCanonicalJson.ComputeSha256(verified.RootElement) != knownFieldsHash)
            throw new InvalidDataException("Prior-reader catalog projection changed fields other than unsupported research metadata.");
        return new(path, hash, Convert.ToHexStringLower(SHA256.HashData(compatibleBytes)), knownFieldsHash, true, warmup)
        { OriginalSnapshotPath = originalSnapshot, OriginalSchemaVersion = originalSchema, UsedSchemaVersion = 1 };
    }
}
