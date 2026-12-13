using System.Globalization;
using System.Text.Json;

namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>Atomic durable state store for cohort-owned paper lots and deterministic order idempotency.</summary>
public sealed class CohortPaperStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string statePath;
    private readonly object gate = new();

    public CohortPaperStateStore(string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        statePath = Path.Combine(stateDirectory, "cohort-paper-state.json");
    }

    public CohortPaperStateDocument Load()
    {
        lock (gate)
        {
            if (!File.Exists(statePath))
            {
                return new CohortPaperStateDocument();
            }

            var raw = File.ReadAllText(statePath);
            var parsed = JsonSerializer.Deserialize<CohortPaperStateDocument>(raw, JsonOptions)
                ?? throw new InvalidDataException($"Cohort paper state file is unreadable: {statePath}");
            parsed.Sleeves = new Dictionary<string, CohortSleeveState>(parsed.Sleeves, StringComparer.OrdinalIgnoreCase);
            return parsed;
        }
    }

    public void Save(CohortPaperStateDocument document)
    {
        lock (gate)
        {
            document.UpdatedAtUtc = DateTimeOffset.UtcNow;
            var json = JsonSerializer.Serialize(document, JsonOptions);
            var temp = $"{statePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, statePath, overwrite: true);
        }
    }

    /// <summary>
    /// Builds a deterministic Alpaca client_order_id (&lt;= 48 chars) unique per
    /// (cohort, sessionDate, symbol, side, sequence) so restarts never duplicate orders.
    /// </summary>
    public static string BuildClientOrderId(string cohort, DateOnly sessionDate, string symbol, string side, int sequence = 0)
    {
        var tag = cohort.Equals("sp500", StringComparison.OrdinalIgnoreCase)
            ? "SP5"
            : cohort.Equals("midcap_liquid", StringComparison.OrdinalIgnoreCase)
                ? "MID"
                : new string(cohort.Where(Char.IsLetterOrDigit).Take(3).ToArray()).ToUpperInvariant();
        var cleanSym = new string(symbol.ToUpperInvariant().Where(c => Char.IsLetterOrDigit(c) || c == '.').ToArray());
        var sideChar = side.Equals("buy", StringComparison.OrdinalIgnoreCase) ? "B" : "S";
        var id = String.Format(
            CultureInfo.InvariantCulture,
            "TFCOH-{0}-{1:yyyyMMdd}-{2}-{3}{4}",
            tag,
            sessionDate,
            cleanSym,
            sideChar,
            sequence);
        return id.Length <= 48 ? id : id[..48];
    }
}
