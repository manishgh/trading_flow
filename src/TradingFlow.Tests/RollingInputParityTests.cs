using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;

namespace TradingFlow.Tests;

/// <summary>
/// A single-book daily run with the five-minute replay must trade identically whether its candles are read directly or
/// from the disk-backed rolling store that keeps memory bounded.
/// </summary>
public sealed class RollingInputParityTests
{
    /// <summary>Same trades and fills from both sources, over one and two years, with and without news and a benchmark.</summary>
    [Theory]
    [InlineData(300, false)]
    [InlineData(600, false)]
    [InlineData(300, true)]
    [InlineData(600, true)]
    public async Task SwingRun_TradesIdenticallyFromDirectAndRollingCandles(int sessions, bool newsAndDependencies)
    {
        var logicalRoot = Path.Combine(Path.GetTempPath(), "tf-rolling-swing-identity-" + Guid.NewGuid().ToString("N"));
        var (direct, directRows, directUsedStore) = await RunAsync(sessions, newsAndDependencies, referenceInputs: true, logicalRoot);
        var (rolling, rollingRows, rollingUsedStore) = await RunAsync(sessions, newsAndDependencies, referenceInputs: false, logicalRoot);

        Assert.False(directUsedStore);
        Assert.True(rollingUsedStore);
        Assert.True(direct.EconomicResultsComplete && rolling.EconomicResultsComplete);
        Assert.NotEmpty(direct.CompletedTrades);
        Assert.NotEmpty(rolling.PortfolioState!.Fills);
        Assert.Equal(sessions * 78L, directRows);
        Assert.Equal(directRows, rollingRows);
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(direct.CompletedTrades), EvidenceCanonicalJson.ComputeSha256(rolling.CompletedTrades));
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(direct.PortfolioState!.Fills), EvidenceCanonicalJson.ComputeSha256(rolling.PortfolioState.Fills));
    }

    /// <summary>Runs one synthetic stock and strategy; only the candle storage differs between the two calls.</summary>
    private static async Task<(BacktestResult Result, long FineRows, bool UsedRolling)> RunAsync(int sessions, bool newsAndDependencies,
        bool referenceInputs, string logicalRoot)
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(1, 1, keptGapTiming: true, requireNews: newsAndDependencies);
        return await fixture.RunFiveMinuteSwingAsync(referenceInputs, logicalRoot, sessions, newsAndDependencies);
    }
}
