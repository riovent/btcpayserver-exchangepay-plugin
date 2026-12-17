using System.Collections.Concurrent;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>The test's clock, with every wait cut to a few milliseconds. It keeps how long each wait was meant to be.</summary>
public sealed class ShortWaits(TimeProvider clock) : TimeProvider
{
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(5);
    private readonly ConcurrentQueue<TimeSpan> _asked = new();

    /// <summary>How often a wait of this length was asked for.</summary>
    public int Asked(TimeSpan wait) => _asked.Count(w => w == wait);

    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _asked.Enqueue(dueTime);
        return base.CreateTimer(callback, state, dueTime > Wait ? Wait : dueTime, period);
    }
}
