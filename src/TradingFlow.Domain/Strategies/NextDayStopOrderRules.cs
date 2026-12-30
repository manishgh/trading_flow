using TradingFlow.Domain.Market;

namespace TradingFlow.Domain.Strategies;

/// <summary>
/// The plan of a signal that is entered on the next day by a stop order beyond the signal day's range, and how the position would be closed. Either half
/// is closed at one average and the rest at another, or all of it at a distance above the 10-day average. The averages are those of the evening.
/// The daily backtest fills such an order and closes the position by these rules; paper and live runs refuse a strategy that has this plan.
/// </summary>
public sealed record NextDayStopOrderRules(
    int TicksBeyondRange,
    string? HalfAt = null,
    string? RestAt = null,
    decimal? SellAllAtrAboveSma10 = null,
    decimal? TrailEma10AfterR = null,
    // Smallest distance of the first target in multiples of the risk. Omitted when null, so that existing strategies keep their identity.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinFirstTargetR = null)
{
    public const string Ema10 = "ema10";
    public const string Sma10 = "sma10";
    // A longest holding time of this many hours or more (over a year) means that there is none; the setting cannot be left out.
    private const decimal NoTimeLimitHours = 10_000m;
    /// <summary>The smallest price step of US stocks above one dollar.</summary>
    public const decimal Tick = 0.01m;

    /// <summary>Refuses a plan that is incomplete or does not fit the strategy.</summary>
    public void Validate(StrategyDefinition strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        const string name = "execution.next_day_stop_order";
        if (strategy.Timeframe != "1d" || strategy.Execution.Timeframe != "1d" || strategy.Direction is not ("long" or "short"))
            throw new InvalidOperationException($"{name} needs daily candles and one direction, long or short.");
        if (!strategy.ExitRules.HasProtectiveStop || strategy.ExitRules.HasProfitTarget)
            throw new InvalidOperationException($"{name} needs a protective stop and profit_target_mode: none, because it has its own targets.");
        if (HasOtherExit(strategy.ExitRules)) throw new InvalidOperationException($"{name} closes the position by its own rules; switch off every other rule for selling, because it would not be followed.");
        if (TicksBeyondRange is < 1 or > 100) throw new InvalidOperationException($"{name}.ticks_beyond_range must be 1 to 100.");
        var isHalves = HalfAt is Ema10 or Sma10 && RestAt is Ema10 or Sma10 && HalfAt != RestAt;
        if (isHalves == SellAllAtrAboveSma10 is not null || !isHalves && (HalfAt ?? RestAt) is not null)
            throw new InvalidOperationException($"{name} needs either half_at and rest_at ({Ema10} and {Sma10}) or sell_all_atr_above_sma10.");
        if (SellAllAtrAboveSma10 is <= 0m || TrailEma10AfterR is <= 0m || MinFirstTargetR is <= 0m) throw new InvalidOperationException($"{name} needs distances above zero.");
        if (strategy.Direction == "short" && (SellAllAtrAboveSma10 ?? TrailEma10AfterR) is not null)
            throw new InvalidOperationException($"{name}.sell_all_atr_above_sma10 and trail_ema10_after_r are for long positions.");
    }

    // Whether the settings name a sale by time, trend, news, earnings or a moved stop. Such a position has only its stop and the targets above.
    private static bool HasOtherExit(ExitRules exit) => exit.MaxHoldHours < NoTimeLimitHours || exit != exit with
    {
        EnableAtrTrailingStop = false, BreakevenActivationR = null, MaxHoldBars = null, StaleTradeMaxHoldBars = null, ExitBeforeEarningsClose = false, ExitOnAdverseNewsReversal = false,
        ExitOnCloseBelowEma20 = false, ExitOnCloseBelowVwap = false, EnableConfirmedVwapExit = false, ExitOnMacdHistogramNegative = false, ExitOnLogPriceFade = false,
        ExitOnSma10NearSma20 = false, ExitOnSma10CrossBelowSma20 = false, ExitShortOnSma10CrossAboveSma20 = false, ExitOnEma10CrossBelowEma20 = false,
        ExitOnRsi2Above = null, ExitOnCloseAboveSma5 = false, ExitOnCloseBelowSma5 = false, ExitOnCloseBelowSma50 = false,
        ContinuationProtection = null, ExitOnEntryFactorAtOrBelow = null, ExitWhenOffList = false
    };

    /// <summary>The price of the stop order: above the day's high to buy, below its low to sell short. A price between two cents goes to the outer one.</summary>
    public decimal EntryPrice(bool isShort, OhlcvBar day) => isShort ? Math.Floor(day.Low / Tick) * Tick - TicksBeyondRange * Tick : Math.Ceiling(day.High / Tick) * Tick + TicksBeyondRange * Tick;

    /// <summary>
    /// Whether the SEC's Rule 201 would already limit short sales when the price reaches the order: 10% below the last close or lower. A short sale is
    /// then allowed only above the best buying price, so the order may stay unfilled.
    /// </summary>
    public static bool IsShortSaleLimited(decimal entry, decimal lastClose) => entry <= lastClose * 0.9m;

    /// <summary>The day's price that the order lies beyond: the lowest for a short sale, the highest for a purchase.</summary>
    public static decimal Edge(bool isShort, OhlcvBar day) => isShort ? day.Low : day.High;

    /// <summary>By how much a day's prices were changed since its order was saved, after a split or dividend. A difference below one cent is the rounding of the order.</summary>
    public decimal PriceFactor(bool isShort, OhlcvBar day, decimal entry)
    {
        var (now, then) = (Edge(isShort, day), entry + (isShort ? TicksBeyondRange : -TicksBeyondRange) * Tick);
        return Math.Abs(now - then) < Tick ? 1m : now / then;
    }

    /// <summary>How far the target that is reached first, the nearer one, is from the entry, as a multiple of the distance between entry and stop; zero without such a distance.</summary>
    public static decimal NearestTargetR(decimal entry, decimal stop, (decimal First, decimal Last) targets) =>
        entry == stop ? 0m : Math.Min(Math.Abs(targets.First - entry), Math.Abs(targets.Last - entry)) / Math.Abs(entry - stop);

    /// <summary>The first and the last target with the evening's averages; null when an average is missing.</summary>
    public (decimal First, decimal Last)? Targets(decimal? ema10, decimal? sma10, decimal atr)
    {
        if (ema10 is not { } fast || sma10 is not { } slow) return null;
        if (SellAllAtrAboveSma10 is { } distance) return (slow + distance * atr, slow + distance * atr);
        return HalfAt == Ema10 ? (fast, slow) : (slow, fast);
    }
}
