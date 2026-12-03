using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;

// Separate from strict byte comparison: original reports and original semantic hashes are never rewritten.
internal static class StructuredComparison
{
    internal static async Task<int> RunAsync(string oldPath, string currentPath, string output)
    {
        var old = JsonNode.Parse(await File.ReadAllTextAsync(oldPath))!;
        var current = JsonNode.Parse(await File.ReadAllTextAsync(currentPath))!;
        var left = old["Cases"]!.AsArray().ToDictionary(item => item!["Name"]!.GetValue<string>());
        var right = current["Cases"]!.AsArray().ToDictionary(item => item!["Name"]!.GetValue<string>());
        var cases = new List<object>();
        var provenance = old["BuildLabel"]!.GetValue<string>() == "git:60f5f0f12fa113170dd1897267cfc714793765d3" &&
            old["ProbeSourceSha256"]!.GetValue<string>() == current["ProbeSourceSha256"]!.GetValue<string>() &&
            old["BacktestingSha256"]!.GetValue<string>() != current["BacktestingSha256"]!.GetValue<string>() &&
            old["CatalogBinding"]!["OriginalSha256"]!.GetValue<string>() == current["CatalogBinding"]!["OriginalSha256"]!.GetValue<string>();
        var all = provenance && left.Keys.Order().SequenceEqual(right.Keys.Order());
        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var b)) { all = false; continue; }
            var a = pair.Value!;
            var x = Normalize(a["OutcomeEvidence"]!); var y = Normalize(b!["OutcomeEvidence"]!);
            var structuredEqual = EvidenceCanonicalJson.ComputeSha256(x) == EvidenceCanonicalJson.ComputeSha256(y);
            var inputsEqual = a["InputSha256"]!.GetValue<string>() == b["InputSha256"]!.GetValue<string>();
            var strictEqual = a["OutcomeSha256"]!.GetValue<string>() == b["OutcomeSha256"]!.GetValue<string>();
            var oldSemantics = await ReadOriginalSemanticsAsync(a);
            var currentSemantics = await ReadOriginalSemanticsAsync(b);
            var semantics = new List<object>();
            var semanticEqual = oldSemantics.Keys.Order().SequenceEqual(currentSemantics.Keys.Order());
            foreach (var entry in oldSemantics)
            {
                if (!currentSemantics.TryGetValue(entry.Key, out var latter)) { semanticEqual = false; continue; }
                using var oldDocument = JsonDocument.Parse(entry.Value.Json);
                using var newDocument = JsonDocument.Parse(latter.Json);
                var first = oldDocument.RootElement.GetProperty("semantic");
                var second = newDocument.RootElement.GetProperty("semantic");
                var oldVerified = Hash(first.GetRawText()) == entry.Value.Hash;
                var currentVerified = Hash(second.GetRawText()) == latter.Hash;
                var differences = new List<Difference>();
                Diff(first, second, "$", differences);
                var onlyMaps = differences.All(difference => difference.Kind == "object_property_order" &&
                    difference.Path is "$.marketState.completedBarsByTimeframe" or "$.marketState.requiredWarmupBarsByTimeframe");
                var sameValues = JsonNode.DeepEquals(Normalize(JsonNode.Parse(first.GetRawText())!), Normalize(JsonNode.Parse(second.GetRawText())!));
                var passed = oldVerified && currentVerified && onlyMaps && sameValues;
                semanticEqual &= passed;
                semantics.Add(new { Key = entry.Key, OldHash = entry.Value.Hash, CurrentHash = latter.Hash,
                    OldOriginalSerializedHashVerified = oldVerified, CurrentOriginalSerializedHashVerified = currentVerified,
                    SameActualSemanticValues = sameValues, DifferencesOnlyTwoTimeframeMapOrders = onlyMaps,
                    Differences = differences });
            }
            var equivalent = inputsEqual && structuredEqual && semanticEqual;
            all &= equivalent;
            cases.Add(new { Name = pair.Key, MatchingInputBytesAndActualReads = inputsEqual, StrictOutcomeHashEqual = strictEqual,
                EveryStructuredDecisionAndEconomicValueEqual = structuredEqual, OriginalSemanticAuditVerified = semanticEqual,
                Equivalent = equivalent, SemanticAudits = semantics });
        }
        var report = new { SchemaVersion = 1, Scope = "separate_structured_decision_and_economic_equivalence",
            OldReportSha256 = RetainedRawSlice.HashFile(oldPath), CurrentReportSha256 = RetainedRawSlice.HashFile(currentPath),
            VerifierAssemblySha256 = RetainedRawSlice.HashFile(typeof(StructuredComparison).Assembly.Location),
            Normalization = "Parse embedded evidenceJson/CanonicalDecisionJson, compare every JSON value and ordered array; recorded SemanticDecisionSha256 is independently verified from each original publication and compared separately. Only the two timeframe-map object orders may explain unequal raw semantic hashes.",
            Provenance = provenance, AllEquivalent = all, Cases = cases };
        await RetainedRawSlice.WriteNewAsync(output, report);
        Console.WriteLine(JsonSerializer.Serialize(new { Output = output, AllEquivalent = all, Cases = cases.Count }));
        return all ? 0 : 1;
    }

    private sealed record Semantic(string Hash, string Json);
    private static async Task<Dictionary<string, Semantic>> ReadOriginalSemanticsAsync(JsonNode item)
    {
        var result = new Dictionary<string, Semantic>(StringComparer.Ordinal);
        if (item["ResultPath"] is JsonValue pathValue)
        {
            var path = pathValue.GetValue<string>();
            var published = JsonSerializer.Deserialize<BacktestResult>(await File.ReadAllTextAsync(path))!;
            var manifest = await BacktestArtifactIntegrity.VerifyManifestAsync(published.ArtifactManifestPath!);
            var root = Path.GetDirectoryName(published.ArtifactManifestPath!)!;
            await foreach (var observation in CandidateAuditReader.ReadAsync(root, manifest))
                if (observation.Transition is { } transition && transition.Source == "strategy_decision_kernel")
                    result.Add(observation.Candidate.Symbol + "|" + observation.Candidate.SetupKey + "|" + transition.Sequence,
                        new(transition.SemanticDecisionSha256, transition.EvidenceJson));
        }
        else
        {
            var decision = item["OutcomeEvidence"]!["Decision"]!;
            result.Add("kernel", new(decision["SemanticDecisionSha256"]!.GetValue<string>(), decision["CanonicalDecisionJson"]!.GetValue<string>()));
        }
        return result;
    }

    private static JsonNode Normalize(JsonNode node)
    {
        if (node is JsonObject value)
        {
            var result = new JsonObject();
            foreach (var pair in value.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (pair.Key.Equals("SemanticDecisionSha256", StringComparison.OrdinalIgnoreCase))
                { result[pair.Key] = "independently-verified-original-semantic-hash"; continue; }
                var child = pair.Value;
                if (child is JsonValue text && (pair.Key.Equals("evidenceJson", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.Equals("CanonicalDecisionJson", StringComparison.OrdinalIgnoreCase)) && text.TryGetValue<string>(out var serialized))
                    child = JsonNode.Parse(serialized);
                result[pair.Key] = child is null ? null : Normalize(child);
            }
            return result;
        }
        if (node is JsonArray array)
        {
            var result = new JsonArray();
            foreach (var child in array) result.Add(child is null ? null : Normalize(child));
            return result;
        }
        return node.DeepClone();
    }

    private sealed record Difference(string Kind, string Path, string Old, string Current);
    private static void Diff(JsonElement a, JsonElement b, string path, List<Difference> differences)
    {
        if (a.ValueKind != b.ValueKind) { differences.Add(new("type", path, a.GetRawText(), b.GetRawText())); return; }
        if (a.ValueKind == JsonValueKind.Object)
        {
            var oldNames = a.EnumerateObject().Select(property => property.Name).ToArray();
            var newNames = b.EnumerateObject().Select(property => property.Name).ToArray();
            if (!oldNames.SequenceEqual(newNames)) differences.Add(new("object_property_order", path,
                JsonSerializer.Serialize(oldNames), JsonSerializer.Serialize(newNames)));
            foreach (var name in oldNames.Union(newNames, StringComparer.Ordinal))
            {
                if (!a.TryGetProperty(name, out var oldValue) || !b.TryGetProperty(name, out var newValue))
                { differences.Add(new("missing_property", path + "." + name, a.GetRawText(), b.GetRawText())); continue; }
                Diff(oldValue, newValue, path + "." + name, differences);
            }
        }
        else if (a.ValueKind == JsonValueKind.Array)
        {
            if (a.GetArrayLength() != b.GetArrayLength()) differences.Add(new("array_length", path, a.GetArrayLength().ToString(), b.GetArrayLength().ToString()));
            for (var i = 0; i < Math.Min(a.GetArrayLength(), b.GetArrayLength()); i++) Diff(a[i], b[i], path + "[" + i + "]", differences);
        }
        else if (a.GetRawText() != b.GetRawText()) differences.Add(new("value", path, a.GetRawText(), b.GetRawText()));
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
