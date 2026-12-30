using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The opening-range signals of QQQ and TQQQ: the rules and exits of one day, and the lock that keeps every backtest and order away.</summary>
public sealed class OpeningRangeSignalTests
{
    internal const string Key = "technical.opening-range-breakout@1.2.0";
    internal static readonly DateOnly Today = new(2026, 12, 28);
    // The first 15 minutes rise from 100 to 100.60; with the wicks the range is 99.90 to 100.70, so a close above 100.71 is a breakout.
    private static readonly decimal[] Rising = [100.2m, 100.4m, 100.6m];

    /// <summary>Only a strategy of the catalogue that is locked for everything else can be shown; its file is the retired one, unchanged.</summary>
    [Fact]
    public void TheCatalogue_ShowsIt_AndRefusesItEverywhereElse()
    {
        var catalog = StrategySignalTests.Catalog;
        Assert.Equal(["technical.calm-breakout@1.0.0", "technical.calm-breakout@1.1.0", Key, "technical.parabolic-short@1.0.0", "technical.parabolic-short@1.1.0"], catalog.GetSelectable(StrategySelectionMode.SignalsOnly).Select(item => $"{item.Identity.StrategyId}@{item.Identity.SemanticVersion}").Order());
        var artifact = StrategySignalTests.SignalsOnly(Key);
        Assert.Equal(new StrategyArtifactIdentity("technical.opening-range-breakout", "1.2.0", "bc73189a1c26ae2741402c2ad84a3a3e88aec709d43253590f7c7fb3c6fdbcc4"), artifact.Identity);
        Assert.Equal((3m, 2.4m, 2), (artifact.ResolvedStrategy.ExitRules.TargetRMultiple, artifact.ResolvedStrategy.ExitRules.ContinuationProtection!.ActivationR,
            artifact.ResolvedStrategy.EntryRules.OpeningRangeBreakout!.MaxFilledParentTradesPerSession));

        // Even a grant that names it opens no paper or live run.
        foreach (var mode in Enum.GetValues<StrategySelectionMode>().Where(mode => mode != StrategySelectionMode.SignalsOnly))
            Assert.DoesNotContain(catalog.GetSelectable(mode, [artifact.Identity], [artifact.Identity]), item => item.Identity.StrategyId == artifact.Identity.StrategyId);
        Assert.Contains("Signals only", Assert.Throws<InvalidOperationException>(() => catalog.RequireEnabled(artifact)).Message);
        Assert.Throws<InvalidOperationException>(() => catalog.RequireEnabledIfKnown(artifact.Identity));
        Assert.Throws<InvalidOperationException>(() => catalog.RequireEnabledIfKnown(artifact.ResolvedStrategy));
        Assert.Throws<InvalidOperationException>(() => catalog.CreateDerivedArtifact(artifact, artifact.ResolvedStrategy, "1.2.1"));
        var validator = new StrategyRunArtifactValidator(new SimpleYamlReader(), catalog);
        foreach (var mode in Enum.GetValues<StrategySelectionMode>())
            Assert.Throws<InvalidOperationException>(() => validator.ReadAndAuthorizeRuntimeArtifact(catalog.ResolveSourcePath(artifact), mode));
        Assert.Throws<InvalidOperationException>(() => validator.ReadResearchDefinition(catalog.ResolveSourcePath(artifact)));
    }

    /// <summary>A "signals only" entry that is not disabled would be open to backtests, so the catalogue does not load.</summary>
    [Fact]
    public void ASignalsOnlyStrategy_MustBeDisabled()
    {
        var root = TestRepository.FindRoot();
        var folder = Directory.CreateTempSubdirectory("tf-signals-only-").FullName;
        try
        {
            var path = Path.Combine(folder, "strategy-catalog.json");
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(root, "configs", "strategy-catalog.json")))!;
            var entry = node["strategies"]!.AsArray().First(item => (bool?)item!["signalsOnly"] == true)!;
            entry["enabled"] = true;
            entry.AsObject().Remove("disabledReason");
            File.WriteAllText(path, node.ToJsonString());
            var error = Assert.Throws<InvalidDataException>(() => new StrategyArtifactCatalog(root, path, new SimpleYamlReader()).GetSnapshot());
            Assert.Contains("signalsOnly", error.Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Entry at the next open; stop at the low of the breakout candle; the exits of the strategy, stop before target.</summary>
    [Theory]
    [InlineData(new[] { 101.0, 103.0 }, "target", 102.80, "10:00")]
    [InlineData(new[] { 101.0, 100.3 }, "stop", 100.40, "10:00")]
    [InlineData(new[] { 101.0, 101.1 }, "end of day", 101.10, "15:55")]
    [InlineData(new[] { 101.0 }, null, null, null)]
    public void ABreakout_EndsAsTheStrategySays(double[] closes, string? reason, double? price, string? time)
    {
        foreach (var isShort in new[] { false, true })
        {
            var bars = Bars("QQQ", isShort, [.. Rising, 100.5m, .. closes.Select(close => (decimal)close)], isDayFilled: closes.Length > 1);
            var result = Check(bars, closes.Length > 1 ? Close(Today) : At("09:55"));
            var (signal, trade) = Assert.Single(result.Signals);
            Assert.Equal((isShort ? "short" : "long", At("09:55")), (signal.Direction, signal.DecidedAtUtc!.Value));
            Assert.Equal((Side(101.0m, isShort), Side(100.4m, isShort), Side(102.8m, isShort)), (signal.Entry!.Value, signal.Stop!.Value, signal.Target!.Value));
            Assert.Equal(closes.Length > 1 ? Side(101.0m, isShort) : null, trade.EntryPrice);
            Assert.Equal((reason, price is { } value ? Side((decimal)value, isShort) : null, time), (trade.ExitReason, trade.ExitPrice, trade.ExitAtUtc is { } at ? OpeningRangeDayChecker.Clock(at) : null));
            Assert.Equal(closes.Length > 1 ? "open" : "signal", result.Now.State);
        }
    }

    /// <summary>A second breakout counts only after the first trade ended and a later candle closed inside the range; a third never.</summary>
    [Fact]
    public void ASecondBreakout_NeedsAReturn_AndAThirdNeverCounts()
    {
        decimal[] first = [.. Rising, 100.5m, 101.0m, 100.3m];
        // Straight up again after the stop: the candle that ended the trade is not the return.
        var without = Check(Bars("QQQ", false, [.. first, 101.0m]), At("10:05"));
        Assert.Single(without.Signals);
        Assert.Contains("Back inside", without.Now.Rules.Single(rule => !rule.Passed).Rule);
        // One candle back inside first.
        var with = Check(Bars("QQQ", false, [.. first, 100.5m, 101.0m]), At("10:10"));
        Assert.Equal([At("09:55"), At("10:10")], with.Signals.Select(item => item.Signal.DecidedAtUtc!.Value));
        var third = Check(Bars("QQQ", false, [.. first, 100.5m, 101.0m, 100.3m, 100.5m, 101.0m]), At("10:25"));
        Assert.Equal(2, third.Signals.Count);
        Assert.EndsWith("No further signal on this day. Checked until 10:25 New York.", third.Now.Detail);
    }

    /// <summary>A breakout in the last possible candle, and then the candle to enter at never comes.</summary>
    [Fact]
    public void ABreakoutWithoutItsNextCandle_IsNoTrade()
    {
        var bars = Bars("QQQ", false, [.. Rising, .. Enumerable.Repeat(100.5m, 72), 101.0m, 101.0m, 101.0m]).Where(bar => bar.Timestamp != At("15:50")).ToArray();
        var (_, trade) = Assert.Single(Check(bars, Close(Today)).Signals);
        Assert.Equal((null, null, "no candle to enter at"), (trade.EntryPrice, trade.ExitPrice, trade.ExitReason));
    }

    /// <summary>What the desk says before and without a breakout.</summary>
    [Fact]
    public void TheRulesInWords_FollowTheDay()
    {
        var early = Check(Bars("QQQ", false, [100.2m, 100.4m]), At("09:40")).Now;
        Assert.Equal(("open", "The opening range is known at 09:45 New York. Checked until 09:40 New York."), (early.State, early.Detail));

        var waiting = Check(Bars("QQQ", false, [.. Rising, 100.5m]), At("09:50")).Now;
        Assert.Equal(("near", 100.71m, "Waiting for a five-minute candle that closes above 100.71. Checked until 09:50 New York."), (waiting.State, waiting.Entry!.Value, waiting.Detail));
        Assert.Equal([true, true, false], waiting.Rules.Select(rule => rule.Passed));

        var quiet = Check(Bars("QQQ", false, [.. Rising, 101.0m], openingVolume: 1_000m), At("09:50"));
        Assert.Empty(quiet.Signals);
        Assert.Equal("open", quiet.Now.State);
        Assert.Contains("1.00 times", quiet.Now.Rules[0].Measured);

        // Without one candle nothing may be concluded from the day.
        var gap = Bars("QQQ", false, [.. Rising, 100.5m, 101.0m]).Where(bar => bar.Timestamp != At("09:45")).ToArray();
        var missing = Check(gap, At("09:55"));
        Assert.Empty(missing.Signals);
        Assert.Equal(("missing", "A five-minute candle of this day is missing."), (missing.Now.State, missing.Now.Missing));
        Assert.Equal("missing", Check([], At("09:55")).Now.State);
    }

    /// <summary>A gap in the candles or an unknown usual volume stays known after the time for entries, so the day is not recorded as fully checked.</summary>
    [Fact]
    public void AGap_IsStillKnownAfterTheClose()
    {
        var bars = Bars("QQQ", false, [.. Rising, 100.5m], isDayFilled: true);
        Assert.Null(Check(bars, Close(Today)).Now.Missing);
        Assert.Equal("A five-minute candle of this day is missing.", Check([.. bars.Where(bar => bar.Timestamp != At("11:00"))], Close(Today)).Now.Missing);
        Assert.Equal("The five-minute candles after 13:00 New York are missing.", Check([.. bars.Where(bar => bar.Timestamp < At("13:00"))], Close(Today)).Now.Missing);
        Assert.Equal("Five-minute candles of the day before are missing.", Check([.. bars.Where(bar => bar.Timestamp != At("12:00", EarlierDays(24).Last()))], Close(Today)).Now.Missing);
        Assert.Equal("The five-minute candles after 09:40 New York are missing.", Check([.. bars.Where(bar => bar.Timestamp < At("09:40"))], Close(Today)).Now.Missing);
        // A running trade stays on the desk; only the gap is added.
        var trade = Check([.. Bars("QQQ", false, [.. Rising, 100.5m, 101.0m, 101.1m], isDayFilled: true).Where(bar => bar.Timestamp < At("13:00"))], Close(Today)).Now;
        Assert.Equal(("signal", "The five-minute candles after 13:00 New York are missing."), (trade.State, trade.Missing));
        Assert.EndsWith(trade.Missing!, SignalPresenter.Present(new(new(new(new("a", "1.0.0", new string('0', 64)), StrategySelectionMode.SignalsOnly, Strategy, null!), "Group", []), "Group", trade), null).Detail);
    }

    internal static StrategyDefinition Strategy => StrategySignalTests.SignalsOnly(Key).ResolvedStrategy;

    internal static DateTimeOffset At(string time, DateOnly? day = null) => PreparationCalendarAdapter.Utc(day ?? Today, TimeOnly.Parse(time, System.Globalization.CultureInfo.InvariantCulture));

    private static DateTimeOffset Close(DateOnly day) => At("16:00", day);

    private static DateOnly Day(DateTimeOffset time) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, PreparationCalendarAdapter.Exchange).DateTime);

    private static OpeningRangeCheck Check(OhlcvBar[] bars, DateTimeOffset asOf) => OpeningRangeDayChecker.Check(Strategy, "QQQ", Batch(bars), Today, asOf);

    // A price of the rising day, or its mirror image for the falling one.
    private static decimal Side(decimal price, bool isShort) => isShort ? 200m - price : price;

    /// <summary>Quiet trading days, and today's candles with the given closing prices; each candle opens where the last one closed and has wicks of ten cents.</summary>
    internal static OhlcvBar[] Bars(string symbol, bool isShort, IReadOnlyList<decimal> closes, bool isDayFilled = false, decimal openingVolume = 3_000m)
    {
        var bars = new List<OhlcvBar>();
        foreach (var day in EarlierDays(24)) AddDay(day, Enumerable.Repeat(100m, 78), _ => 1_000m);
        AddDay(Today, isDayFilled ? closes.Concat(Enumerable.Repeat(closes[^1], 78 - closes.Count)) : closes, index => index < 3 ? openingVolume : 1_000m);
        return [.. bars];

        void AddDay(DateOnly day, IEnumerable<decimal> prices, Func<int, decimal> volume)
        {
            var (open, index) = (100m, 0);
            foreach (var close in prices)
            {
                var (high, low) = (Math.Max(open, close) + 0.1m, Math.Min(open, close) - 0.1m);
                bars.Add(Bar(symbol, At("09:30", day).AddMinutes(5 * index), Side(open, isShort), Side(isShort ? low : high, isShort), Side(isShort ? high : low, isShort), Side(close, isShort), volume(index++)));
                open = close;
            }
        }
    }

    private static OhlcvBar Bar(string symbol, DateTimeOffset start, decimal open, decimal high, decimal low, decimal close, decimal volume) => new(symbol, start, "5m", open, high, low, close, volume, "sip", "raw", null, StrategySignalBook.FinalAt(Today));

    private static IEnumerable<DateOnly> EarlierDays(int count) => Enumerable.Range(1, 2 * count).Select(index => Today.AddDays(-index)).Where(StrategySignalTests.IsTrading).Take(count).Reverse();

    /// <summary>The candles with their indicators, as the loader brings them.</summary>
    internal static StockStrategyEvidenceBatch Batch(IReadOnlyList<OhlcvBar> bars)
    {
        var calendar = Enumerable.Range(-200, 215).Select(Today.AddDays).ToDictionary(day => day, day => StrategySignalTests.IsTrading(day) ? MarketSessionSchedule.RegularDay(day) : MarketSessionSchedule.Closed(day));
        var engine = new IndicatorEngine(new MarketEvidenceProfile(MarketEvidenceProfile.ProductionVersion, MarketEvidenceProfile.DefaultLookbackSessions, MarketEvidenceProfile.DefaultMinimumValidSamples,
            "America/New_York", calendar, operationalRules: MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" }));
        var stocks = bars.GroupBy(bar => bar.Ticker).ToDictionary(stock => stock.Key, stock => new StockStrategyEvidence(new TickerMarketState(stock.Key,
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["5m"] = stock.ToArray() }, new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["5m"] = engine.Compute(stock.ToArray()) }), [], null, null, null, null, null));
        return new(Close(Today), stocks, calendar);
    }
}
