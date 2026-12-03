using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.PaperExperiment;

namespace TradingFlow.Tests;

public sealed class PaperExperimentReviewTests
{
    // A validated receipt can route only the five sector symbols, even when the control contains another stock.
    [Fact]
    public void Review_binds_account_budget_selection_and_original_bytes()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var dir = temp.FullName;
            var uid = Guid.NewGuid().ToString();
            var profile = Path.Combine(dir, "test-profile.json");
            File.WriteAllText(profile, JsonSerializer.Serialize(new { Alpaca = new { KeyId = "test", SecretKey = "test", ExpectedAccountId = uid } }));
            var source = Path.Combine(dir, "decision.json");
            const string decisionHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            var names = new[] { "A", "B", "C", "D", "E", "F" };
            File.WriteAllText(source, JsonSerializer.Serialize(new { sha256 = decisionHash, decision = new {
                entry = "2026-11-30T14:30:00Z", exit = "2026-12-14T14:30:00Z", published_at_utc = "2026-11-29T18:00:00Z",
                rule = new { version = "sector-five-v1" }, picks = names.ToDictionary(s => s, s => new { ticker = s }),
                lists = new { sector = names[..5], unfiltered = names[1..] }
            }}));
            var file = Path.Combine(dir, "run.json");
            var review = new ReviewFile(source, Digest(File.ReadAllBytes(source)), decisionHash,
                Digest(Encoding.UTF8.GetBytes(uid)), profile, 2000, 10000);
            File.WriteAllText(file, JsonSerializer.Serialize(review));
            var pin = Digest(File.ReadAllBytes(file));
            var loaded = RunReview.Load(file, pin);
            Assert.Equal(names[..5], loaded.Spec.Symbols);
            Assert.Equal(2000m, loaded.Spec.PerSymbolUsd);
            Assert.Throws<InvalidDataException>(() => RunReview.Load(file, new string('0', 64)));
            File.AppendAllText(source, " ");
            Assert.Throws<InvalidDataException>(() => RunReview.Load(file, pin));
            File.WriteAllText(file, JsonSerializer.Serialize(review with { TotalUsd = 20000 }));
            Assert.Throws<InvalidDataException>(() => RunReview.Load(file, Digest(File.ReadAllBytes(file))));
        }
        finally { temp.Delete(true); }
    }

    // Use the same byte-level SHA-256 representation the registration script writes to the Windows task.
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
