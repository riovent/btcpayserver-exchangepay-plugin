using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Compares this server's clock with the database's. Every wait that decides about
/// money is measured with the database's clock, but the exchange clients sign their requests and start the
/// window a lookup searches with this server's clock. While the two differ by more than
/// <see cref="MaxDifference"/>, no money request is sent and no "not found" counts as a proof that a
/// request did not happen.
/// </summary>
public sealed class SettlementClock(TimeProvider time, ILogger<SettlementClock> logger)
{
    /// <summary>How far the two clocks may be apart.</summary>
    public static readonly TimeSpan MaxDifference = TimeSpan.FromSeconds(30);
    /// <summary>The error is written at most once in this time.</summary>
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private long? _loggedAt;

    /// <summary>
    /// True when this server's clock is within <see cref="MaxDifference"/> of a time the database just
    /// gave. Writes an error, at most once a minute, when it is not.
    /// </summary>
    public bool Agrees(DateTimeOffset databaseNow)
    {
        var difference = time.GetUtcNow() - databaseNow;
        if (difference.Duration() <= MaxDifference)
            return true;
        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (_loggedAt is { } at && time.GetElapsedTime(at, now) < LogEvery)
                return false;
            _loggedAt = now;
        }
        logger.LogError(
            "The clock of this server and the clock of the database differ by {Seconds} seconds. No sale, transfer or payout is sent until they agree.",
            Math.Round(difference.TotalSeconds));
        return false;
    }
}
