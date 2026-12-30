using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>The newest sale order of a position and what Alpaca last reported about it. A position closed without one left by the stop attached to its purchase or by a sale outside this buyer.</summary>
public sealed record CohortSaleOrder(string ClientOrderId, bool IsStop, string? Status, decimal? FilledQuantity, decimal? FilledAveragePrice);

/// <summary>
/// What was decided about one held stock at one check: "hold", "sell" or "unknown", or "closed" when the position is gone. Reasons are all reasons to sell in the
/// order in which they are checked, MissingInputs says why nobody knows. Bid and ask are only there when a sale asked for them.
/// </summary>
public sealed record CohortSaleDecision(string Cohort, string PositionId, string Symbol, int Quantity, string Action, IReadOnlyList<string> Reasons, IReadOnlyList<string> MissingInputs)
{
    public string Kind { get; init; } = "decision";
    public string DecisionId { get; init; } = String.Empty;
    public DateTimeOffset DecidedAtUtc { get; init; }
    public string RuleVersion { get; init; } = CohortDecisionLog.RuleVersion;
    public string? ListSha256 { get; init; }
    public string? ListDecisionDate { get; init; }
    public string? ListEntryDate { get; init; }
    public string? MarketWindow { get; init; }
    public bool TrialRun { get; init; }
    public decimal? Bid { get; init; }
    public decimal? Ask { get; init; }
    public DateTimeOffset? QuoteAtUtc { get; init; }
    public string? SaleStatus { get; init; }
    public string? SaleDetail { get; init; }
    public CohortSaleOrder? Order { get; init; }
}

/// <summary>
/// How the session was checked so far: "checks" every few minutes, "day_end" once after the close. PositionsExpected counts every position held at any check,
/// PositionsWritten those with a line. LongestPauseSeconds is the longest time without a check during regular hours, from the open to the close; while the site was
/// off or the checks failed it grows. A restart can lose the count of the checks of the last five minutes, never a pause. Only a file with "day_end", equal counts, no failed write and a short longest pause shows that a stock without a "sell" line
/// had no reason to be sold.
/// </summary>
public sealed record CohortDecisionProgress(
    string Kind, DateOnly Session, DateTimeOffset WrittenAtUtc, DateTimeOffset? FirstCheckUtc, DateTimeOffset? LastCheckUtc, int Checks, int LongestPauseSeconds, int PositionsExpected, int PositionsWritten, int FailedWrites);

/// <summary>
/// Writes down what the automatic paper buyer decided about its held stocks, one file for each session. It decides nothing itself. A line is added when a decision is
/// new or differs from the last one of that position, because the same check runs every minute. A failed write is kept as a problem and never stops the buyer.
/// </summary>
public sealed class CohortDecisionLog(string folder, ILogger<CohortDecisionLog> logger)
{
    /// <summary>The version of the sale reasons and their order in the engine. Raise it when they change.</summary>
    public const string RuleVersion = "cohort-sale-reasons-1";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HashSet<string> expected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CohortSaleDecision> last = new(StringComparer.Ordinal);
    private static readonly TimeSpan BetweenProgress = TimeSpan.FromMinutes(5);
    private DateOnly? session;
    private bool isRead, isEnded;
    private int checks, failedWrites;
    private DateTimeOffset? firstCheck, lastCheck, lastProgress;
    private TimeSpan longestPause;

    /// <summary>Why the record is incomplete, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>Records one check. After the close of the session it writes the last line instead, once. Whatever fails here, also in <paramref name="read"/>, only becomes the problem of the record.</summary>
    public void Record(CohortMarketSession? today, DateTimeOffset nowUtc, Func<IReadOnlyList<CohortSaleDecision>> read)
    {
        if (today is null) return;
        if (session != today.TradeDate) Begin(today.TradeDate);
        try
        {
            if (!isRead) ReadEarlierLines();
            if (isEnded) return;
            var decisions = read();
            expected.UnionWith(decisions.Where(decision => decision.Action != "closed").Select(decision => decision.PositionId));
            NotePause(today, nowUtc);
            if (nowUtc < today.CloseUtc)
            {
                (checks, firstCheck, lastCheck) = (checks + 1, firstCheck ?? nowUtc, nowUtc);
                foreach (var decision in WithClosed(decisions)) WriteWhenNew(decision with { DecidedAtUtc = nowUtc });
                if (lastProgress is { } before && nowUtc - before < BetweenProgress) return;
                Append(ProgressOf("checks", nowUtc));
                lastProgress = nowUtc;
                return;
            }

            // The sales of the last minutes are known only now.
            foreach (var decision in WithClosed(decisions).Where(decision => decision.Action == "closed")) WriteWhenNew(decision with { DecidedAtUtc = nowUtc });
            Append(ProgressOf("day_end", nowUtc));
            isEnded = true;
        }
        catch (Exception error)
        {
            failedWrites++;
            // The next check writes the count down at once, so that a restart cannot lose it.
            lastProgress = null;
            Problem = $"The record of sale decisions could not be written ({error.Message}). Selling and stops go on.";
            logger.LogWarning(error, "The record of sale decisions of {Session} could not be written.", today.TradeDate);
        }
    }

    // The state of the session so far.
    private CohortDecisionProgress ProgressOf(string kind, DateTimeOffset nowUtc) =>
        new(kind, session!.Value, nowUtc, firstCheck, lastCheck, checks, (int)longestPause.TotalSeconds, expected.Count, last.Count, failedWrites);

    // Measures the regular hours since the last check, or since the open when there was none.
    private void NotePause(CohortMarketSession today, DateTimeOffset nowUtc)
    {
        var from = lastCheck > today.OpenUtc ? lastCheck.Value : today.OpenUtc;
        var pause = (nowUtc < today.CloseUtc ? nowUtc : today.CloseUtc) - from;
        if (pause > longestPause) longestPause = pause;
    }

    // Forgets the session before. The counts of a session stay when its file cannot be opened at first, so that the failure is still in the last line.
    private void Begin(DateOnly day)
    {
        expected.Clear();
        (session, isRead, isEnded, checks, failedWrites, firstCheck, lastCheck, lastProgress, longestPause, Problem) = (day, false, false, 0, 0, null, null, null, TimeSpan.Zero, null);
    }

    // Continues the session's file after a restart, so that nothing is written twice and the last line counts everything.
    private void ReadEarlierLines()
    {
        last.Clear();
        Directory.CreateDirectory(folder);
        var path = PathOf(session!.Value);
        var failedBefore = 0;
        var cutLines = 0;
        foreach (var line in File.Exists(path) ? File.ReadLines(path) : [])
        {
            // A line that a crash cut off or damaged is counted as a failed write; the next line starts on its own.
            if (ReadLine(line) is not { } read)
            {
                cutLines++;
                continue;
            }

            if (read.Progress is { } progress)
            {
                (firstCheck, lastCheck, checks, longestPause, failedBefore) = (progress.FirstCheckUtc, progress.LastCheckUtc, progress.Checks, TimeSpan.FromSeconds(progress.LongestPauseSeconds), progress.FailedWrites);
                isEnded = progress.Kind == "day_end";
                cutLines = 0; // Counted in this line already.
                continue;
            }

            var decision = read.Decision!;
            last[decision.PositionId] = decision;
            expected.Add(decision.PositionId);
            firstCheck ??= decision.DecidedAtUtc;
            lastCheck = decision.DecidedAtUtc;
        }

        failedWrites += failedBefore + cutLines;
        isRead = true;
    }

    // One line as what it is, or null when it cannot be read.
    private static (CohortDecisionProgress? Progress, CohortSaleDecision? Decision)? ReadLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.GetProperty("kind").GetString() is "day_end" or "checks"
                ? (document.Deserialize<CohortDecisionProgress>(Json), null)
                : document.Deserialize<CohortSaleDecision>(Json) is { PositionId: not null } decision ? (null, decision) : null;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    // Adds a line for every position that was there at an earlier check of this session and is gone now.
    private IEnumerable<CohortSaleDecision> WithClosed(IReadOnlyList<CohortSaleDecision> decisions)
    {
        var held = decisions.Where(decision => decision.Action != "closed").Select(decision => decision.PositionId).ToHashSet(StringComparer.Ordinal);
        var known = decisions.Where(decision => decision.Action == "closed").ToDictionary(decision => decision.PositionId, StringComparer.Ordinal);
        var gone = last.Values.Where(earlier => earlier.Action != "closed" && !held.Contains(earlier.PositionId)).Select(earlier => (known.GetValueOrDefault(earlier.PositionId) ?? earlier) with
        {
            Action = "closed", Reasons = earlier.Reasons, MissingInputs = [], Quantity = earlier.Quantity, Bid = null, Ask = null, QuoteAtUtc = null, SaleStatus = null, SaleDetail = null
        });
        return decisions.Where(decision => decision.Action != "closed").Concat(gone.ToArray());
    }

    // Writes a decision unless the last line of this position says the same. A changed price alone is no new decision.
    private void WriteWhenNew(CohortSaleDecision decision)
    {
        var content = ContentOf(decision);
        if (last.TryGetValue(decision.PositionId, out var before) && ContentOf(before) == content) return;
        var written = decision with { DecisionId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{decision.DecidedAtUtc:O}|{content}")))[..24] };
        Append(written);
        last[decision.PositionId] = written;
    }

    // Everything of a decision that makes it another one.
    private static string ContentOf(CohortSaleDecision decision) =>
        JsonSerializer.Serialize(decision with { DecisionId = String.Empty, DecidedAtUtc = default, Bid = null, Ask = null, QuoteAtUtc = null, MarketWindow = null }, Json);

    // Adds one line. After a line that was cut off it begins on a new one.
    private void Append<T>(T line)
    {
        using var file = new FileStream(PathOf(session!.Value), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var isCut = file.Length > 0 && file.Seek(-1, SeekOrigin.End) >= 0 && file.ReadByte() != '\n';
        file.Seek(0, SeekOrigin.End);
        file.Write(Encoding.UTF8.GetBytes((isCut ? "\n" : String.Empty) + JsonSerializer.Serialize(line, Json) + "\n"));
        file.Flush(flushToDisk: true);
    }

    private string PathOf(DateOnly day) => Path.Combine(folder, $"{day:yyyy-MM-dd}.jsonl");
}
