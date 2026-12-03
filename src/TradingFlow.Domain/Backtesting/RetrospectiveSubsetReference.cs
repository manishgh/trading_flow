using TradingFlow.Domain.Research;

namespace TradingFlow.Domain.Backtesting;

/// <summary>A later-observed diagnostic restriction; it never replaces a screen or claims historical membership.</summary>
public sealed record RetrospectiveSubsetReference(string SymbolsPath, string SymbolsSha256,
    string SourcePath, string SourceSha256, DateTimeOffset ObservedAtUtc, string SelectionRule,
    string? OriginalPlanSha256 = null)
{
    /// <summary>Checks retained evidence bytes and returns an exact canonical roster without touching either source.</summary>
    public IReadOnlyList<string> ReadSymbols()
    {
        if (!Path.IsPathFullyQualified(SymbolsPath) || !Path.IsPathFullyQualified(SourcePath) ||
            ObservedAtUtc == default || ObservedAtUtc.Offset != TimeSpan.Zero || String.IsNullOrWhiteSpace(SelectionRule))
            throw new InvalidDataException("A retrospective subset needs absolute evidence paths, its actual UTC observation time and selection rule.");
        if (ResearchStartIdentity.HashFile(SymbolsPath) != ResearchStartIdentity.RequireSha256(SymbolsSha256) ||
            ResearchStartIdentity.HashFile(SourcePath) != ResearchStartIdentity.RequireSha256(SourceSha256))
            throw new InvalidDataException("Retrospective subset evidence changed after review.");
        _ = ResearchStartIdentity.RequireSha256(OriginalPlanSha256 ?? throw new InvalidDataException("The original saved-plan hash is required."));
        var symbols = File.ReadAllLines(SymbolsPath);
        if (symbols.Length == 0 || symbols.Any(symbol => String.IsNullOrWhiteSpace(symbol) || symbol != symbol.Trim().ToUpperInvariant()) ||
            symbols.Distinct(StringComparer.Ordinal).Count() != symbols.Length || !symbols.SequenceEqual(symbols.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Retrospective subset symbols must be nonempty, unique, uppercase and ordinally sorted, one per line.");
        return symbols;
    }
}
