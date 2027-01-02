using System.Text.Json.Serialization;

namespace TradingFlow.Domain.News;

/// <summary>The kinds of good news the news service recognises, for stocks that are sold short.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoodNewsKind>))]
public enum GoodNewsKind { TakeoverOffer, GuidanceRaise, DrugApproval, TrialSuccess, EarningsBeat, Upgrade, ContractWon, ShareBuyback }

/// <summary>One good event of a stock: the first headline that reported it, with the address of its article. It informs only and is never an order signal.</summary>
public sealed record GoodNewsStory(string Symbol, GoodNewsKind Kind, bool IsSerious, string Headline, string? Source, DateTimeOffset PublishedAtUtc, DateTimeOffset ReceivedAtUtc, DateOnly CountsUntil, string? Link = null);

/// <summary>Good news, newest first. NotShown names the kinds that were not checked on enough examples; only an answer that was asked for every kind contains them. Problem says why new headlines are not checked at the moment.</summary>
public sealed record GoodNewsAnswer(IReadOnlyList<GoodNewsStory> Stories, IReadOnlyList<GoodNewsKind> NotShown, string? Problem);

/// <summary>The sentence of an article with the clearest tone, judged by FinBERT, or null when none is clear.</summary>
public sealed record ArticleSentence(string? Sentence);

/// <summary>How much each kind of good news weighs. The numbers are judgement and not measured.</summary>
public static class GoodNewsWeight
{
    /// <summary>These can move a price at once and for good.</summary>
    public static bool IsSerious(this GoodNewsKind kind) => kind is GoodNewsKind.TakeoverOffer or GoodNewsKind.GuidanceRaise or GoodNewsKind.DrugApproval or GoodNewsKind.TrialSuccess;

    /// <summary>For how many trading days it counts.</summary>
    public static int TradingDays(this GoodNewsKind kind) => kind == GoodNewsKind.TakeoverOffer ? 60 : kind.IsSerious() ? 10 : 5;
}
