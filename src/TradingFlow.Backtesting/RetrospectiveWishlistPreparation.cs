using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;

namespace TradingFlow.Backtesting;

/// <summary>Checks accepted prospective data preparation without misrepresenting retrospective membership as frozen market evidence.</summary>
public static class RetrospectiveWishlistPreparation
{
    /// <summary>Requires the exact admitted comparison matrix and cutoff before any provider preparation or simulation starts.</summary>
    public static async Task RequireRequestAsync(RetrospectiveWishlistAdmission admission, string executionId,
        PreparedMarketDataRequestReference? reference, CancellationToken token)
    {
        if (reference is null) throw new InvalidDataException("The approved retrospective wishlist diagnostic requires its captured prepared-data request before simulation.");
        var request = await PreparedMarketDataService.ReadVerifiedRequestAsync(reference, token);
        var ids = request.Books.Select(book => book.BookId).ToArray();
        if (request.EvaluationCutoffUtc.Offset != TimeSpan.Zero || request.EvaluationCutoffUtc != admission.ObservationCutoffUtc ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            !ids.Contains(executionId, StringComparer.Ordinal) || !ids.ToHashSet(StringComparer.Ordinal).SetEquals(admission.ExecutionIds) ||
            request.Books.Any(book => book.Run.Provider.Equals("csv", StringComparison.OrdinalIgnoreCase) ||
                book.Run.TimeWindow.End is not { } end || end > admission.ObservationCutoffUtc))
            throw new InvalidDataException("The retrospective prepared-data request differs from the exact admitted jobs, provider-backed inputs or exclusive cutoff.");
    }
}
