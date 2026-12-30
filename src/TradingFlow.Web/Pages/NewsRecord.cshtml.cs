using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradingFlow.Domain.News;
using TradingFlow.Web.Services;

namespace TradingFlow.Web.Pages;

/// <summary>The middle change of many stories, the same minus the fund's change, and how many of them were lower.</summary>
public sealed record MiddleMove(int Known, decimal? Change, decimal? AgainstFund, int Lower);

/// <summary>One kind of bad news in one month, live and older news apart.</summary>
public sealed record NewsMoveMonth(DateOnly Month, BadNewsKind Kind, bool IsLive, MiddleMove Hour, MiddleMove Day, MiddleMove FiveDays, IReadOnlyList<NewsPriceMove> Moves);

/// <summary>Shows what prices did after bad news, by month and kind. Nothing is added up over months, and nothing here can be changed.</summary>
[Authorize]
public sealed class NewsRecordModel(INewsPriceMoveStore store, TimeProvider clock) : PageModel
{
    // Older months stay in the database and are left out here to keep the page readable.
    private const int ShownMonths = 12;

    public IReadOnlyList<NewsMoveMonth> Months { get; private set; } = [];

    /// <summary>Reads the record and groups it.</summary>
    public async Task OnGetAsync(CancellationToken token)
    {
        var today = MonthOf(clock.GetUtcNow());
        Months = Group(await store.ReadNewsMovesAsync(today.AddMonths(1 - ShownMonths), token));
    }

    /// <summary>One entry per New York month, kind and way of arrival, newest month first.</summary>
    public static IReadOnlyList<NewsMoveMonth> Group(IReadOnlyList<NewsPriceMove> moves) =>
        moves.GroupBy(move => (Month: MonthOf(move.KnownAtUtc), move.Kind, move.IsLive)).OrderByDescending(group => group.Key.Month).ThenBy(group => group.Key.Kind).ThenByDescending(group => group.Key.IsLive)
            .Select(group => new NewsMoveMonth(group.Key.Month, group.Key.Kind, group.Key.IsLive, Middle(group, move => (move.Hour, move.FundHour)), Middle(group, move => (move.Day, move.FundDay)),
                Middle(group, move => (move.FiveDays, move.FundFiveDays)), [.. group])).ToArray();

    // The middle value, because one extreme stock would move an average.
    private static MiddleMove Middle(IEnumerable<NewsPriceMove> moves, Func<NewsPriceMove, (decimal? Stock, decimal? Fund)> read)
    {
        var known = moves.Select(read).Where(move => move.Stock is not null).ToArray();
        return new(known.Length, Median(known.Select(move => move.Stock!.Value)), Median(known.Where(move => move.Fund is not null).Select(move => move.Stock!.Value - move.Fund!.Value)), known.Count(move => move.Stock < 0m));
    }

    private static decimal? Median(IEnumerable<decimal> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? null : (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2m;
    }

    private static DateOnly MonthOf(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, PreparationCalendarAdapter.Exchange) is var time ? new(time.Year, time.Month, 1) : default;
}
