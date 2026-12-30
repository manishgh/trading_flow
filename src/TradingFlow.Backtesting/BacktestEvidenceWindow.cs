using System.Collections;

namespace TradingFlow.Backtesting;

/// <summary>Borrow an immutable execution prefix or filtered ordinal projection without retaining a second history of records.</summary>
internal sealed class BacktestEvidenceWindow<T>(IReadOnlyList<T> source, int count, IReadOnlyList<int>? positions = null) : IReadOnlyList<T>
{
    public int Count => count;
    public T this[int index] => index >= 0 && index < count
        ? source[positions is null ? index : positions[index]] : throw new ArgumentOutOfRangeException(nameof(index));

    // Preserve source ordinal order while loading only the current record from the shared bounded projection.
    public IEnumerator<T> GetEnumerator()
    {
        for (var index = 0; index < count; index++) yield return this[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
