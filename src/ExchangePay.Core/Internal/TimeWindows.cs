namespace ExchangePay.Core.Internal;

internal static class TimeWindows
{
    /// <summary>Splits [from, to] into consecutive windows no longer than <paramref name="max"/>, newest last.</summary>
    public static IEnumerable<(DateTimeOffset From, DateTimeOffset To)> Split(DateTimeOffset from, DateTimeOffset to, TimeSpan max)
    {
        if (to < from)
            yield break;
        var start = from;
        while (true)
        {
            var end = start + max;
            if (end >= to)
            {
                yield return (start, to);
                yield break;
            }
            yield return (start, end);
            start = end;
        }
    }
}
