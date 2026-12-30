using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The desk's signals and chart marks must be the same days on which a real backtest of the same strategy finds its trades.</summary>
public sealed class StrategySignalBacktestTests
{
    private static readonly TimeZoneInfo NewYork = PreparationCalendarAdapter.Exchange;

    /// <summary>
    /// Runs the whole backtest on made-up days and compares its entries, before the account's limits, with the check of each day. The market rule is left out:
    /// a backtest reads its VIX closes only from a published research screen. The opening-gap rule is left out because a signal exists before the open.
    /// </summary>
    [Theory]
    [InlineData("technical.bollinger-squeeze-breakout@1.2.0", false)]
    [InlineData("technical.bollinger-squeeze-breakdown@1.0.0", true)]
    [InlineData("technical.bollinger-squeeze-breakdown@1.1.0", true)]
    [InlineData("technical.minervini-vcp@1.0.0", false)]
    [InlineData("technical.calm-breakout@1.0.0", false)]
    [InlineData("technical.calm-breakout@1.1.0", false)]
    [InlineData("technical.parabolic-short@1.0.0", true)]
    [InlineData("technical.parabolic-short@1.1.0", true)]
    public async Task ABacktest_EntersOnTheDayAfterEachSignal(string key, bool isShort)
    {
        var original = StrategySignalTests.Runtime(key);
        var definition = original.Definition with { Regime = null, Research = original.Definition.Execution.NextDayStopOrder is null ? null : original.Definition.Research, Execution = original.Definition.Execution with { MaxChaseOpenGapR = null, MaxAdverseOpenGapR = null } };
        // A changed strategy needs its own content hash, or the decision refuses it.
        var runtime = original with
        {
            Definition = definition,
            Identity = new(original.Identity.StrategyId, original.Identity.SemanticVersion,
                EvidenceCanonicalJson.ComputeSha256(new CanonicalStrategyDocument(original.Identity.StrategyId, original.Identity.SemanticVersion, definition, original.AdmissionProfile)))
        };
        var signals = 0;
        var example = key.Contains("minervini") ? StrategySignalTests.QuietBase()
            : key.Contains("calm") ? NextDayStopSignalTests.Calm()
            : key.Contains("parabolic") ? NextDayStopSignalTests.Steep()
            : StrategySignalTests.Squeeze(isShort);
        foreach (var bars in Series(example))
        {
            var batch = StrategySignalTests.Batch(runtime, bars, false);
            // The last day has no next open, so a backtest cannot enter there.
            var checkedDays = bars.Skip(265).SkipLast(1).Select(Day).ToArray();
            var profile = StrategySignalTests.Profile();
            var expected = checkedDays.Select(day => StrategyDayChecker.Check(runtime, profile, "ABC", batch, StrategySignalBook.FinalAt(day), isLive: false)).Where(check => check.State == "signal").ToArray();

            var observer = new SwingShortArchetypesTests.CapturingOpportunityObserver();
            // A copy under its own name, because the catalogue keeps the two strategies with a next-day order out of ordinary backtests.
            await SwingShortArchetypesTests.RunSyntheticBacktestWithConfigAsync(definition.Execution.NextDayStopOrder is null ? definition : definition with { StrategyId = "fixture.next-day-stop" }, bars, [], batch.Calendar, bars[265].Timestamp, bars[^1].Timestamp.AddDays(1), replayPolicyId: null,
                opportunityObserver: observer, warmupLookbackDays: 400);
            var next = bars.Select(Day).Zip(bars.Skip(1).Select(Day)).ToDictionary(pair => pair.First, pair => pair.Second);
            Assert.All(checkedDays, day => Assert.True(StrategyDayChecker.Check(runtime, profile, "ABC", batch, StrategySignalBook.FinalAt(day), isLive: false).State != "missing", $"{day} could not be checked."));
            // The backtest also enters on its first day, from the evening before the checked days.
            var candidates = observer.Snapshot!.Candidates.Where(candidate => Local(candidate.EntryTimestamp) > checkedDays[0]).ToArray();
            Assert.Equal(expected.Select(check => next[check.Day!.Value]), candidates.Select(candidate => Local(candidate.EntryTimestamp)));
            Assert.Equal(expected.Select(check => check.Entry), candidates.Select(candidate => candidate.PlanningReferencePrice));
            signals += expected.Length;
        }

        Assert.True(signals > 0, "No made-up stock had a signal, so nothing was compared.");
    }

    // One breakout with a following day, and stocks that wander.
    private static IEnumerable<OhlcvBar[]> Series(OhlcvBar[] breakout)
    {
        var last = breakout[^1].Close;
        yield return StrategySignalTests.Bars("ABC", breakout.Select(bar => (bar.Open, bar.High, bar.Low, bar.Close, bar.Volume)).Append((last, last + 1m, last - 1m, last, 2_000_000m)).ToArray());
        for (var seed = 1; seed <= 4; seed++) yield return StrategySignalTests.Wander(seed);
    }

    private static DateOnly Day(OhlcvBar bar) => Local(bar.Timestamp);

    private static DateOnly Local(DateTimeOffset time) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, NewYork).DateTime);
}
