using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Backtesting;

public sealed partial class BacktestRunner
{
    private static readonly Lazy<object[]> ProjectionCode = new(() => new[]
    {
        typeof(BacktestRunner).Assembly, typeof(CandleCloseIndicators).Assembly,
        typeof(TradingFlow.Data.Csv.CachedMarketDataProvider).Assembly,
        typeof(TradingFlow.Domain.Market.IndicatorSnapshot).Assembly,
        typeof(Skender.Stock.Indicators.Quote).Assembly
    }.Distinct().OrderBy(assembly => assembly.FullName, StringComparer.Ordinal).Select(assembly => (object)new
    {
        assembly.FullName, Module = assembly.ManifestModule.ModuleVersionId,
        Sha256 = HashAssembly(assembly)
    }).ToArray());

    // Hash deployed calculation code once per process; the loaded module identity also distinguishes replaced assembly files.
    private static string HashAssembly(Assembly assembly)
    {
        using var source = File.OpenRead(assembly.Location);
        return Convert.ToHexStringLower(SHA256.HashData(source));
    }

    // Canonical ingestion already verified every source byte; deterministic derivations are bound by code, clocks and complete settings.
    internal static string? ProjectionSourceManifest(BacktestRunConfig run, CandlePipelineResult market, string ticker, string timeframe,
        Func<string, string, DateTimeOffset, DateTimeOffset, object?>? findProjectionSource)
    {
        var profile = market.Indicators!.EvidenceProfile;
        var state = market.TickerStates[ticker];
        if (findProjectionSource is null || !state.SourceByTimeframe.TryGetValue(timeframe, out var source)) return null;
        var bars = state.BarsByTimeframe[timeframe];
        if (bars.Count > 0 && !state.BasisByTimeframe.ContainsKey(timeframe)) return null;
        var evidence = findProjectionSource(ticker, source.NativeTimeframe, source.StartUtc, source.EndUtc);
        if (evidence is null) return null;
        return JsonSerializer.Serialize(new
        {
            SchemaVersion = 3, Code = ProjectionCode.Value,
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            Evidence = evidence,
            Source = source, DerivedFrom = source.IsDerived ? run.DerivedTimeframes.Source : null,
            Seed = "empty-indicator-state-at-canonical-prefix-start-v1",
            Clock = "completed-close-max-receipt-monotonic-v1",
            Calendar = profile.SessionSchedules.OrderBy(item => item.Key).ToArray(),
            profile.ExchangeTimeZone, profile.OperationalRules, profile.AllowStandardWeekdayFallback,
            TimeZoneRules = TimeZoneInfo.FindSystemTimeZoneById(profile.ExchangeTimeZone).ToSerializedString(),
            Series = new
            {
                Ticker = ticker, Timeframe = timeframe, bars.Count,
                First = bars.Count > 0 ? bars[0].Timestamp : (DateTimeOffset?)null,
                Last = bars.Count > 0 ? bars[^1].Timestamp : (DateTimeOffset?)null,
                Basis = state.BasisByTimeframe.GetValueOrDefault(timeframe)
            }
        });
    }

    // A profile adds only its own calculation dependencies and enabled feature mask so partial projections never collide.
    private static string ProjectionManifest(string sourceManifest, string key, MarketEvidenceProfile profile,
        IndicatorFeatureFlags enabledFeatures) =>
        JsonSerializer.Serialize(new
        {
            SchemaVersion = 4, Source = sourceManifest, Key = key, EnabledFeatures = (ulong)enabledFeatures,
            profile.Version, profile.LookbackSessions, profile.MinimumValidSamples, profile.ExchangeTimeZone,
            profile.OperationalRules, profile.AllowStandardWeekdayFallback
        });
}
