using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TradingFlow.PaperExperiment;

public sealed record RunSpec(string DecisionHash, DateTimeOffset Entry, DateTimeOffset Exit,
    IReadOnlyList<string> Symbols, decimal PerSymbolUsd, string ExpectedAccountId, string StateDirectory);

internal sealed record ReviewFile(string DecisionPath, string DecisionFileSha256, string DecisionHash,
    string PaperAccountSha256, string LocalPaperProfile, decimal PerSymbolUsd, decimal TotalUsd);

internal sealed record PreparedRun(RunSpec Spec, string KeyId, string SecretKey);

internal static class RunReview
{
    // Verify both the selected review file and the original published decision bytes before reading any credentials.
    internal static PreparedRun Load(string path, string expectedSha, byte[]? pinnedDecisionBytes = null)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Use an absolute review file path.");
        var review = JsonSerializer.Deserialize<ReviewFile>(ReadPinned(path, expectedSha))
            ?? throw new InvalidDataException("Empty paper experiment review.");
        if (review.PerSymbolUsd != 2000m || review.TotalUsd != 10000m)
            throw new InvalidDataException("The reviewed paper budget is $2,000 per stock and $10,000 total.");
        var decisionBytes = pinnedDecisionBytes ?? ReadPinned(review.DecisionPath, review.DecisionFileSha256);
        if (!ShaMatches(decisionBytes, review.DecisionFileSha256))
            throw new InvalidDataException("The original decision snapshot differs from the reviewed SHA-256.");
        using var archive = JsonDocument.Parse(decisionBytes);
        var envelope = archive.RootElement;
        var decision = envelope.GetProperty("decision");
        if (!string.Equals(envelope.GetProperty("sha256").GetString(), review.DecisionHash, StringComparison.Ordinal)
            || decision.GetProperty("rule").GetProperty("version").GetString() != "sector-five-v1")
            throw new InvalidDataException("The model decision identity differs from the reviewed experiment.");
        var entry = decision.GetProperty("entry").GetDateTimeOffset();
        var exit = decision.GetProperty("exit").GetDateTimeOffset();
        var published = decision.GetProperty("published_at_utc").GetDateTimeOffset();
        if (published >= entry || entry >= exit) throw new InvalidDataException("Invalid frozen trading sessions.");
        var picks = decision.GetProperty("picks");
        var symbols = decision.GetProperty("lists").GetProperty("sector").EnumerateArray()
            .Select(id => picks.GetProperty(id.GetString()!).GetProperty("ticker").GetString() ?? "")
            .ToArray();
        if (symbols.Length != 5 || symbols.Distinct(StringComparer.Ordinal).Count() != 5 ||
            symbols.Any(s => !Regex.IsMatch(s, "^[A-Z][A-Z0-9.-]{0,9}$", RegexOptions.CultureInvariant)))
            throw new InvalidDataException("Expected five distinct sector-list stock symbols.");

        // Use only the explicitly selected local TradingFlow paper-test profile. Never search for secret files.
        if (!Path.IsPathFullyQualified(review.LocalPaperProfile))
            throw new InvalidDataException("Give an absolute paper profile path.");
        using var profile = JsonDocument.Parse(File.ReadAllBytes(review.LocalPaperProfile),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var alpaca = profile.RootElement.GetProperty("Alpaca");
        var account = alpaca.GetProperty("ExpectedAccountId").GetString() ?? "";
        var key = Environment.GetEnvironmentVariable("ALPACA_KEY_ID") ?? alpaca.GetProperty("KeyId").GetString();
        var secret = Environment.GetEnvironmentVariable("ALPACA_SECRET_KEY") ?? alpaca.GetProperty("SecretKey").GetString();
        if (!Guid.TryParse(account, out var uuid) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret) ||
            !ShaMatches(Encoding.UTF8.GetBytes(uuid.ToString("D")), review.PaperAccountSha256))
            throw new InvalidDataException("The selected paper credentials or approved account binding are unavailable.");
        var spec = new RunSpec(review.DecisionHash, entry, exit, symbols, review.PerSymbolUsd, uuid.ToString("D"),
            Path.Combine(Path.GetDirectoryName(path)!, "state"));
        return new PreparedRun(spec, key, secret);
    }

    // Hash the bytes actually parsed to prevent a changed source from silently supplying different orders.
    internal static byte[] ReadPinned(string file, string digest)
    {
        if (!Path.IsPathFullyQualified(file)) throw new InvalidDataException("Expected an absolute file path.");
        var bytes = File.ReadAllBytes(file);
        if (!ShaMatches(bytes, digest)) throw new InvalidDataException("A reviewed file SHA-256 does not match.");
        return bytes;
    }

    internal static bool ShaMatches(byte[] bytes, string expected) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expected, StringComparison.OrdinalIgnoreCase);
}
