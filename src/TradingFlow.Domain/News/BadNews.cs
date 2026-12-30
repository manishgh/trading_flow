using System.Text.Json.Serialization;

namespace TradingFlow.Domain.News;

/// <summary>The kinds of bad news the news service recognises.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BadNewsKind>))]
public enum BadNewsKind { GuidanceCut, EarningsMiss, ShareSale, AccountingTrouble, RegulatorAgainst, FailedTrial, ExecutiveLeaves, Downgrade, ContractLost }

/// <summary>
/// One bad event of a stock, on one New York day or, for a serious kind, in the up to two weeks it is written about: the first headline that reported it and how many headlines did. IsLive says that it was
/// recognised as it arrived; for older, refilled news nobody could have acted at that price. It informs only and is never an order signal.
/// Article is the news service's number of the article behind the headline.
/// </summary>
public sealed record BadNewsStory(
    string Symbol, BadNewsKind Kind, bool IsSerious, string Headline, string? Source, DateTimeOffset PublishedAtUtc,
    DateTimeOffset ReceivedAtUtc, DateTimeOffset FlaggedAtUtc, bool IsLive, int Headlines, DateOnly CountsUntil,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Article = null);

/// <summary>
/// The bad news that still counts for the asked stocks, newest first. NotShown names the kinds whose rules were not checked on enough examples yet.
/// Problem says why new headlines are not checked at the moment; MissingNews names a past period whose news was never read. Both are null when all is well.
/// </summary>
public sealed record BadNewsAnswer(IReadOnlyList<BadNewsStory> Stories, IReadOnlyList<BadNewsKind> NotShown, string? Problem, string? MissingNews = null);

/// <summary>All stories published since a moment, for measuring what prices did afterwards. Rules names the version of the rules that found them.</summary>
public sealed record BadNewsHistory(string Rules, IReadOnlyList<BadNewsStory> Stories);

/// <summary>How much each kind of bad news weighs.</summary>
public static class BadNewsWeight
{
    /// <summary>A downgrade or a lost contract alone is minor and never a reason to sell.</summary>
    public static bool IsSerious(this BadNewsKind kind) => kind is not (BadNewsKind.Downgrade or BadNewsKind.ContractLost);

    /// <summary>For how many trading days it counts, the same numbers as in Market Predictor.</summary>
    public static int TradingDays(this BadNewsKind kind) => kind switch
    {
        BadNewsKind.Downgrade => 5,
        BadNewsKind.ContractLost => 15,
        BadNewsKind.EarningsMiss or BadNewsKind.GuidanceCut => 21,
        _ => 60
    };
}
