namespace TradingFlow.Domain.Signals;

/// <summary>
/// One signal as it was known when it appeared. It is saved once and never changed. It is for looking back only: no order reads it.
/// </summary>
/// <param name="Day">The finished trading day whose candle met the rules.</param>
/// <param name="Entry">The close the rules were met at; a backtest buys at the next open, which is saved later as an outcome. For a strategy with a next-day stop order the price of that order.</param>
/// <param name="PriceWhenSaved">The newest price at the moment of saving, or null when none was known.</param>
public sealed record StrategySignal(
    Guid Id, string StrategyId, string StrategyVersion, string StrategySha256, string Symbol, string ListName, DateOnly Day, DateTimeOffset DecidedAtUtc, DateTimeOffset SavedAtUtc,
    string Direction, decimal? PriceWhenSaved, decimal Entry, decimal Stop, decimal? Target, decimal? SpyClose, int? PredictorRank, string? PredictorList, string? NewsJson, string RulesJson,
    string DecisionSha256);

/// <summary>What happened after a signal: "open" is the next day's opening price or the price at which its stop order was filled, "day1", "day5" and "day21" the closes, and "first" what was reached first; its note says whether that was the stop or the target.</summary>
/// <param name="Revision">1 for the first value; a corrected price adds the next number and leaves the old one.</param>
/// <param name="ReturnPercent">Gain or loss since the price of "open", in the direction of the signal and before costs.</param>
public sealed record StrategySignalOutcome(Guid SignalId, string Kind, int Revision, DateOnly Day, decimal Price, decimal? ReturnPercent, string? Note, DateTimeOffset SavedAtUtc);

/// <summary>That a list was checked, or that a stock or a whole list was not checked or not bought, with the reason. Without these only the good cases would be seen.</summary>
/// <param name="Source">"signal check" or "paper buyer".</param>
/// <param name="Symbol">Empty when the reason concerns the whole list.</param>
public sealed record StrategyDayNote(string Source, string Strategy, string Symbol, DateOnly Day, string Reason, string? Detail, DateTimeOffset SavedAtUtc);

/// <summary>Keeps signals, their outcomes and the notes about what was checked or left out. Saving the same entry twice changes nothing.</summary>
public interface IStrategySignalStore
{
    /// <summary>Saves signals and notes together and returns how many signals were new.</summary>
    Task<int> SaveAsync(IReadOnlyCollection<StrategySignal> signals, IReadOnlyCollection<StrategyDayNote> notes, CancellationToken cancellationToken);

    /// <summary>Adds outcomes. A value that differs from the newest saved one of the same kind becomes its next revision.</summary>
    Task<int> SaveOutcomesAsync(IReadOnlyCollection<StrategySignalOutcome> outcomes, CancellationToken cancellationToken);

    /// <summary>The signals since a day with the newest revision of their outcomes, newest day first.</summary>
    Task<IReadOnlyList<(StrategySignal Signal, IReadOnlyList<StrategySignalOutcome> Outcomes)>> ReadAsync(DateOnly since, CancellationToken cancellationToken);

    /// <summary>What was checked and what was left out since a day, newest day first.</summary>
    Task<IReadOnlyList<StrategyDayNote>> ReadNotesAsync(DateOnly since, CancellationToken cancellationToken);
}
