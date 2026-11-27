namespace LeanOrbComparison;

public sealed record Candle(string Symbol, DateTimeOffset TimeUtc, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume)
{ public DateTimeOffset EndUtc => TimeUtc.AddMinutes(5); }
public sealed record TradingSession(DateOnly Date, DateTimeOffset OpenUtc, DateTimeOffset CloseUtc)
{ public DateTimeOffset DeadlineUtc => CloseUtc.AddMinutes(-5); }
public sealed record OrbSettings(decimal Capital = 10000m, decimal RiskPct = 1m, decimal PositionPct = 25m, int Slots = 4,
    decimal SlippageBps = 10m, decimal ParticipationPct = 5m, decimal FixedBuy = 1m, decimal FixedSell = 1m,
    decimal SecRate = 0.0000278m, decimal TafPerShare = 0.000166m, decimal TafCap = 8.30m);
public sealed record Signal(string Symbol, DateOnly Session, DateTimeOffset AtUtc, bool Long, decimal Reference, decimal Stop,
    decimal RangeHigh, decimal RangeLow, decimal Tick);
public sealed record FeeParts(decimal Fixed, decimal Sec, decimal Taf)
{ public decimal Total => Decimal.Round(Fixed + Sec + Taf, 6, MidpointRounding.ToEven); }
public sealed record PolicyFill(string ParentId, string Symbol, DateOnly Session, DateTimeOffset SignalTimeUtc,
    DateTimeOffset FillBarStartUtc, DateTimeOffset FillTimeUtc, bool Buy, bool Entry, int Quantity, decimal Price, FeeParts Fees,
    string Reason, int FillNumber, decimal Cash, int PositionQuantity, decimal Equity);
public sealed record PolicyOrder(string Key, string ParentId, string Symbol, bool Buy, bool Entry, int Quantity);
public sealed record PolicyEvent(DateOnly Session, string Symbol, DateTimeOffset TimeUtc, string Event, string Reason,
    string? ParentId = null, bool? Long = null, int Quantity = 0, decimal? Price = null, decimal? Stop = null, decimal? Target = null);
public sealed record SessionState(DateOnly Session, decimal Cash, decimal Equity, decimal TotalFees, int OpenPositions, int PendingParents, bool Comparable);
public sealed record PolicyStep(IReadOnlyList<PolicyOrder> Orders, IReadOnlyList<PolicyFill> Fills, IReadOnlyList<string> CancelKeys, IReadOnlyList<PolicyEvent> Events);

public sealed class FeeSchedule(OrbSettings settings)
{
    private readonly Dictionary<string, (bool Charged, decimal Taf)> parents = new(StringComparer.Ordinal);

    /// <summary>Charges fixed costs once per parent role and regulatory charges on actual sell shares, with a parent-wide TAF cap.</summary>
    public FeeParts Charge(string orderKey, bool buy, int quantity, decimal price)
    {
        var prior = parents.GetValueOrDefault(orderKey);
        var taf = buy ? 0 : Math.Min(quantity * settings.TafPerShare, Math.Max(0, settings.TafCap - prior.Taf));
        var result = new FeeParts(prior.Charged ? 0 : buy ? settings.FixedBuy : settings.FixedSell,
            buy ? 0 : quantity * price * settings.SecRate, taf);
        parents[orderKey] = (true, prior.Taf + taf);
        return result;
    }
}
