namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>
/// Settings of one part of the automatic paper buyer. A part with <paramref name="Enabled"/> keeps its shares and stops in
/// order; only one with <paramref name="AllowNewEntries"/> may also buy.
/// </summary>
public sealed record CohortSleeveConfig(
    string Cohort,
    string DisplayName,
    decimal BudgetUsd,
    int MaxPositions,
    decimal MaxSinglePositionWeight,
    decimal CatastrophicStopAtrMultiple,
    string DefensiveAsset = "SPY",
    decimal MaxFinraDaysToCover = 10m,
    bool Enabled = true,
    bool AllowNewEntries = false);

/// <summary>
/// Hard-locked Alpaca Paper-only cohort execution policy.
/// Entries and model exits run strictly during US regular market hours starting 15 minutes
/// after the opening bell (09:45 NY) using collared whole-share Day Limit orders.
/// </summary>
public sealed record CohortPaperOptions(
    bool Enabled,
    bool DryRun,
    string ExpectedAccountId,
    string StateDirectory,
    int OpeningBufferMinutes,
    int ClosingCutoffMinutes,
    decimal BuyLimitCollarPct,
    decimal SellLimitCollarPct,
    decimal SpyLimitCollarPct,
    decimal MaxChaseGapPct,
    decimal MaxAdverseGapPct,
    decimal MaxBidAskSpreadPct,
    int QuoteMaxAgeSeconds,
    int PollIntervalSeconds,
    IReadOnlyList<CohortSleeveConfig> Sleeves,
    string ApprovedModelSha256 = CohortPaperOptions.ModelOf14December2026)
{
    /// <summary>
    /// SHA-256 checksum of the manifest of Market Predictor's model package of 14 December 2026. The manifest lists the checksums of
    /// the model files, so another model gives another checksum. The user approved it for paper buys on 29 December 2026.
    /// </summary>
    public const string ModelOf14December2026 = "93caf87c4268cbbdb1ce4314f1bf3c39b99984f76139499578931b18b924d4a5";

    /// <summary>Whether the list comes from the approved model; null when there is no list. A setting that is no checksum approves nothing.</summary>
    public bool? IsApprovedModel(CohortShadowShortlist list) =>
        list.IsAvailable ? ApprovedModelSha256.Length == 64 && ApprovedModelSha256.Equals(list.BundleManifestSha256, StringComparison.OrdinalIgnoreCase) : null;

    /// <summary>True when this automation keeps the shares and stops of the named sleeve in order itself.</summary>
    public bool ChecksOwnHoldings(string cohort) => Enabled && !DryRun &&
        Sleeves.Any(sleeve => sleeve.Enabled && sleeve.Cohort.Equals(cohort, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<CohortSleeveConfig> DefaultSleeves { get; } =
    [
        new CohortSleeveConfig(
            Cohort: "sp500",
            DisplayName: "S&P 500 Two-Signal",
            BudgetUsd: 50_000m,
            MaxPositions: 15,
            MaxSinglePositionWeight: 0.08m,
            CatastrophicStopAtrMultiple: 3.0m,
            DefensiveAsset: "SPY",
            MaxFinraDaysToCover: 10m,
            Enabled: true,
            AllowNewEntries: false),
        new CohortSleeveConfig(
            Cohort: "midcap_liquid",
            DisplayName: "100% Mid-Cap Liquid (Stage-2 SEC+FRED ML + Macro 2-of-3 + DTC)",
            BudgetUsd: 50_000m,
            MaxPositions: 15,
            MaxSinglePositionWeight: 0.08m,
            CatastrophicStopAtrMultiple: 3.0m,
            DefensiveAsset: "SPY",
            MaxFinraDaysToCover: 10m,
            Enabled: true,
            AllowNewEntries: true)
    ];

    public static CohortPaperOptions FromConfiguration(IConfiguration configuration, string dataRoot)
    {
        var section = configuration.GetSection("CohortPaper");
        var enabled = Boolean.TryParse(section["Enabled"], out var parsedEnabled) && parsedEnabled;
        var dryRun = !Boolean.TryParse(section["DryRun"], out var parsedDryRun) || parsedDryRun;
        var expectedAccountId = (section["ExpectedAccountId"] ?? configuration["Alpaca:ExpectedAccountId"] ?? String.Empty).Trim();
        var stateDir = Path.Combine(dataRoot, "cohort-paper");

        var sleeves = new List<CohortSleeveConfig>();
        var configuredSleeves = section.GetSection("Sleeves").GetChildren().ToArray();
        if (configuredSleeves.Length > 0)
        {
            foreach (var child in configuredSleeves)
            {
                var cohort = (child["Cohort"] ?? String.Empty).Trim();
                if (String.IsNullOrWhiteSpace(cohort)) continue;
                var defaults = DefaultSleeves.FirstOrDefault(s => s.Cohort.Equals(cohort, StringComparison.OrdinalIgnoreCase));
                var sleeveEnabled = !Boolean.TryParse(child["Enabled"], out var parsedSleeveEnabled) || parsedSleeveEnabled;
                sleeves.Add(new CohortSleeveConfig(
                    Cohort: cohort,
                    DisplayName: child["DisplayName"] ?? defaults?.DisplayName ?? cohort,
                    BudgetUsd: Decimal.TryParse(child["BudgetUsd"], out var b) && b > 0m ? b : (defaults?.BudgetUsd ?? 50_000m),
                    MaxPositions: Int32.TryParse(child["MaxPositions"], out var mp) && mp > 0 ? mp : (defaults?.MaxPositions ?? 15),
                    MaxSinglePositionWeight: Decimal.TryParse(child["MaxSinglePositionWeight"], out var mw) && mw is > 0m and <= 0.25m ? mw : (defaults?.MaxSinglePositionWeight ?? 0.08m),
                    CatastrophicStopAtrMultiple: Decimal.TryParse(child["CatastrophicStopAtrMultiple"], out var sm) && sm >= 1.5m ? sm : (defaults?.CatastrophicStopAtrMultiple ?? 3.0m),
                    DefensiveAsset: (child["DefensiveAsset"] ?? defaults?.DefensiveAsset ?? "SPY").Trim().ToUpperInvariant(),
                    MaxFinraDaysToCover: Decimal.TryParse(child["MaxFinraDaysToCover"], out var dtc) && dtc > 0m ? dtc : (defaults?.MaxFinraDaysToCover ?? 10m),
                    Enabled: sleeveEnabled,
                    AllowNewEntries: Boolean.TryParse(child["AllowNewEntries"], out var allowed) ? allowed : defaults?.AllowNewEntries ?? false));
            }
        }
        else
        {
            sleeves.AddRange(DefaultSleeves);
        }

        return new CohortPaperOptions(
            Enabled: enabled,
            DryRun: dryRun,
            ExpectedAccountId: expectedAccountId,
            StateDirectory: stateDir,
            OpeningBufferMinutes: Int32.TryParse(section["OpeningBufferMinutes"], out var obm) && obm >= 0 ? obm : 15,
            ClosingCutoffMinutes: Int32.TryParse(section["ClosingCutoffMinutes"], out var ccm) && ccm >= 5 ? ccm : 15,
            BuyLimitCollarPct: Decimal.TryParse(section["BuyLimitCollarPct"], out var blc) && blc is > 0m and <= 0.01m ? blc : 0.0020m,
            SellLimitCollarPct: Decimal.TryParse(section["SellLimitCollarPct"], out var slc) && slc is > 0m and <= 0.01m ? slc : 0.0025m,
            SpyLimitCollarPct: Decimal.TryParse(section["SpyLimitCollarPct"], out var spc) && spc is > 0m and <= 0.005m ? spc : 0.0010m,
            MaxChaseGapPct: Decimal.TryParse(section["MaxChaseGapPct"], out var mcg) && mcg > 0m ? mcg : 0.04m,
            MaxAdverseGapPct: Decimal.TryParse(section["MaxAdverseGapPct"], out var mag) && mag < 0m ? mag : -0.05m,
            MaxBidAskSpreadPct: Decimal.TryParse(section["MaxBidAskSpreadPct"], out var msp) && msp > 0m ? msp : 0.015m,
            QuoteMaxAgeSeconds: Int32.TryParse(section["QuoteMaxAgeSeconds"], out var qma) && qma > 0 ? qma : 60,
            PollIntervalSeconds: Int32.TryParse(section["PollIntervalSeconds"], out var pis) && pis >= 15 ? pis : 60,
            Sleeves: sleeves,
            ApprovedModelSha256: section["ApprovedModelSha256"]?.Trim() ?? ModelOf14December2026);
    }
}
