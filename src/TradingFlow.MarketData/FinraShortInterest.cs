using System.Text.Json;
using System.Text.Json.Serialization;

namespace TradingFlow.MarketData;

internal static class FinraShortInterest
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record Query(
        [property: JsonRequired] int Limit,
        [property: JsonRequired] int Offset,
        Comparison[]? CompareFilters,
        Domain[]? DomainFilters);

    private sealed record Comparison(string CompareType, string FieldName, string FieldValue);
    private sealed record Domain(string FieldName, string[] Values);

    // Only a settlement-date equality test and an optional bounded symbol filter may reach FINRA.
    internal static string Parse(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } body) throw MarketDataRoutes.Refused();
        var query = body.Deserialize<Query>(Json);
        if (query is null || query.Limit is < 1 or > 5_000 || query.Offset is < 0 or > 1_000_000 ||
            !ValidComparison(query.CompareFilters) || !ValidDomain(query.DomainFilters))
            throw MarketDataRoutes.Refused();

        return JsonSerializer.Serialize(query, Json);
    }

    // Settlement date is the only comparison supported by Market Predictor.
    private static bool ValidComparison(Comparison[]? comparisons) =>
        comparisons is null || comparisons is [{ CompareType: "EQUAL", FieldName: "settlementDate", FieldValue: { } date }] &&
            MarketDataRoutes.IsDate(date);

    // Restricts the provider domain filter to a finite set of actual stock selectors.
    private static bool ValidDomain(Domain[]? domains) =>
        domains is null || domains is [{ FieldName: "symbolCode", Values: { Length: > 0 and <= 1000 } symbols }] &&
            symbols.All(symbol => symbol is not null && MarketDataRoutes.IsSymbol(symbol));
}
