using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed partial class ChronologicalBacktestExecutionCoordinatorTests
{
    // A real SQLite cursor must produce the same executions, fees and portfolio state across receipts as the reference book.
    [Fact]
    public void SpoolMatchesReferencePortfolioAtEveryFill()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tradingflow-execution-{Guid.NewGuid():N}.db");
        OhlcvBar[] bars = [Bar(5,10.1m,1000m), Bar(0,10m,1000m) with { KnownAtUtc = Start.AddMinutes(7) },
            Bar(10,10.2m,1000m), Bar(15,12m,3000m), Bar(20,11.8m,600m), Bar(25,11.6m,2000m)];
        try
        {
            using var spool = ExecutionCandleSpool.Write(path, bars, CancellationToken.None);
            Assert.Equal(bars, spool.ToArray());
            Assert.Empty(ExecutionCandleSpool.SelectFrames(spool, ["1d"]));
            Assert.Equal(bars, ExecutionCandleSpool.SelectFrames(spool, ["5M"]).ToArray());
            using var reference = new ChronologicalBacktestExecutionCoordinator(Portfolio(10m), bars);
            using var indexed = new ChronologicalBacktestExecutionCoordinator(Portfolio(10m), (IExecutionMarketTimeIndex)spool);
            var plan = new ChronologicalExecutionPlan(Candidate("spool-fill", 0, 15), Strategy(), 250);
            Assert.True(reference.TrySchedule(plan, out _));
            Assert.True(indexed.TrySchedule(plan, out _));
            foreach (var minute in new[] { 5,7,10,15,20,25,30 })
            {
                var instant = Start.AddMinutes(minute);
                reference.AdvanceThrough(instant);
                indexed.AdvanceThrough(instant);
                Assert.Equal(JsonSerializer.Serialize(reference.Snapshot(instant)), JsonSerializer.Serialize(indexed.Snapshot(instant)));
            }
            reference.Complete();
            indexed.Complete();
            Assert.NotEmpty(reference.CompletedTrades);
            Assert.Equal(JsonSerializer.Serialize(reference.CompletedTrades), JsonSerializer.Serialize(indexed.CompletedTrades));
        }
        finally { File.Delete(path); }
    }

    // A malformed selected-job invocation must never fall through to Web startup.
    [Fact]
    public void GuardedCommandRequiresExactlyOneJob()
    {
        var id = Guid.NewGuid();
        Assert.Null(GuardedBacktestJobCommand.SelectJob(["--urls","http://localhost"]));
        var selected = GuardedBacktestJobCommand.SelectJob(["--run-backtest-job",id.ToString("D")]);
        Assert.NotNull(selected);
        Assert.Equal(id, selected.JobId);
        Assert.Null(selected.RetryIntentPath);
        Assert.Throws<ArgumentException>(() => GuardedBacktestJobCommand.SelectJob(["--run-backtest-job"]));
        Assert.Throws<ArgumentException>(() => GuardedBacktestJobCommand.SelectJob(["other","--run-backtest-job",id.ToString("D")]));
    }
}
