namespace TradingFlow.Domain.Research;

/// <summary>
/// Pure read-only admission checks for exact-hash CLI diagnostic approvals and deployment-owned standing diagnostic
/// policies. Enforces frozen historical datasets, development-only partitions, and UTC observation bounds without
/// permitting holdout opening, retrospective subsets, or strategy promotion.
/// </summary>
public static class CliDiagnosticPolicy
{
    private const string CliBacktestPrefix = "cli-backtest-";
    private const string SavedPlanPrefix = "saved-plan-";
    private static readonly DateTimeOffset EvidenceFloorUtc = new(2016, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Checks whether a start identifier matches the canonical cli-backtest-&lt;64-lowercase-hex&gt; namespace.</summary>
    public static bool IsCliBacktestStartId(string startId) => HasHexPrefixedStartId(startId, CliBacktestPrefix);

    /// <summary>Checks whether a start identifier matches the canonical saved-plan-&lt;64-lowercase-hex&gt; namespace.</summary>
    public static bool IsSavedPlanStartId(string startId) => HasHexPrefixedStartId(startId, SavedPlanPrefix);

    /// <summary>
    /// Computes the exclusive UTC end boundary corresponding to 00:00 America/New_York on the calendar day after
    /// <paramref name="maxDate"/>, matching TradingFlow's exclusive New York session window convention.
    /// </summary>
    public static DateTimeOffset NewYorkMidnightNextDayUtc(DateOnly maxDate)
    {
        if (maxDate == DateOnly.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDate),
                "MaxDevelopmentDate cannot be DateOnly.MaxValue because the exclusive next-day New York boundary would overflow.");
        }

        return new(TimeZoneInfo.ConvertTimeToUtc(
            maxDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), NewYork), TimeSpan.Zero);
    }

    /// <summary>
    /// Validates an exact-hash CLI diagnostic approval against a frozen portfolio request and the current UTC clock.
    /// Returns null when admitted, or a concrete plain-language refusal reason otherwise.
    /// </summary>
    public static string? Refusal(FrozenResearchStart request, ReviewedCliDiagnostic review, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(review);

        if (!ResearchStartIdentity.Sha256Equals(review.RequestSha256, request.RequestSha256) ||
            request.Kind != ResearchStartKind.Portfolio ||
            !IsCliBacktestStartId(request.StartId))
        {
            return "An exact CLI diagnostic approval applies only to its matching cli-backtest portfolio request SHA-256.";
        }

        if (String.IsNullOrWhiteSpace(review.ReviewReference))
        {
            return "An exact CLI diagnostic approval requires a non-empty review reference.";
        }

        if (review.ObservationCutoffUtc.Offset != TimeSpan.Zero ||
            review.ObservationCutoffUtc <= EvidenceFloorUtc ||
            review.ObservationCutoffUtc > now)
        {
            return "An exact CLI diagnostic approval requires a UTC observation cutoff after 2016-01-01 and not in the future.";
        }

        if (request.Variants.Count == 0)
        {
            return "An exact CLI diagnostic approval requires at least one frozen strategy variant.";
        }

        foreach (var variant in request.Variants)
        {
            if (ValidateVariant(variant, review.ObservationCutoffUtc, "the reviewed UTC observation cutoff") is { } refusal)
                return refusal;
        }

        return null;
    }

    /// <summary>
    /// Validates a deployment-owned standing diagnostic policy against a frozen portfolio request and the current UTC
    /// clock. When admitted, sets <paramref name="observationCutoffUtc"/> to the latest variant development partition end
    /// (bounded strictly to historical data) and returns null; otherwise outputs default and returns a refusal reason.
    /// </summary>
    public static string? Refusal(FrozenResearchStart request, CliDiagnosticStandingPolicy policy, DateTimeOffset now,
        out DateTimeOffset observationCutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        observationCutoffUtc = default;

        if (request.Kind != ResearchStartKind.Portfolio)
        {
            return "The deployment standing diagnostic policy applies only to portfolio backtest starts.";
        }

        var isCli = IsCliBacktestStartId(request.StartId);
        var isSavedPlan = IsSavedPlanStartId(request.StartId);
        if (isCli && !policy.AllowCliBacktests)
        {
            return "The deployment standing diagnostic policy does not permit CLI backtest starts.";
        }

        if (isSavedPlan && !policy.AllowSavedPlans)
        {
            return "The deployment standing diagnostic policy does not permit saved-plan diagnostic starts.";
        }

        if (!isCli && !isSavedPlan)
        {
            return "The deployment standing diagnostic policy applies only to cli-backtest or saved-plan portfolio starts.";
        }

        if (String.IsNullOrWhiteSpace(policy.ReviewReference))
        {
            return "The deployment standing diagnostic policy requires a non-empty review reference.";
        }

        if (request.Variants.Count == 0)
        {
            return "Standing diagnostic admission requires at least one frozen strategy variant.";
        }

        DateTimeOffset? maxDateBoundaryUtc = null;
        if (policy.MaxDevelopmentDate is { } maxDate)
        {
            if (maxDate == DateOnly.MaxValue)
            {
                return "The deployment standing diagnostic policy cannot use DateOnly.MaxValue as MaxDevelopmentDate because the exclusive next-day New York boundary overflows.";
            }

            maxDateBoundaryUtc = NewYorkMidnightNextDayUtc(maxDate);
        }

        var latestEndUtc = DateTimeOffset.MinValue;
        foreach (var variant in request.Variants)
        {
            if (ValidateVariant(variant, now, "the current UTC time") is { } refusal)
                return refusal;

            var endUtc = variant.Partitions[0].EndUtc;
            if (maxDateBoundaryUtc is { } boundary && endUtc > boundary)
            {
                return $"Standing diagnostic admission limits development partitions to at most " +
                    $"{policy.MaxDevelopmentDate!.Value:yyyy-MM-dd} America/New_York (exclusive UTC bound {boundary:O}).";
            }

            if (endUtc > latestEndUtc) latestEndUtc = endUtc;
        }

        observationCutoffUtc = latestEndUtc;
        return null;
    }

    /// <summary>Checks common frozen-dataset, non-retrospective, and single-development-partition invariants on one variant.</summary>
    private static string? ValidateVariant(FrozenResearchVariant variant, DateTimeOffset maxEndUtc, string limitLabel)
    {
        if (variant.Formulas.GetValueOrDefault("retrospective_subset") == "true")
        {
            return "A retrospective subset requires a separate exact saved-plan diagnostic approval; CLI or standing diagnostic policy cannot authorize it.";
        }

        if (!variant.DatasetEvidenceFrozen || variant.DatasetIds.Count == 0)
        {
            return "Diagnostic admission requires frozen dataset evidence with at least one dataset identifier for every variant.";
        }

        if (variant.Partitions.Count != 1 || variant.Partitions[0].Name != "development")
        {
            return "Diagnostic admission requires exactly one 'development' partition per variant; holdout and embargo partitions are not permitted.";
        }

        var partition = variant.Partitions[0];
        if (partition.StartUtc.Offset != TimeSpan.Zero ||
            partition.EndUtc.Offset != TimeSpan.Zero ||
            partition.StartUtc < EvidenceFloorUtc ||
            partition.StartUtc >= partition.EndUtc ||
            partition.EndUtc <= EvidenceFloorUtc ||
            partition.EndUtc > maxEndUtc)
        {
            return $"Diagnostic admission requires a bounded historical UTC development partition starting on or after 2016-01-01 and ending at or before {limitLabel}.";
        }

        return null;
    }

    /// <summary>Verifies that a start identifier begins with an exact prefix followed by 64 lowercase hexadecimal digits.</summary>
    private static bool HasHexPrefixedStartId(string startId, string prefix)
    {
        if (String.IsNullOrEmpty(startId) ||
            !startId.StartsWith(prefix, StringComparison.Ordinal) ||
            startId.Length != prefix.Length + 64)
        {
            return false;
        }

        for (var i = prefix.Length; i < startId.Length; i++)
        {
            if (!Char.IsAsciiHexDigitLower(startId[i]))
                return false;
        }

        return true;
    }
}
