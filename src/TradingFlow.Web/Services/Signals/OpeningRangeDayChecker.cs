using System.Globalization;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>One stock on one day: the state at the newest finished candle, and every breakout of the day as it would be recorded.</summary>
public sealed record OpeningRangeCheck(StockDayCheck Now, IReadOnlyList<(StockDayCheck Signal, OpeningRangeTrade Trade)> Signals, DateTimeOffset? CandleEndUtc);

/// <summary>
/// Reads one day of a stock with the opening-range rules and words the result. The rules and the exits come from <see cref="OpeningRangeDayReplay"/>, so
/// the desk, the signal record and the marks in the chart cannot disagree.
/// </summary>
public static class OpeningRangeDayChecker
{
    // Buying and selling cost one cent of spread per share each, as in the user's test of 2026. The strategy raises its stop far enough to cover it. A backtest also covers its fees,
    // which depend on the number of shares; a signal has none, so its raised stop can be a cent or two nearer to the entry.
    internal const decimal CostPerShare = 0.02m;
    // US stocks above one dollar are quoted in cents.
    private const decimal PriceStep = 0.01m;
    private const int BaselineDays = 20;
    private static readonly TimeSpan Candle = TimeSpan.FromMinutes(5);
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;

    // Reasons that mean missing data, not a rule that was not met.
    private static readonly IReadOnlyDictionary<string, string> MissingData = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["previous_exchange_session_unavailable"] = "The exchange calendar has a gap.",
        ["current_exchange_session_unavailable"] = "The exchange calendar has a gap.",
        ["previous_session_five_minute_coverage_incomplete"] = "Five-minute candles of the day before are missing.",
        ["opening_range_current_session_coverage_incomplete"] = "A five-minute candle of this day is missing.",
        ["opening_range_interval_without_price_setting_trade"] = "A candle of the first 15 minutes is missing.",
        ["opening_range_completed_bar_evidence_invalid"] = "The candles contradict each other.",
        ["opening_range_volume_baseline_unavailable"] = "The usual volume of the first 15 minutes could not be calculated from the 20 trading days before."
    };

    /// <summary>Checks one day with the candles that were finished at a moment.</summary>
    public static OpeningRangeCheck Check(StrategyDefinition strategy, string symbol, StockStrategyEvidenceBatch batch, DateOnly day, DateTimeOffset asOfUtc)
    {
        var sessions = batch.Calendar.Values.Where(session => session.IsTradingDay && session.TradeDate < day).OrderByDescending(session => session.TradeDate).Take(BaselineDays).Reverse().ToArray();
        if (batch.Stocks.GetValueOrDefault(symbol)?.Market is not { } market || !market.BarsByTimeframe.TryGetValue("5m", out var bars) || bars.Count == 0) return Missing("No candles were returned for this stock.");
        if (sessions.Length < BaselineDays || !batch.Calendar.TryGetValue(day, out var session)) return Missing(MissingData["current_exchange_session_unavailable"]);
        var candles = RegularCandles(bars, sessions[^1], asOfUtc).Concat(RegularCandles(bars, session, asOfUtc)).ToArray();
        var open = PreparationCalendarAdapter.Utc(day, session.RegularOpen);
        if (candles.Length == 0 || candles[^1].Timestamp < open) return Missing("No finished candle of this day yet.");
        var context = new IntradayBreakoutContext(batch.Calendar, PriceStep, open)
        {
            OpeningRangeBaselineBars = sessions.SelectMany(earlier => RegularCandles(bars, earlier, asOfUtc).TakeWhile(bar => bar.Timestamp < PreparationCalendarAdapter.Utc(earlier.TradeDate, earlier.RegularOpen).AddMinutes(15))).ToArray()
        };
        var result = OpeningRangeDayReplay.Replay(strategy, candles, market.SnapshotsByTimeframe["5m"], context, open, CostPerShare);
        var end = candles[^1].Timestamp + Candle;
        var today = candles.Where(bar => bar.Timestamp >= open).ToArray();
        var gap = DescribeGap(today, open, PreparationCalendarAdapter.Utc(day, session.RegularClose), asOfUtc);
        var signals = result.Trades.Select(trade => (Describe(strategy, symbol, day, trade), trade)).ToArray();
        return new(DescribeNow(strategy, symbol, day, today, market, result, signals, gap), signals, end);

        OpeningRangeCheck Missing(string reason) => new(new(symbol, day, "missing", "long", [], reason), [], null);
    }

    // Names candles that are missing between the open and the newest one, or, after the close, at the end of the day; without them breakouts and exits may have been missed.
    private static string? DescribeGap(IReadOnlyList<OhlcvBar> today, DateTimeOffset open, DateTimeOffset close, DateTimeOffset asOfUtc)
    {
        var end = today[^1].Timestamp + Candle;
        if (today.Count != (end - open) / Candle) return MissingData["opening_range_current_session_coverage_incomplete"];
        return asOfUtc >= close && end < close - Candle ? $"The five-minute candles after {Clock(end)} New York are missing." : null;
    }

    /// <summary>The time of day in New York, as the text of the desk shows it.</summary>
    internal static string Clock(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, PreparationCalendarAdapter.Exchange).ToString("HH:mm", Text);

    private static IEnumerable<OhlcvBar> RegularCandles(IReadOnlyList<OhlcvBar> bars, MarketSessionSchedule session, DateTimeOffset asOfUtc)
    {
        var (open, close) = (PreparationCalendarAdapter.Utc(session.TradeDate, session.RegularOpen), PreparationCalendarAdapter.Utc(session.TradeDate, session.RegularClose));
        return bars.Where(bar => bar.Timestamp >= open && bar.Timestamp + Candle <= close && bar.Timestamp + Candle <= asOfUtc);
    }

    // A breakout with its lines as they were planned at its close. The target of a backtest starts from the price it really entered at.
    private static StockDayCheck Describe(StrategyDefinition strategy, string symbol, DateOnly day, OpeningRangeTrade trade)
    {
        var signal = trade.Signal;
        var side = signal.Direction == "long" ? 1m : -1m;
        var target = signal.LimitPrice + side * strategy.ExitRules.TargetRMultiple * Math.Abs(signal.LimitPrice - signal.InitialStopPrice);
        var rules = new StrategyRuleCheck[]
        {
            Volume(signal.OpeningRelativeVolume, true), Direction(signal.Direction), Breakout(signal.Direction, signal.BreakoutTriggerPrice!.Value, signal.LimitPrice, true)
        };
        return new(symbol, day, "signal", signal.Direction, rules, null, signal.LimitPrice, signal.LimitPrice, signal.InitialStopPrice, target, null, signal.ActiveAtUtc, EvidenceCanonicalJson.ComputeSha256(signal))
        {
            Detail = $"All rules were met at {Clock(signal.ActiveAtUtc)} New York: entry {Price(signal.LimitPrice)}, stop {Price(signal.InitialStopPrice)}, target {Price(target)}. A backtest enters at the next candle's open."
        };
    }

    // The state at the newest finished candle. A running trade keeps its signal on the desk, with the gap if candles are missing; afterwards the rules for the next breakout are shown.
    private static StockDayCheck DescribeNow(StrategyDefinition strategy, string symbol, DateOnly day, IReadOnlyList<OhlcvBar> today, TickerMarketState market, OpeningRangeDay result,
        IReadOnlyList<(StockDayCheck Signal, OpeningRangeTrade Trade)> signals, string? gap)
    {
        if (signals.Count > 0 && signals[^1].Trade.ExitAtUtc is null) return signals[^1].Signal with { Missing = gap };
        var ended = String.Join(" ", signals.Select(item => $"The {item.Trade.Signal.Direction} breakout of {Clock(item.Trade.Signal.ActiveAtUtc)} ended at {Clock(item.Trade.ExitAtUtc!.Value)}: {item.Trade.ExitReason}."));
        var last = today[^1].Close;
        if (gap is not null && today.Count < 3) return new(symbol, day, "missing", "long", [], gap);
        if (today.Count < 3) return Open("long", [new("The first 15 minutes are over", false, null, false)], "The opening range is known at 09:45 New York.");
        var opening = today.Take(3).ToArray();
        var direction = opening[2].Close < opening[0].Open ? "short" : "long";
        if ((gap ?? MissingData.GetValueOrDefault(result.LastInTime?.RejectionReason ?? "")) is { } missing) return new(symbol, day, "missing", direction, [], missing);
        var volume = market.SnapshotsByTimeframe["5m"].FirstOrDefault(snapshot => snapshot.Timestamp == opening[2].Timestamp)?.RelativeVolume;
        var rules = new List<StrategyRuleCheck> { Volume(volume, volume > 1m) };
        if (volume is not > 1m) return Open(direction, rules, "No signal can appear on this day: the volume of the first 15 minutes was not above its usual value.");
        if (opening[2].Close == opening[0].Open) return Open(direction, [.. rules, new("The first 15 minutes have a direction", false, "closed where they opened", false)], "No signal can appear on this day: the first 15 minutes had no direction.");
        rules.Add(Direction(direction));
        // The first price beyond the range, rounded to a whole cent away from it, as the evaluator does.
        var trigger = direction == "long" ? Math.Ceiling((opening.Max(bar => bar.High) + PriceStep) / PriceStep) * PriceStep : Math.Floor((opening.Min(bar => bar.Low) - PriceStep) / PriceStep) * PriceStep;
        var most = strategy.EntryRules.OpeningRangeBreakout!.MaxFilledParentTradesPerSession;
        if (signals.Count >= most) return Open(direction, [.. rules, new($"At most {most} trades a day", false, $"{signals.Count} so far", false)], "No further signal on this day.");
        if (result.Last.RejectionReason == "outside_opening_range_entry_window") return Open(direction, [.. rules, Breakout(direction, trigger, last, false)], "The time for entries is over for this day.");
        if (result.NeedsReturn) return Open(direction, [.. rules, new("Back inside the opening range after the first trade", false, null, false)], "A second signal needs a close inside the opening range first.");
        return Open(direction, [.. rules, Breakout(direction, trigger, last, false)], $"Waiting for a five-minute candle that closes {(direction == "long" ? "above" : "below")} {Price(trigger)}.") with { State = "near", Entry = trigger };

        StockDayCheck Open(string side, IReadOnlyList<StrategyRuleCheck> open, string text) => new(symbol, day, "open", side, open, null, last) { Detail = $"{(ended.Length > 0 ? ended + " " : "")}{text} Checked until {Clock(today[^1].Timestamp + Candle)} New York." };
    }

    private static StrategyRuleCheck Volume(decimal? ratio, bool isMet) => new("Volume of the first 15 minutes above its usual value of 20 days", isMet, ratio is null ? null : ratio.Value.ToString("0.00", Text) + " times", false);

    private static StrategyRuleCheck Direction(string direction) => new("The first 15 minutes have a direction", true, direction == "long" ? "up, so only a break upwards counts" : "down, so only a break downwards counts", false);

    private static StrategyRuleCheck Breakout(string direction, decimal trigger, decimal close, bool isMet) =>
        new($"A five-minute candle closes {(direction == "long" ? "above" : "below")} {Price(trigger)}", isMet, "close " + Price(close), true);

    private static string Price(decimal price) => price.ToString("0.00", Text);
}
