using System.Text.Json;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.Presentation;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Backtesting;

namespace TradingFlow.Tests;

/// <summary>
/// The same-day (opening-range) backtest was removed, but its published results must stay readable: stored decision details
/// still reach the web and mobile clients with their original labels.
/// </summary>
public sealed class PublishedIntradayDecisionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-01T13:30:00Z");

    /// <summary>A stop-market decision keeps its submitted trigger, frozen stop and actual fill as separate values.</summary>
    [Fact]
    public void StopMarketDecision_KeepsTriggerStopAndActualFill()
    {
        var detail = RoundTrip(Detail() with
        {
            EntryOrderMode = "stop_market", TriggerPrice = 100.02m, ActualEntryPrice = 100.07m, FrozenStopPrice = 98.99m,
            OpeningRangeHigh = 100.0051m, OpeningRangeLow = 98.9976m, OpeningRangeCompletedAtUtc = Start.AddMinutes(15)
        }, removeEntryOrderMode: false);

        var lines = IntradayDecisionPresentation.Lines(detail);
        Assert.Contains(lines, line => line.Contains("Opening range high / low: 100.0051 / 98.9976 (observed)", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Submitted trigger price: 100.02 · Actual average entry: 100.07", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Frozen structural stop: 98.99 (submitted)", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("Limit price:", StringComparison.Ordinal));
    }

    /// <summary>A next-opening market decision names its entry timing and its candle-based stop.</summary>
    [Fact]
    public void NextBarMarketDecision_NamesEntryTimingAndCandleStop()
    {
        var detail = RoundTrip(Detail() with
        {
            EntryOrderMode = "next_bar_market", TriggerPrice = 99.99m, OpeningRangeHigh = 99.98m, OpeningRangeLow = 95m,
            OpeningRangeCompletedAtUtc = Start.AddMinutes(15)
        }, removeEntryOrderMode: false);

        var lines = IntradayDecisionPresentation.Lines(detail);
        Assert.Contains(lines, line => line.Contains("next bar opening market", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("completed breakout candle low", StringComparison.Ordinal));
    }

    /// <summary>Results stored before the entry-order field existed still read as limit entries with their old labels.</summary>
    [Fact]
    public void DecisionStoredWithoutEntryOrderMode_ReadsAsLimitEntry()
    {
        var detail = RoundTrip(Detail(), removeEntryOrderMode: true);

        Assert.Equal("next_bar_limit", detail.EntryOrderMode);
        Assert.Null(detail.TriggerPrice);
        var lines = IntradayDecisionPresentation.Lines(detail);
        Assert.Contains(lines, line => line.Contains("Limit price:", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Breakout candle B", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("Opening range high", StringComparison.Ordinal));
    }

    /// <summary>Sends one stored decision through the same projection and JSON the web and mobile clients read.</summary>
    private static RunIntradayDecisionDetail RoundTrip(BacktestIntradayDecisionDetail stored, bool removeEntryOrderMode)
    {
        var state = new BacktestPortfolioState(PublishedIntradayResults.ValuationBasis, Start.AddHours(7), 0, 0, 0, [], [], [], [], [])
        {
            StartUtc = Start, IntradayDecisions = [stored], IntradayDecisionCount = 1
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.SerializeToNode(RunPortfolioStateProjection.Project(state)!, options)!;
        if (removeEntryOrderMode) json["intradayDecisions"]![0]!.AsObject().Remove("entryOrderMode");
        return Assert.Single(json.Deserialize<RunPortfolioStateResponse>(options)!.IntradayDecisions!);
    }

    /// <summary>One stored long decision with every required field.</summary>
    private static BacktestIntradayDecisionDetail Detail() => new("candidate", "day", "ABC", "long", "shallow_pullback", 100m, 95m,
        Start, Start.AddMinutes(5), Start.AddMinutes(10), Start.AddMinutes(15), Start.AddHours(6).AddMinutes(25),
        100m, 99m, null, 99m, 103m, "closed", "take_profit", null, null);
}
