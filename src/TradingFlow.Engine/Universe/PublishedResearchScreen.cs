using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Regime;

namespace TradingFlow.Engine.Universe;

/// <summary>The published inputs of a research screen: dataset IDs from the immutable evidence catalog.</summary>
public sealed record ResearchScreenInputs(
    string DailyBarsDatasetId,
    string CorporateActionsDatasetId,
    string? OpeningBarsDatasetId,
    string? ExchangeSessionsDatasetId,
    // Frozen security-master snapshot whose listing exchanges runs on this screen read (Nasdaq home-market regime rule).
    // Left out of manifests when unset, so earlier screens keep their exact bytes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SecurityMasterDatasetId = null);

/// <summary>The daily screen rules of a published screen, spelled as the command options (price basis as text).</summary>
public sealed record ResearchScreenRuleValues(decimal MinPrice, string PriceBasis, int AverageSessions, decimal? MinAverageVolume,
    decimal? MinAverageDollarVolume, int? AtrPeriod, decimal? MinAtr, int MinHistorySessions,
    // Left out of manifests when unused, so screens without these rules publish byte-identical manifests as before.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinAverageRangePercent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxAverageRangePercent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequirePriceAboveSma200 = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireStage2Template = false)
{
    /// <summary>Records every value of the shared daily screen rules (earlier screens read omitted fields as null/false).</summary>
    public static ResearchScreenRuleValues From(DailyScreenRules rules) => new(rules.MinPrice, DailyScreenRules.PriceBasisName(rules.PriceBasis),
        rules.AverageLookbackSessions, rules.MinAverageShareVolume, rules.MinAverageDollarVolume, rules.AtrPeriod, rules.MinAtr, rules.MinHistorySessions,
        rules.MinAverageRangePercent, rules.MaxAverageRangePercent, rules.RequirePriceAboveSma200, rules.RequireStage2Template);
}

/// <summary>The ranking rules of a published screen, spelled as the command options (average as text).</summary>
public sealed record ResearchRankingRuleValues(string Measure, int BaselineSessions, string BaselineAverage, decimal MinRelativeVolume, int MaxPerSession)
{
    /// <summary>Records every value of the shared ranking rules.</summary>
    public static ResearchRankingRuleValues From(DailyRankingRules rules) => new(rules.Measure, rules.BaselineSessions,
        DailyRankingRules.AverageName(rules.BaselineAverage), rules.MinRelativeVolume, rules.MaxMembersPerSession);
}

/// <summary>
/// The split rule of a screen: a stock is left out on any day whose <see cref="LookbackSessions"/>-session look-back contains
/// a split known by that day (reason split_in_lookback); <see cref="ExcludedStockDays"/> counts those eligible days.
/// <see cref="SuspectedUnrecordedSplitDays"/> counts eligible days left out because the same look-back holds an overnight
/// jump (open 45% below or 90% above the previous close) with no recorded split (reason suspected_unrecorded_split).
/// </summary>
public sealed record ResearchScreenSplitRule(int? LookbackSessions, int ExcludedStockDays, int SuspectedUnrecordedSplitDays = 0,
    // Complete-stocks rule (--require-complete-from): only stocks with a bar on every exchange session from this date to the
    // window end, no recorded split and no suspected unrecorded split are screened; omitted when the rule was not used.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DateOnly? CompleteStocksFrom = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? CompleteStocks = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? IncompleteStocks = null);

/// <summary>
/// A rank tier: on each session only eligible stocks ranked <see cref="FromRank"/> to <see cref="ToRank"/> (1 = highest) by
/// <see cref="Measure"/> are kept; ties go by symbol. Every measure uses only earlier sessions. The default is the screen's
/// average dollar volume (a liquidity tier); <see cref="Return12Minus1"/> ranks by past return (a momentum tier).
/// </summary>
public sealed record ResearchScreenLiquidityTier(
    int FromRank,
    int ToRank,
    string Measure = ResearchScreenLiquidityTier.AverageDollarVolume,
    // Optional broad-market cross-sectional percentile floor (e.g., 80 for Minervini RS >= 80); omitted when unused.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinPercentile = null)
{
    public const string AverageDollarVolume = "average_dollar_volume";

    /// <summary>
    /// Return from the close 252 sessions before the latest prior close to the close 21 sessions before it (12 months skipping
    /// the most recent month, Faber 2010 / Antonacci 2014), on the session's split basis. Needs 253 earlier sessions.
    /// </summary>
    public const string Return12Minus1 = "return_12_1";

    /// <summary>
    /// IBD/Minervini weighted Relative Strength raw score across completed prior sessions on the session's split basis:
    /// 0.40 * R(63d) + 0.20 * R(126d) + 0.20 * R(189d) + 0.20 * R(252d). Needs 253 earlier sessions.
    /// </summary>
    public const string MinerviniRs = "minervini_rs";
}

/// <summary>One causal T-1 broad-market breadth observation computed over liquid US stocks before strategy filters.</summary>
public sealed record MarketBreadthObservation(
    DateOnly SessionDate,
    int LiquidCount,
    int AboveSma50Count,
    decimal PctAboveSma50,
    int Stage2Count,
    decimal PctStage2);

/// <summary>Verified frozen T-1 market-breadth series read from a published research screen.</summary>
public sealed record FrozenBreadthSnapshot(
    IReadOnlyDictionary<DateOnly, MarketBreadthObservation> Observations,
    string FileSha256,
    DateOnly? ProtectedCutoffDate = null);

/// <summary>A file named in the manifest with its SHA-256 (lower-case hex of its exact bytes).</summary>
public sealed record ResearchScreenFile(string FileName, string Sha256);

/// <summary>
/// Verified frozen FRED VIXCLS closes read from a published research screen, along with the verified SHA-256 hashes of
/// both the CSV file and its download receipt and any protected research observation cutoff date applied.
/// </summary>
public sealed record FrozenVixSnapshot(
    VixCloseSeries Closes,
    string FileSha256,
    string ReceiptSha256,
    DateOnly? ProtectedCutoffDate = null);

/// <summary>
/// screen-manifest.json, written by research-daily-screen beside its outputs: schema and code version, input dataset IDs,
/// every screen and ranking rule value, the window, the fund-exclusion file with its SHA-256 and the SHA-256 of every output
/// file. Holds no clock reading, so identical inputs publish identical bytes.
/// </summary>
public sealed record ResearchScreenManifest(
    int SchemaVersion,
    string CodeVersion,
    DateOnly From,
    DateOnly To,
    ResearchScreenInputs Inputs,
    ResearchScreenRuleValues ScreenRules,
    ResearchRankingRuleValues? RankingRules,
    string IssuerIdentityBasis,
    ResearchScreenFile? FundExclusion,
    IReadOnlyDictionary<string, string> Outputs,
    // The split look-back rule and how many eligible stock-days it left out; omitted when the rule was not used.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ResearchScreenSplitRule? SplitRule = null,
    // The liquidity tier applied after the screen rules (ranks by 20-day average dollar volume); omitted when not used.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ResearchScreenLiquidityTier? LiquidityTier = null,
    // The fixed symbol list a screen was limited to (--include-symbols), with its SHA-256; omitted when not used.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ResearchScreenFile? IncludedSymbols = null)
{
    public const int CurrentSchemaVersion = 1;
    public const string CodeVersionName = "research-daily-screen-manifest-v1";
    public const string FileName = "screen-manifest.json";
    public const string EligibleListFileName = "eligible.csv";
    public const string EligibleCountsFileName = "daily-counts.csv";
    public const string RankedListFileName = "ranked-daily-list.csv";
    public const string RankedCountsFileName = "ranked-daily-counts.csv";

    /// <summary>FRED's VIXCLS file as downloaded with --fred-vix (exact bytes), read by backtests for VIX sizing.</summary>
    public const string FredVixFileName = "fred-vixcls.csv";
    /// <summary>The download receipt of <see cref="FredVixFileName"/>: URL, request time, HTTP status, size and date range.</summary>
    public const string FredVixReceiptFileName = "fred-vixcls-receipt.json";
    /// <summary>Optional causal T-1 market-breadth series emitted when --write-breadth or Minervini RS ranking runs.</summary>
    public const string MarketBreadthFileName = "market-breadth.csv";

    /// <summary>The output files research-daily-screen may write, in publication order.</summary>
    public static readonly IReadOnlyList<string> OutputFileNames =
        ["eligible.csv", "daily-counts.csv", RankedListFileName, RankedCountsFileName, "ranked-daily-exclusions.csv", "split-exclusions.csv",
            "incomplete-stocks.csv", MarketBreadthFileName, FredVixFileName, FredVixReceiptFileName];

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Writes the manifest into <paramref name="folder"/> after hashing every output file present there, and returns its
    /// SHA-256. Called once all outputs are complete, so the fingerprints describe the published bytes. A split rule is
    /// recorded only when it was applied.
    /// </summary>
    public static async Task<string> PublishAsync(string folder, ResearchScreenInputs inputs, DailyScreenRules screen,
        DailyRankingRules? ranking, DateOnly from, DateOnly to, string issuerIdentityBasis, string? fundExclusionPath,
        CancellationToken cancellationToken, ResearchScreenSplitRule? splitRule = null, ResearchScreenLiquidityTier? liquidityTier = null,
        string? includedSymbolsPath = null)
    {
        var outputs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in OutputFileNames.Where(name => File.Exists(Path.Combine(folder, name))))
            outputs[name] = await Sha256FileAsync(Path.Combine(folder, name), cancellationToken);
        var exclusion = fundExclusionPath is null ? null
            : new ResearchScreenFile(Path.GetFileName(fundExclusionPath), await Sha256FileAsync(fundExclusionPath, cancellationToken));
        var manifest = new ResearchScreenManifest(CurrentSchemaVersion, CodeVersionName, from, to, inputs, ResearchScreenRuleValues.From(screen),
            ranking is null ? null : ResearchRankingRuleValues.From(ranking), issuerIdentityBasis, exclusion, outputs,
            splitRule is { LookbackSessions: not null } ? splitRule : null, liquidityTier,
            includedSymbolsPath is null ? null
                : new ResearchScreenFile(Path.GetFileName(includedSymbolsPath), await Sha256FileAsync(includedSymbolsPath, cancellationToken)));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        await File.WriteAllBytesAsync(Path.Combine(folder, FileName), bytes, cancellationToken);
        return Sha256(bytes);
    }

    /// <summary>Lower-case hex SHA-256 of a file's exact bytes, read as a stream.</summary>
    public static async Task<string> Sha256FileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    /// <summary>Lower-case hex SHA-256 of bytes.</summary>
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

/// <summary>
/// A published research screen read back for backtests: the manifest, its SHA-256 and the ranked list. Every output named in
/// the manifest is re-hashed and must match, so a changed byte anywhere refuses the screen. Only reads files.
/// </summary>
public sealed class PublishedResearchScreen
{
    private const string EligibleFileName = ResearchScreenManifest.EligibleListFileName;
    private readonly IReadOnlyDictionary<string, HashSet<DateOnly>> eligibleDays;

    private PublishedResearchScreen(string folder, string manifestSha256, ResearchScreenManifest manifest,
        IReadOnlyList<RankedSessionMember> members, IReadOnlyDictionary<DateOnly, int> qualified,
        IReadOnlyDictionary<string, HashSet<DateOnly>> eligibleDays)
    {
        Folder = folder;
        ManifestSha256 = manifestSha256;
        Manifest = manifest;
        Members = members;
        QualifiedCounts = qualified;
        this.eligibleDays = eligibleDays;
    }

    public string Folder { get; }
    public string Name => Path.GetFileName(Folder);
    public string ManifestPath => Path.Combine(Folder, ResearchScreenManifest.FileName);
    public string ManifestSha256 { get; }

    /// <summary>True when the screen ranks each session (stocks in play); otherwise members are each day's eligible stocks.</summary>
    public bool IsRanked => Manifest.RankingRules is not null;

    /// <summary>The file that decides membership: the ranked list, or eligible.csv for a screen without a ranking.</summary>
    public string MembershipListFileName => IsRanked ? ResearchScreenManifest.RankedListFileName : EligibleFileName;

    /// <summary>SHA-256 of the membership list (the ranked list, or eligible.csv when the screen does not rank).</summary>
    public string RankedListSha256 => Manifest.Outputs[MembershipListFileName];
    public ResearchScreenManifest Manifest { get; }

    /// <summary>Every row of the ranked list, in file order (session, then rank).</summary>
    public IReadOnlyList<RankedSessionMember> Members { get; }

    /// <summary>Per session, how many stocks met the minimum relative volume (from ranked-daily-counts.csv).</summary>
    public IReadOnlyDictionary<DateOnly, int> QualifiedCounts { get; }

    /// <summary>True when the folder holds a manifest; reading it may still fail its fingerprint checks.</summary>
    public static bool IsPublished(string folder) => File.Exists(Path.Combine(folder, ResearchScreenManifest.FileName));

    /// <summary>
    /// Reads and verifies a published screen. Refuses a manifest whose SHA-256 differs from <paramref name="expectedManifestSha256"/>
    /// (when given), an output whose bytes differ from the manifest, and a screen without a ranked list.
    /// </summary>
    public static PublishedResearchScreen Read(string folder, string? expectedManifestSha256 = null, bool verifyHistoricalMembership = false)
    {
        var full = Path.GetFullPath(folder);
        var (manifest, manifestSha, _) = ReadDefinition(full, expectedManifestSha256);
        if (TradingFlow.Domain.Research.ResearchObservationBoundary.Current is { } cutoff)
        {
            var lastFullyVisible = TimeZoneInfo.ConvertTime(cutoff, VixRegime.NewYorkTimeZone);
            if (manifest.To >= DateOnly.FromDateTime(lastFullyVisible.DateTime))
                throw new InvalidDataException("The published screen includes protected membership dates. Use a separately published development-only list.");
        }
        var membershipFile = manifest.RankingRules is null ? EligibleFileName : ResearchScreenManifest.RankedListFileName;
        var verified = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, sha) in manifest.Outputs)
        {
            var bytes = File.ReadAllBytes(Path.Combine(full, name));
            var actual = ResearchScreenManifest.Sha256(bytes);
            if (!actual.Equals(sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException((expectedManifestSha256 is null ? "The research screen changed after publication: "
                    : "The ranked list changed since the plan was saved: ") + $"'{name}' in research screen " +
                    $"'{Path.GetFileName(full)}' has SHA-256 {actual}, its manifest records {sha}.");
            if (name == membershipFile || name == ResearchScreenManifest.RankedCountsFileName ||
                verifyHistoricalMembership && (name == EligibleFileName || name == ResearchScreenManifest.EligibleCountsFileName))
                verified.Add(name, bytes);
        }
        var eligible = verified.TryGetValue(EligibleFileName, out var eligibleBytes)
            ? ReadEligibleDays(eligibleBytes) : new Dictionary<string, HashSet<DateOnly>>();
        if (verifyHistoricalMembership)
            RequireEligibleCounts(manifest, verified, eligible);
        if (manifest.RankingRules is null)
            return new(full, manifestSha, manifest, [], new Dictionary<DateOnly, int>(), eligible);
        // The counts file is read only when the manifest fingerprints it; an unlisted file there is never trusted.
        var members = ReadMembers(verified[membershipFile]);
        var counts = verified.GetValueOrDefault(ResearchScreenManifest.RankedCountsFileName);
        if (verifyHistoricalMembership)
            RequireRankedCounts(manifest, counts, members, eligible);
        return new(full, manifestSha, manifest, members, counts is null ? new Dictionary<DateOnly, int>() : ReadQualified(counts), eligible);
    }

    /// <summary>Checks published daily member counts when present and rejects any dated row outside the manifest.</summary>
    private static void RequireEligibleCounts(ResearchScreenManifest manifest, IReadOnlyDictionary<string, byte[]> verified,
        IReadOnlyDictionary<string, HashSet<DateOnly>> eligible)
    {
        var observed = eligible.Values.SelectMany(days => days).CountBy(day => day).ToDictionary();
        if (observed.Keys.Any(day => day < manifest.From || day > manifest.To))
            throw new InvalidDataException("The historical daily screen contains a member outside its declared date range.");
        if (!verified.TryGetValue(ResearchScreenManifest.EligibleCountsFileName, out var bytes)) return;
        var counts = ReadCsv(bytes, ResearchScreenManifest.EligibleCountsFileName, "session_date", "eligible")
            .ToDictionary(row => Date(row[0]), row => Int(row[1]));
        if (counts.Any(pair => pair.Key < manifest.From || pair.Key > manifest.To || pair.Value != observed.GetValueOrDefault(pair.Key)) ||
            observed.Keys.Any(day => !counts.ContainsKey(day)))
            throw new InvalidDataException("The historical daily screen's eligible counts do not match the dated member rows.");
    }

    /// <summary>Checks that the completed-opening list used only dated eligible stocks and matches its recorded counts.</summary>
    private static void RequireRankedCounts(ResearchScreenManifest manifest, byte[]? bytes, IReadOnlyList<RankedSessionMember> members,
        IReadOnlyDictionary<string, HashSet<DateOnly>> eligible)
    {
        if (bytes is null)
            throw new InvalidDataException("The historical opening-volume ranking needs its published dated counts.");
        var counts = ReadCsv(bytes, ResearchScreenManifest.RankedCountsFileName, "session_date", "qualified", "selected")
            .ToDictionary(row => Date(row[0]), row => (Qualified: Int(row[1]), Selected: Int(row[2])));
        var selected = members.ToLookup(member => member.Session);
        var rules = manifest.RankingRules!;
        if (counts.Count == 0 || counts.Any(pair => pair.Key < manifest.From || pair.Key > manifest.To ||
                pair.Value.Selected < 0 || pair.Value.Selected > Math.Min(pair.Value.Qualified, rules.MaxPerSession) ||
                pair.Value.Selected != selected[pair.Key].Count()) || selected.Any(day => !counts.ContainsKey(day.Key)))
            throw new InvalidDataException("The historical opening-volume counts do not match the dated ranked members.");
        foreach (var group in selected)
        {
            if (group.Select(member => member.Security.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Count() != group.Count() ||
                group.Select(member => member.Security.IssuerId).Distinct(StringComparer.Ordinal).Count() != group.Count() ||
                !group.Select(member => member.Rank).Order().SequenceEqual(Enumerable.Range(1, group.Count())) ||
                group.Any(member => !eligible.TryGetValue(member.Security.Symbol, out var days) || !days.Contains(group.Key) ||
                    member.OpeningVolume <= 0m || member.BaselineVolume <= 0m || member.RelativeVolume < rules.MinRelativeVolume))
                throw new InvalidDataException($"The opening-volume ranking for {group.Key:yyyy-MM-dd} has inconsistent ranks, volume, or first-stage membership.");
        }
    }

    /// <summary>
    /// The verified frozen VIX closes published with a screen (research-daily-screen --fred-vix): the manifest must match
    /// <paramref name="expectedManifestSha256"/>, must fingerprint both <see cref="ResearchScreenManifest.FredVixFileName"/>
    /// and <see cref="ResearchScreenManifest.FredVixReceiptFileName"/>, and both files' bytes must match their recorded hashes.
    /// Under a protected research boundary, closes on or after its New York date are dropped. Refuses a screen published
    /// without the VIX copy or receipt, naming the option that adds them.
    /// </summary>
    public static FrozenVixSnapshot ReadFrozenVix(string folder, string expectedManifestSha256)
    {
        var full = Path.GetFullPath(folder);
        var screenName = Path.GetFileName(full);
        var (manifest, _, _) = ReadDefinition(full, expectedManifestSha256);
        if (!manifest.Outputs.TryGetValue(ResearchScreenManifest.FredVixFileName, out var expectedCsvSha))
            throw new InvalidDataException($"Research screen '{screenName}' was published without a frozen VIX copy; VIX sizing " +
                "needs a screen published with research-daily-screen --fred-vix.");
        if (!manifest.Outputs.TryGetValue(ResearchScreenManifest.FredVixReceiptFileName, out var expectedReceiptSha))
            throw new InvalidDataException($"Research screen '{screenName}' was published without a frozen VIX receipt " +
                $"('{ResearchScreenManifest.FredVixReceiptFileName}'); VIX sizing needs a screen published with research-daily-screen --fred-vix.");

        var csvPath = Path.Combine(full, ResearchScreenManifest.FredVixFileName);
        var csvBytes = File.ReadAllBytes(csvPath);
        var actualCsvSha = ResearchScreenManifest.Sha256(csvBytes);
        if (!actualCsvSha.Equals(expectedCsvSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{ResearchScreenManifest.FredVixFileName}' in research screen '{screenName}' has " +
                $"SHA-256 {actualCsvSha}, its manifest records {expectedCsvSha}.");

        var receiptPath = Path.Combine(full, ResearchScreenManifest.FredVixReceiptFileName);
        var receiptBytes = File.ReadAllBytes(receiptPath);
        var actualReceiptSha = ResearchScreenManifest.Sha256(receiptBytes);
        if (!actualReceiptSha.Equals(expectedReceiptSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{ResearchScreenManifest.FredVixReceiptFileName}' in research screen '{screenName}' has " +
                $"SHA-256 {actualReceiptSha}, its manifest records {expectedReceiptSha}.");

        var closes = VixCloseSeries.ParseFredCsv(System.Text.Encoding.UTF8.GetString(csvBytes));
        DateOnly? protectedCutoffDate = null;
        if (TradingFlow.Domain.Research.ResearchObservationBoundary.Current is { } cutoff)
        {
            var nyCutoff = TimeZoneInfo.ConvertTime(cutoff, VixRegime.NewYorkTimeZone);
            protectedCutoffDate = DateOnly.FromDateTime(nyCutoff.DateTime);
            closes = closes.Before(protectedCutoffDate.Value);
        }
        return new FrozenVixSnapshot(closes, actualCsvSha, actualReceiptSha, protectedCutoffDate);
    }

    /// <summary>
    /// Reads and SHA-256-verifies <c>market-breadth.csv</c> from a published research screen, honoring any active
    /// protected research observation cutoff boundary. Refuses a screen published without causal breadth data.
    /// </summary>
    public static FrozenBreadthSnapshot ReadFrozenBreadth(string folder, string expectedManifestSha256)
    {
        var full = Path.GetFullPath(folder);
        var screenName = Path.GetFileName(full);
        var (manifest, _, _) = ReadDefinition(full, expectedManifestSha256);
        if (!manifest.Outputs.TryGetValue(ResearchScreenManifest.MarketBreadthFileName, out var expectedSha))
            throw new InvalidDataException($"Research screen '{screenName}' was published without '{ResearchScreenManifest.MarketBreadthFileName}'; " +
                "market-breadth gating requires a screen published with research-daily-screen --write-breadth true.");

        var csvPath = Path.Combine(full, ResearchScreenManifest.MarketBreadthFileName);
        var csvBytes = File.ReadAllBytes(csvPath);
        var actualSha = ResearchScreenManifest.Sha256(csvBytes);
        if (!actualSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{ResearchScreenManifest.MarketBreadthFileName}' in research screen '{screenName}' has " +
                $"SHA-256 {actualSha}, its manifest records {expectedSha}.");

        DateOnly? protectedCutoffDate = null;
        if (TradingFlow.Domain.Research.ResearchObservationBoundary.Current is { } cutoff)
        {
            var nyCutoff = TimeZoneInfo.ConvertTime(cutoff, VixRegime.NewYorkTimeZone);
            protectedCutoffDate = DateOnly.FromDateTime(nyCutoff.DateTime);
        }

        var observations = new Dictionary<DateOnly, MarketBreadthObservation>();
        var lines = System.Text.Encoding.UTF8.GetString(csvBytes).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split(',');
            if (cells.Length < 6)
                throw new InvalidDataException($"Malformed market-breadth.csv row (expected 6 columns): '{line}'.");
            var date = DateOnly.ParseExact(cells[0], "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (protectedCutoffDate is { } limit && date >= limit) continue;
            observations[date] = new MarketBreadthObservation(
                date,
                Int32.Parse(cells[1], CultureInfo.InvariantCulture),
                Int32.Parse(cells[2], CultureInfo.InvariantCulture),
                Decimal.Parse(cells[3], CultureInfo.InvariantCulture),
                Int32.Parse(cells[4], CultureInfo.InvariantCulture),
                Decimal.Parse(cells[5], CultureInfo.InvariantCulture));
        }

        return new FrozenBreadthSnapshot(observations, actualSha, protectedCutoffDate);
    }

    /// <summary>Reads only the frozen input and output fingerprints. Does not open a membership or observation file.</summary>
    public static (ResearchScreenManifest Manifest, string ManifestSha256, string MembershipSha256) ReadDefinition(
        string folder, string? expectedManifestSha256 = null)
    {
        var full = Path.GetFullPath(folder);
        var manifestBytes = File.ReadAllBytes(Path.Combine(full, ResearchScreenManifest.FileName));
        var manifestSha = ResearchScreenManifest.Sha256(manifestBytes);
        if (expectedManifestSha256 is not null && !manifestSha.Equals(expectedManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The ranked list changed since the plan was saved: research screen '{Path.GetFileName(full)}' " +
                $"now has manifest SHA-256 {manifestSha}, the plan recorded {expectedManifestSha256}.");
        var manifest = JsonSerializer.Deserialize<ResearchScreenManifest>(manifestBytes, ResearchScreenManifest.Json)
            ?? throw new InvalidDataException($"{ResearchScreenManifest.FileName} in '{full}' is empty.");
        var listFile = manifest.RankingRules is null ? EligibleFileName : ResearchScreenManifest.RankedListFileName;
        if (manifest.SchemaVersion != ResearchScreenManifest.CurrentSchemaVersion || manifest.Outputs is null ||
            !manifest.Outputs.TryGetValue(listFile, out var hash) || manifest.Outputs.Keys.Any(name => Path.GetFileName(name) != name))
            throw new InvalidDataException($"Research screen '{Path.GetFileName(full)}' has no {listFile} or an unsupported manifest schema.");
        return (manifest, manifestSha, hash);
    }

    /// <summary>Stocks selected (ranked, or eligible when the screen does not rank) on at least one session from <paramref name="from"/> to <paramref name="to"/> (New York dates), sorted.</summary>
    /// <summary>
    /// For an eligible-list screen: each pool stock's first eligible session in [from, to], and the number of the screen's
    /// sessions from that day through <paramref name="to"/> summed over the pool (the stock-sessions of daily bars a run
    /// requests after warm-up, since each stock is requested only from its first eligible day). The screen's sessions are the
    /// dates on which it lists at least one stock. Empty and zero for a ranked screen.
    /// </summary>
    public (IReadOnlyDictionary<string, DateOnly> FirstEligible, long StockSessions) EligibleSpan(DateOnly from, DateOnly to)
    {
        RequireWindow(from, to);
        if (IsRanked) return (new Dictionary<string, DateOnly>(), 0);
        var sessions = eligibleDays.Values.SelectMany(days => days).Where(day => day >= from && day <= to).Distinct().Order().ToArray();
        var first = eligibleDays.Select(pair => (pair.Key, Days: pair.Value.Where(day => day >= from && day <= to).ToArray()))
            .Where(item => item.Days.Length > 0).ToDictionary(item => item.Key, item => item.Days.Min(), StringComparer.Ordinal);
        var total = first.Values.Sum(day => (long)(sessions.Length - Array.BinarySearch(sessions, day)));
        return (first, total);
    }

    public IReadOnlyList<string> PoolSymbols(DateOnly from, DateOnly to)
    {
        RequireWindow(from, to);
        var symbols = IsRanked
            ? Members.Where(member => member.Session >= from && member.Session <= to).Select(member => member.Security.Symbol)
            : eligibleDays.Where(pair => pair.Value.Any(day => day >= from && day <= to)).Select(pair => pair.Key);
        return symbols.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Refuses a window whose New York dates fall outside the screen's published From..To: sessions there were never ranked,
    /// so reading them as sessions without members would silently drop every stock.
    /// </summary>
    public void RequireWindow(DateOnly from, DateOnly to)
    {
        if (from < Manifest.From || to > Manifest.To)
            throw new InvalidOperationException($"The window {from:yyyy-MM-dd} to {to:yyyy-MM-dd} falls outside research screen '{Name}', " +
                $"which ranked sessions {Manifest.From:yyyy-MM-dd} to {Manifest.To:yyyy-MM-dd} only.");
    }

    /// <summary>
    /// The same per-session membership the in-run ranking builds: each session's ranked members from <paramref name="from"/>
    /// to <paramref name="to"/>, the published ranked lists, and membership known only from 09:35 New York. Exclusion reasons
    /// stay in the screen's ranked-daily-exclusions.csv, identified by the manifest SHA-256, rather than being copied.
    /// </summary>
    public UniverseMembership ToMembership(DateOnly from, DateOnly to)
    {
        RequireWindow(from, to);
        if (!IsRanked) return EligibleMembership(from, to);
        var window = Members.Where(member => member.Session >= from && member.Session <= to).ToArray();
        var days = window.GroupBy(member => member.Security.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(member => member.Session).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        // Every ranked session, including those where no stock met the minimum (they appear only in the counts file).
        var bySession = window.ToLookup(member => member.Session);
        var rankings = QualifiedCounts.Keys.Where(day => day >= from && day <= to).Union(bySession.Select(group => group.Key)).Order()
            .Select(day => new SessionRanking(day, bySession[day].OrderBy(member => member.Rank).ToArray(),
                QualifiedCounts.GetValueOrDefault(day, bySession[day].Count()), [])).ToArray();
        return new UniverseMembership(days)
        {
            SessionRankings = rankings,
            KnownFromNewYorkTime = HistoricalScreenerUniverseProvider.OpeningVolumeKnownAt
        };
    }

    /// <summary>
    /// Membership of a screen without a ranking: each session's eligible stocks from eligible.csv. It is decided from earlier
    /// sessions (and the session open when the rules use it), so no 09:35 restriction applies; the runner checks the price
    /// basis against the strategy's fills.
    /// </summary>
    private UniverseMembership EligibleMembership(DateOnly from, DateOnly to) => new(eligibleDays
        .Select(pair => (pair.Key, Days: pair.Value.Where(day => day >= from && day <= to).ToHashSet())).Where(item => item.Days.Count > 0)
        .ToDictionary(item => item.Key, item => item.Days, StringComparer.OrdinalIgnoreCase));

    /// <summary>Streams eligible.csv (session_date, ticker, ...) into each stock's eligible sessions; a malformed row fails.</summary>
    private static IReadOnlyDictionary<string, HashSet<DateOnly>> ReadEligibleDays(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes));
        var header = (reader.ReadLine() ?? throw new InvalidDataException($"{EligibleFileName} is empty.")).Split(',');
        var (dateIndex, tickerIndex) = (Array.IndexOf(header, "session_date"), Array.IndexOf(header, "ticker"));
        if (dateIndex < 0 || tickerIndex < 0) throw new InvalidDataException($"{EligibleFileName} has no session_date or ticker column.");
        var days = new Dictionary<string, HashSet<DateOnly>>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var cells = line.Split(',');
            if (cells.Length <= Math.Max(dateIndex, tickerIndex) || String.IsNullOrWhiteSpace(cells[tickerIndex]))
                throw new InvalidDataException($"{EligibleFileName} contains a row without a session date or ticker.");
            if (!days.TryGetValue(cells[tickerIndex], out var set)) days[cells[tickerIndex]] = set = [];
            if (!set.Add(Date(cells[dateIndex])))
                throw new InvalidDataException($"{EligibleFileName} repeats {cells[tickerIndex]} on {cells[dateIndex]}.");
        }
        return days;
    }

    /// <summary>Parses ranked-daily-list.csv by its header names; a missing column or malformed value fails.</summary>
    private static IReadOnlyList<RankedSessionMember> ReadMembers(byte[] bytes)
    {
        var rows = ReadCsv(bytes, ResearchScreenManifest.RankedListFileName, "session_date", "rank", "symbol", "issuer_id", "opening_volume", "baseline_volume", "relative_volume",
            "proven_zero_baseline_sessions");
        return rows.Select(row => new RankedSessionMember(Date(row[0]), Int(row[1]), new UniverseSecurityIdentity(row[2], row[3], row[3]),
            Number(row[4]), Number(row[5]), Number(row[6]), Int(row[7]))).ToArray();
    }

    /// <summary>Parses the verified total of qualifying stocks, including sessions with zero members.</summary>
    private static IReadOnlyDictionary<DateOnly, int> ReadQualified(byte[] bytes) =>
        ReadCsv(bytes, ResearchScreenManifest.RankedCountsFileName, "session_date", "qualified")
            .ToDictionary(row => Date(row[0]), row => Int(row[1]));

    /// <summary>Reads selected columns directly from the comma-separated bytes whose fingerprint was verified.</summary>
    private static IEnumerable<string[]> ReadCsv(byte[] bytes, string name, params string[] columns)
    {
        using var reader = new StreamReader(new MemoryStream(bytes));
        var header = (reader.ReadLine() ?? throw new InvalidDataException($"{name} is empty.")).Split(',');
        var indexes = columns.Select(column => Array.IndexOf(header, column) is var index and >= 0
            ? index : throw new InvalidDataException($"{name} has no {column} column.")).ToArray();
        var rows = new List<string[]>();
        var lastIndex = indexes.Max();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var cells = line.Split(',');
            if (cells.Length <= lastIndex)
                throw new InvalidDataException($"{name} contains a row with missing fields.");
            rows.Add(indexes.Select(index => cells[index]).ToArray());
        }
        return rows;
    }

    private static DateOnly Date(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static int Int(string value) => Int32.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
    private static decimal Number(string value) => Decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture);
}
