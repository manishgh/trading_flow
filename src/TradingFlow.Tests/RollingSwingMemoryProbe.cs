using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;

namespace TradingFlow.Tests;

/// <summary>Sealed synthetic fixture entry used by the one-process native memory probe; it cannot load an operator plan or provider.</summary>
public static class RollingSwingMemoryProbe
{
    // Keep strategy, timing, fees and portfolio identical between reference/rolling cases; only source storage mode changes.
    public static async Task<RollingSwingMemoryProof> RunAsync(int symbols, bool referenceInputs, string logicalRoot, int sessions = 300,
        bool newsAndDependencies = false, bool capacityStage = false)
    {
        if (symbols < 1 || symbols > (capacityStage ? 618 : 80)) throw new ArgumentOutOfRangeException(nameof(symbols), "Synthetic memory proof symbol count exceeds its sealed scenario limit.");
        if (capacityStage && (referenceInputs || sessions != 300 || !newsAndDependencies))
            throw new ArgumentException("Capacity stage requires rolling storage,300daily sessions and news/dependency drivers.");
        if (sessions is < 300 or > 3000) throw new ArgumentOutOfRangeException(nameof(sessions), "Synthetic memory proof supports 300-3000 sessions only.");
        await using var fixture = await BacktestMatrixFixture.CreateAsync(1, 1, rollingMemory: true, newsMemory: newsAndDependencies);
        var (result, rows, usedRolling, scratchBytes) = await fixture.RunRollingMemoryCaseAsync(symbols, referenceInputs, logicalRoot, sessions, newsAndDependencies, capacityStage);
        if (result.CompletedTrades.Count == 0 || result.PortfolioState is not { Fills.Count: > 0 } || !result.EconomicResultsComplete)
            throw new InvalidDataException("Synthetic normal swing engine produced no complete nonzero trade/fill parity evidence: " +
                System.Text.Json.JsonSerializer.Serialize(new { result.CandidateTradeCount, result.AcceptedTradeCount, result.EconomicResultsComplete,
                    result.TickerResults, result.Validation }));
        if (usedRolling == referenceInputs) throw new InvalidDataException("Synthetic source storage mode did not match the requested reference/rolling path.");
        return new(symbols, sessions, capacityStage ? 50 : sessions, 1, newsAndDependencies ? 1 : 0, newsAndDependencies, referenceInputs, rows, scratchBytes, result.CompletedTrades.Count, result.PortfolioState.Fills.Count,
            EvidenceCanonicalJson.ComputeSha256(result.CompletedTrades), EvidenceCanonicalJson.ComputeSha256(result.PortfolioState.Fills),
            usedRolling, result.CompletedTrades, result.PortfolioState.Fills) { CandidateTrades = result.CandidateTradeCount };
    }
}

public sealed record RollingSwingMemoryProof(int Symbols, int Sessions, int FineSessions, int Strategies, int DependencySymbols, bool NewsEnabled, bool ReferenceInputs, long FineSourceRows, long ScratchBytesBeforeCleanup, int Trades, int Fills,
    string TradesSha256, string FillsSha256, bool UsedRollingInputStore,
    IReadOnlyList<BacktestTrade> TradeEvidence, IReadOnlyList<BacktestPortfolioFill> FillEvidence)
{
    public int CandidateTrades { get; init; }
}

public sealed class RollingSwingMemoryProbeTests
{
    // Verify the real fine-execution input path produces actual trades, canonical candidate IDs and identical fills before any scale measurement.
    [Theory]
    [InlineData(300, false)]
    [InlineData(600, false)]
    [InlineData(300, true)]
    [InlineData(600, true)]
    public async Task NormalSwingRunner_ProducesNonzeroReferenceAndRollingTradeParity(int sessions, bool newsAndDependencies)
    {
        var logicalRoot = Path.Combine(Path.GetTempPath(), "tf-rolling-swing-identity-" + Guid.NewGuid().ToString("N"));
        var reference = await RollingSwingMemoryProbe.RunAsync(1, true, logicalRoot, sessions, newsAndDependencies);
        var rolling = await RollingSwingMemoryProbe.RunAsync(1, false, logicalRoot, sessions, newsAndDependencies);
        Assert.True(reference.Trades > 0);
        Assert.True(rolling.Fills > 0);
        Assert.Equal(reference.FineSourceRows, rolling.FineSourceRows);
        Assert.Equal(sessions * 78L, reference.FineSourceRows);
        Assert.Equal(reference.TradesSha256, rolling.TradesSha256);
        Assert.Equal(reference.FillsSha256, rolling.FillsSha256);
        Assert.False(reference.UsedRollingInputStore);
        Assert.True(rolling.UsedRollingInputStore);
    }
}
