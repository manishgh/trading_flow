using TradingFlow.Engine.Execution;

namespace TradingFlow.Backtesting;

internal sealed class FirstFillProgress(IProgress<BacktestProgress>? progress)
{
    private int reported;

    // Report only the first durable portfolio fill observed, never a candidate hypothesis or an assumed trade.
    public void Report(ExecutionEvent item)
    {
        if (item.State == ExecutionState.OrderFilled && Interlocked.Exchange(ref reported, 1) == 0)
            progress?.Report(new BacktestProgress("first_fill", $"First simulated portfolio fill observed at {item.Timestamp:O}: {item.Message}",
                item.Ticker, 0, 0, item.StrategyName));
    }
}
