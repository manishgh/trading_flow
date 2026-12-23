using System.Globalization;
using System.Text.Json;
using TradingFlow.Domain.Execution;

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

    public IReadOnlySet<string> GetOwnedSymbols()
    {
        var doc = Load();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sleeve in doc.Sleeves.Values)
        {
            foreach (var lot in sleeve.Lots)
            {
                if (!String.IsNullOrWhiteSpace(lot.Symbol))
                    set.Add(lot.Symbol.Trim().ToUpperInvariant());
            }
        }
        return set;
    }

    public IReadOnlySet<string> GetKnownBrokerOrderIds()
    {
        var doc = Load();
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sleeve in doc.Sleeves.Values)
        {
            foreach (var order in sleeve.Orders)
            {
                if (!String.IsNullOrWhiteSpace(order.BrokerOrderId))
                    set.Add(order.BrokerOrderId.Trim());
            }
        }
        return set;
    }

    public static string BuildSleeveOrderPrefix(string cohort)
    {
        var tag = cohort.Equals("sp500", StringComparison.OrdinalIgnoreCase)
            ? "SP5"
            : cohort.Equals("midcap_liquid", StringComparison.OrdinalIgnoreCase)
                ? "MID"
                : new string(cohort.Where(Char.IsLetterOrDigit).Take(3).ToArray()).ToUpperInvariant();
        return $"TFCOH-{tag}-";
    }

    public static bool IsCohortOrderId(string? clientOrderId) =>
        !String.IsNullOrWhiteSpace(clientOrderId) &&
        clientOrderId.StartsWith("TFCOH-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a deterministic Alpaca client_order_id (&lt;= 48 chars) unique per
    /// (cohort, sessionDate, symbol, side, sequence) so restarts never duplicate orders.
    /// </summary>
    public static string BuildClientOrderId(string cohort, DateOnly sessionDate, string symbol, string side, int sequence = 0)
    {
        var prefix = BuildSleeveOrderPrefix(cohort);
        var cleanSym = new string(symbol.ToUpperInvariant().Where(c => Char.IsLetterOrDigit(c) || c == '.').ToArray());
        var sideChar = side.Equals("buy", StringComparison.OrdinalIgnoreCase) ? "B" :
            side.Equals("stop", StringComparison.OrdinalIgnoreCase) ? "P" : "S";
        var id = String.Format(
            CultureInfo.InvariantCulture,
            "{0}{1:yyyyMMdd}-{2}-{3}{4}",
            prefix,
            sessionDate,
            cleanSym,
            sideChar,
            sequence);
        return id.Length <= 48 ? id : id[..48];
    }
}

/// <summary>Exposes ML CohortPaper-owned symbols and orders to technical execution gates for bidirectional isolation.</summary>
public sealed class CohortPaperIsolatedSleeveLedger(CohortPaperStateStore store) : IIsolatedSleeveSymbolLedger
{
    public IReadOnlySet<string> GetOwnedSymbols() => store.GetOwnedSymbols();

    public bool IsIsolatedOrder(string? brokerOrderId, string? clientOrderId) =>
        CohortPaperStateStore.IsCohortOrderId(clientOrderId) ||
        (!String.IsNullOrWhiteSpace(brokerOrderId) && store.GetKnownBrokerOrderIds().Contains(brokerOrderId.Trim()));
}
