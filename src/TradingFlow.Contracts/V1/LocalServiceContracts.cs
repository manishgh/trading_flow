namespace TradingFlow.Contracts.V1;

/// <summary>How the candle service or the news service is doing, in words ready to show.</summary>
/// <param name="Name">Candle service or News service.</param>
/// <param name="State">Running, Preparing, Needs attention, Not answering or Off.</param>
/// <param name="Detail">What the service itself reports.</param>
/// <param name="CheckedAtUtc">When it was asked.</param>
public sealed record LocalServiceStatus(string Name, string State, string Detail, DateTimeOffset CheckedAtUtc);
