using System.Text.Json;
using TradingFlow.Backtesting;

namespace TradingFlow.Cli;

internal sealed class ReplayConsoleProgress(TextWriter writer) : IProgress<BacktestProgress>
{
    private readonly object gate = new();

    // Write the existing progress records synchronously so first fills and stage messages remain ordered and immediately observable.
    public void Report(BacktestProgress value)
    {
        lock (gate)
        {
            writer.WriteLine(JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, progress = value }));
            writer.Flush();
        }
    }
}
