using TradingFlow.Domain.Backtesting;

namespace TradingFlow.Backtesting;

/// <summary>One input graph for durable jobs and their direct callers; evidence files are never treated as executable configs.</summary>
public static class BacktestRunInputFiles
{
    /// <summary>Includes immutable strategy metadata, frozen SIP/calendar inputs and every verified context dependency.</summary>
    public static IReadOnlyList<string> Resolve(string configPath, BacktestRunConfig run) => ResolveCore(configPath, run, null, true);

    /// <summary>Reads the exact configuration and manifest identities without opening membership or execution observations.</summary>
    public static IReadOnlyList<string> ResolveForResearchRegistration(string configPath, BacktestRunConfig run) =>
        ResolveCore(configPath, run, null, false);

    /// <summary>Reuses the owner's leased diagnostic only after checking its complete configured identity and active lifetime.</summary>
    public static IReadOnlyList<string> Resolve(string configPath, BacktestRunConfig run, FrozenBacktestEvidence verified,
        Action<EngineConfig> requireLiveScope) =>
        ResolveCore(configPath, run, FrozenBacktestEvidence.FromConfig(run.Engine, verified, requireLiveScope), true);

    /// <summary>Collects ordinary strategies and market inputs while retaining every verified context dependency.</summary>
    private static IReadOnlyList<string> ResolveCore(string configPath, BacktestRunConfig run, FrozenBacktestEvidence? verified, bool includeObservations)
    {
        var files = new List<string> { configPath };
        if (run.Universe?.RetrospectiveSubset is { } subset)
        {
            _ = subset.ReadSymbols();
            files.AddRange([subset.SymbolsPath, subset.SourcePath]);
        }
        files.AddRange(run.Strategies);
        files.AddRange(run.Strategies.Select(path => path + ".artifact.json").Where(File.Exists));
        if (includeObservations && (verified ?? FrozenBacktestEvidence.FromConfig(run.Engine)) is { } evidence)
            files.AddRange(evidence.Dependencies.Select(item => item.Path));
        if (!includeObservations && run.Engine.EvidenceManifestPath is { } evidencePath)
            files.Add(evidencePath);
        if (run.Engine.ExecutionSourceManifestPath is { } path)
        {
            if (run.Engine.ExecutionSourceManifestSha256 is not { } hash)
                throw new InvalidDataException("Frozen SIP manifest requires its configured SHA-256.");
            files.Add(path);
            if (includeObservations)
            {
                var manifest = EventPortfolioSourceBinding.ReadManifest(path, hash);
                var calendar = FrozenExchangeCalendar.Read(manifest.CalendarReceiptPath, manifest.CalendarReceiptSha256);
                files.AddRange([manifest.CalendarReceiptPath, calendar.PayloadPath]);
            }
        }
        // A research-screen run's frozen ranked list: the verified manifest and every output file it fingerprints.
        if (run.Universe?.RankedMembership is { } ranked)
        {
            files.Add(ranked.ManifestPath);
            if (includeObservations)
            {
                var screen = TradingFlow.Engine.Universe.PublishedResearchScreen.Read(Path.GetDirectoryName(ranked.ManifestPath)!, ranked.ManifestSha256);
                files.AddRange(screen.Manifest.Outputs.Keys.Select(name => Path.Combine(screen.Folder, name)));
            }
        }
        return files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
