using System.Globalization;
using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Storage;
using TradingFlow.Research.Signals;

namespace TradingFlow.Cli;

/// <summary>
/// Measures the price alerts about held stocks on past candles: <c>research-price-turn-study --config run.yaml --stocks AAPL=XLK,JPM=XLF --from yyyy-MM-dd --to yyyy-MM-dd
/// --hold-days 21 --out folder</c>. The period and the stocks have no default, because the user chooses them. The locked months are refused.
/// </summary>
public static class PriceTurnStudyCommand
{
    public const string Name = "research-price-turn-study";
    private const string ResultFile = "price-turn-study.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>What is measured. Funds names the fund beside each stock.</summary>
    public sealed record Request(string ConfigPath, IReadOnlyDictionary<string, string> Funds, DateOnly From, DateOnly To, int HoldDays, string OutFolder);

    /// <summary>Reads the settings, measures, and writes one result file that is never replaced.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        var request = Parse(args);
        var run = new SimpleYamlReader().ReadBacktestRun(request.ConfigPath);
        var provider = ConfiguredDataProviders.FromEnvironment().CreateMarket(run, new FileSystemRawArchiveWriter(new RawArchiveOptions(Path.Combine(request.OutFolder, "candle-answers"))), run.NormalizedRoot, "all");
        try
        {
            await RunAsync(request, provider, output, cancellationToken);
            return 0;
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    /// <summary>Measures one stock after the other, so that only two stocks' candles are in memory.</summary>
    public static async Task RunAsync(Request request, IMarketDataProvider provider, TextWriter output, CancellationToken cancellationToken)
    {
        // Calendar days that surely hold the trading days needed before and after the period.
        var (first, last) = (request.From.AddDays(-PriceTurnStudy.SettleDays * 7 / 5 - 10), request.To.AddDays(PriceTurnStudy.JudgeDays * 7 / 5 + 6));
        if (request.To < request.From) throw new ArgumentException("--to is before --from.");
        if (ResearchObservationBoundary.IncludesDocumentedHoldout(first, last))
            throw new ArgumentException($"The study would read {first:yyyy-MM-dd} to {last:yyyy-MM-dd}, which touches the locked months January 2024 to October 2025.");
        var path = Path.Combine(request.OutFolder, ResultFile);
        if (File.Exists(path)) throw new IOException($"{path} exists. A finished measurement is never replaced; choose another folder.");
        Directory.CreateDirectory(request.OutFolder);
        var funds = new Dictionary<string, IReadOnlyList<StudyDay>>(StringComparer.Ordinal);
        var (alerts, random, unread) = (new List<TurnOutcome>(), new List<TurnOutcome>(), new List<string>());
        foreach (var (symbol, fund) in request.Funds.OrderBy(item => item.Value, StringComparer.Ordinal).ThenBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!funds.ContainsKey(fund))
            {
                funds.Clear();
                funds[fund] = await LoadAsync(provider, fund, first, last, cancellationToken);
                if (funds[fund].Count == 0) throw new InvalidDataException($"There are no candles of the fund {fund} from {first:yyyy-MM-dd} to {last:yyyy-MM-dd}.");
            }

            var days = await LoadAsync(provider, symbol, first, last, cancellationToken);
            if (days.Count <= PriceTurnStudy.SettleDays + PriceTurnStudy.JudgeDays)
            {
                unread.Add($"{symbol}: {days.Count} trading days with candles");
                continue;
            }

            var measured = PriceTurnStudy.Measure(new(symbol, days, funds[fund]), request.From, request.To, request.HoldDays, cancellationToken);
            alerts.AddRange(measured.Alerts);
            random.AddRange(measured.Random);
            await output.WriteLineAsync($"{symbol}: {measured.Alerts.Count} alerts");
        }

        var stocks = request.Funds.Count - unread.Count;
        if (stocks == 0) throw new InvalidDataException("No stock had enough candles.");
        var months = (request.To.DayNumber - request.From.DayNumber + 1) / 30.4375d;
        var result = new { rules = "price-turns-2026-12-30", request.From, request.To, request.HoldDays, request.Funds, stocks, unread,
            verdicts = PriceTurnStudy.Judge(alerts, random, stocks, months), months = PriceTurnStudy.ByMonth(alerts, random, stocks), alerts };
        // Written beside and renamed, so an interrupted run leaves no half result.
        await File.WriteAllTextAsync(path + ".partial", JsonSerializer.Serialize(result, Json), cancellationToken);
        File.Move(path + ".partial", path);
        foreach (var verdict in result.verdicts)
            await output.WriteLineAsync(String.Create(CultureInfo.InvariantCulture, $"{verdict.Rule}: {verdict.Alerts} alerts, {verdict.PercentRight:0.0}% right, {verdict.PercentRightAtRandom:0.0}% on random days, {verdict.PerStockAndMonth:0.0} per position and month: {verdict.Verdict}"));
    }

    // The regular trading of each day in 15-minute candles, and the daily candle made of them, so that both have the same price basis.
    private static async Task<IReadOnlyList<StudyDay>> LoadAsync(IMarketDataProvider provider, string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var bars = new List<OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync([symbol], ["15m"], At(from), At(to.AddDays(1)), cancellationToken))
            if (PriceTurns.IsRegular(bar.Timestamp)) bars.Add(bar);
        return bars.OrderBy(bar => bar.Timestamp).Select(bar => new PriceCandle(bar.Timestamp, bar.Timestamp.AddMinutes(15), bar.Open, bar.High, bar.Low, bar.Close))
            .GroupBy(candle => TimeZoneInfo.ConvertTime(candle.Start, PriceTurns.NewYork).Date)
            .Select(day => new StudyDay(new(At(DateOnly.FromDateTime(day.Key)), day.Last().End, day.First().Open, day.Max(candle => candle.High), day.Min(candle => candle.Low), day.Last().Close), day.ToArray())).ToArray();
    }

    // Midnight in New York.
    private static DateTimeOffset At(DateOnly day) => day.ToDateTime(TimeOnly.MinValue) is var local ? new DateTimeOffset(local, PriceTurns.NewYork.GetUtcOffset(local)).ToUniversalTime() : default;

    /// <summary>Reads the options; every one is required and unknown ones are refused.</summary>
    internal static Request Parse(string[] args)
    {
        string[] names = ["--config", "--stocks", "--from", "--to", "--hold-days", "--out"];
        if (args.Length != names.Length * 2) throw new ArgumentException($"Give each of these once with a value: {String.Join(' ', names)}.");
        var options = args.Chunk(2).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        if (names.FirstOrDefault(name => !options.ContainsKey(name)) is { } missing) throw new ArgumentException($"{missing} is missing.");
        var funds = options["--stocks"].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(item => item.Split('='))
            .ToDictionary(pair => pair is [{ Length: > 0 } stock, { Length: > 0 }] ? stock.ToUpperInvariant() : throw new ArgumentException("Give each stock with its fund, for example AAPL=XLK."), pair => pair[1].ToUpperInvariant(), StringComparer.Ordinal);
        return new(Path.GetFullPath(options["--config"]), funds, Day("--from"), Day("--to"), Int32.Parse(options["--hold-days"], NumberStyles.None, CultureInfo.InvariantCulture), Path.GetFullPath(options["--out"]));

        DateOnly Day(string name) => DateOnly.ParseExact(options[name], "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
