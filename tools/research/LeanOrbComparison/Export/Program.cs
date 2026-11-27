using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.Data.Csv;
using TradingFlow.Domain.Research;

int quietArg = Array.IndexOf(args, "--quiet");
int pathCount = quietArg < 0 ? args.Length : quietArg;
if (pathCount is not (6 or 8) || quietArg >= 0 && args.Length != pathCount + 5)
{
    Console.Error.WriteLine("Export <request.json> <request-sha256> <snapshot.json> <snapshot-sha256> <book-id> <new-output-directory> [original-data-root relocated-data-root] [--quiet report.json report-sha256 result.json result-sha256]");
    return 64;
}
var web = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
var request = await VerifiedJson(args[0], args[1]);
var snapshot = await VerifiedJson(args[2], args[3]);
if (snapshot.GetProperty("requestSha256").GetString() != args[1] ||
    snapshot.GetProperty("schemaVersion").GetInt32() != 1 || request.GetProperty("schemaVersion").GetInt32() != 1)
    throw new InvalidDataException("Snapshot does not bind the pinned request or has an unknown schema.");
var book = request.GetProperty("books").EnumerateArray().Single(b => b.GetProperty("bookId").GetString() == args[4]);
var run = book.GetProperty("run");
var strategy = book.GetProperty("strategies").EnumerateArray().Single();
var costs = run.GetProperty("portfolio");
var expected = new Dictionary<string,decimal> {
    ["startingCapital"]=10000, ["accountRiskBudgetPct"]=1, ["maxPositionNotionalPct"]=25, ["maxConcurrentPositions"]=4,
    ["fixedBuyFee"]=1, ["fixedSellFee"]=1, ["secFeeRate"]=0.0000278m, ["finraTafPerShare"]=0.000166m,
    ["finraTafCap"]=8.30m, ["maxBarParticipationPct"]=5, ["impactBpsAtMaxParticipation"]=0 };
if (strategy.GetProperty("strategyId").GetString() != "technical.opening-range-breakout" ||
    strategy.GetProperty("version").GetInt32() != 3 || strategy.GetProperty("execution").GetProperty("slippageBps").GetDecimal() != 10 ||
    run.GetProperty("engine").GetProperty("executionReplayPolicyId").GetString() != "intraday-rth5m-next-open-market-portfolio-v1" ||
    expected.Any(k => costs.GetProperty(k.Key).GetDecimal() != k.Value))
    throw new InvalidDataException("This comparison implements only the reviewed ORB next-open rules and cost profile.");
var symbols = run.GetProperty("tickers").EnumerateArray().Select(s => s.GetString()!).ToArray();
var resolvedStrategyHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(strategy)));
if (resolvedStrategyHash != "b86cdc305fc06d348a9c85aafdf284af6d5b8e200041ffd1688652ae8734561f" ||
    !symbols.Order(StringComparer.Ordinal).SequenceEqual(new[] { "BKSY", "BXDC", "MRVL", "OUST", "PATH" }))
    throw new InvalidDataException("Expected the frozen ORB 1.2.0 strategy and the five reviewed Group 2 symbols.");
var cutoff = request.GetProperty("evaluationCutoffUtc").GetDateTimeOffset();
var window = run.GetProperty("timeWindow");
if (window.GetProperty("start").GetDateTimeOffset() != new DateTimeOffset(2026, 10, 1, 4, 0, 0, TimeSpan.Zero) ||
    window.GetProperty("end").GetDateTimeOffset() != new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero) ||
    cutoff != window.GetProperty("end").GetDateTimeOffset() || window.GetProperty("warmupLookbackDays").GetInt32() != 29)
    throw new InvalidDataException("Unexpected October evaluation window or warm-up.");
using var boundary = ResearchObservationBoundary.Enter(cutoff);
var versions = snapshot.GetProperty("parts").EnumerateArray()
    .Select(p => p.GetProperty("version").Deserialize<PreparedMarketDataVersion>(web)!).ToArray();
var final = Path.GetFullPath(args[5]);
if (Directory.Exists(final) || File.Exists(final)) throw new IOException("Export destination already exists.");
var staging = Directory.CreateDirectory(final + ".pending-" + Guid.NewGuid().ToString("N"));
var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
var archive = pathCount == 8 ? new ArchivedSources(args[6], args[7]) : null;
var files = new Dictionary<string,string>();
try
{
    var calendarVersion = versions.Single(v => v.IsCalendar);
    var calendar = archive is null ? await CachedMarketDataProvider.ReadPreparedCalendarAsync(calendarVersion, default) :
        await archive.CalendarAsync(calendarVersion);
    var sessions = calendar.Values.Where(s => s.IsTradingDay).OrderBy(s => s.TradeDate).ToArray();
    if (sessions.Length == 0) throw new InvalidDataException("Empty prepared calendar.");
    DateTimeOffset Utc(DateOnly date, TimeOnly time) => TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time), zone);
    await WriteCsv("sessions.csv", "date,openUtc,closeUtc", sessions.Select(s =>
        FormattableString.Invariant($"{s.TradeDate:yyyy-MM-dd},{Utc(s.TradeDate,s.RegularOpen):O},{Utc(s.TradeDate,s.RegularClose):O}")));
    var sources = new List<object>();
    var present = new HashSet<(string,DateTimeOffset)>();
    foreach (var symbol in symbols)
    foreach (var frame in new[] { "5m", "1d" })
    {
        var version = versions.Single(v => v.Ticker == symbol && v.Timeframe == frame);
        if (version.DataFeed != "sip" || version.AdjustmentPolicy != "all" || version.EndUtc > cutoff)
            throw new InvalidDataException("The source differs from the approved SIP adjustment or cutoff.");
        var bars = archive is null ? await CachedMarketDataProvider.ReadPreparedBarsAsync(version, 1_000_000, default) :
            await archive.BarsAsync(version);
        var filtered = bars.Where(bar => {
            if (frame == "1d") return true;
            var local = TimeZoneInfo.ConvertTime(bar.Timestamp, zone);
            var date = DateOnly.FromDateTime(local.DateTime);
            if (!calendar.TryGetValue(date, out var schedule)) throw new InvalidDataException("Bar outside prepared calendar.");
            var time = TimeOnly.FromDateTime(local.DateTime);
            return schedule.IsTradingDay && time >= schedule.RegularOpen && time < schedule.RegularClose;
        }).ToArray();
        if (!filtered.Select(b => b.Timestamp).SequenceEqual(filtered.Select(b => b.Timestamp).Distinct().Order()))
            throw new InvalidDataException("Unordered or duplicate timestamps in pinned input.");
        await WriteCsv($"{symbol}.{frame}.csv", "symbol,timeUtc,open,high,low,close,volume", filtered.Select(b =>
            FormattableString.Invariant($"{symbol},{b.Timestamp.UtcDateTime:O},{b.Open},{b.High},{b.Low},{b.Close},{b.Volume}")));
        if (frame == "5m") foreach (var bar in filtered) present.Add((symbol,bar.Timestamp));
        sources.Add(new { symbol, frame, version.RequestSha256, version.ManifestSha256, version.ContentSha256,
            version.RowCount, exportedRows = filtered.Length, version.OmittedSubDailyIntervalsMeanNoQualifyingTrades });
    }
    if (quietArg >= 0)
    {
        var quiet = await VerifiedJson(args[quietArg+1],args[quietArg+2]);
        var result = await VerifiedJson(args[quietArg+3], args[quietArg+4]);
        var jobDir = Directory.GetParent(Path.GetFullPath(args[quietArg+3]))?.Parent?.Name;
        if (!Guid.TryParse(jobDir, out var jobId) || !Guid.TryParse(args[4], out var bookId) || jobId != bookId ||
            result.GetProperty("PreparedMarketData").GetProperty("SnapshotSha256").GetString() != args[3] ||
            quiet.GetProperty("runName").GetString() != result.GetProperty("RunName").GetString() ||
            quiet.GetProperty("conditionTable").GetString() != "sip-non-price-setting-conditions-v1")
            throw new InvalidDataException("Quiet-interval evidence is not for this run and condition table.");
        var rows = new List<string>();
        foreach (var stock in quiet.GetProperty("stocks").EnumerateObject())
        {
            if (!symbols.Contains(stock.Name)) throw new InvalidDataException("Foreign quiet-evidence symbol.");
            foreach (var stamp in stock.Value.GetProperty("confirmedQuietIntervalsUtc").EnumerateArray())
            {
                var time = stamp.GetDateTimeOffset();
                if (present.Contains((stock.Name,time))) throw new InvalidDataException("Quiet interval overlaps an observed bar.");
                rows.Add($"{stock.Name},{time.UtcDateTime:O}");
            }
        }
        await WriteCsv("quiet-intervals.csv","symbol,timeUtc",rows.Order(StringComparer.Ordinal));
    }
    var report = new { kind = "TradingFlow prepared book", bookId = args[4], requestSha256 = args[1],
        snapshotSha256 = args[3], symbols, start = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(window.GetProperty("start").GetDateTimeOffset(), zone).DateTime),
        end = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(window.GetProperty("end").GetDateTimeOffset(), zone).DateTime),
        evaluationCutoffUtc = cutoff, costs, slippageBps=10, quietEvidenceSha256=quietArg < 0 ? null : args[quietArg+2],
        originalDataRoot = archive?.OriginalRoot, relocatedDataRoot = archive?.RelocatedRoot, sources, files };
    await File.WriteAllBytesAsync(Path.Combine(staging.FullName,"input.json"), JsonSerializer.SerializeToUtf8Bytes(report, web));
    Directory.Move(staging.FullName, final);
    Console.WriteLine(final);
}
finally
{
    if (Directory.Exists(staging.FullName)) staging.Delete(true);
}
return 0;

// Compute an independent checksum while publishing each canonical cohort file.
async Task WriteCsv(string name, string header, IEnumerable<string> rows)
{
    var path = Path.Combine(staging.FullName, name);
    await using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)) { NewLine = "\n" })
    {
        await writer.WriteLineAsync(header);
        foreach (var row in rows) await writer.WriteLineAsync(row);
    }
    await using var file = File.OpenRead(path);
    files.Add(name, Convert.ToHexStringLower(await SHA256.HashDataAsync(file)));
}

// Read one immutable serialization only when its supplied evidence digest matches.
static async Task<JsonElement> VerifiedJson(string path, string hash)
{
    var bytes = await File.ReadAllBytesAsync(path);
    if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash) throw new InvalidDataException("Evidence hash mismatch: " + path);
    return JsonSerializer.Deserialize<JsonElement>(bytes);
}
