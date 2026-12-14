using System.Net;
using System.Net.Sockets;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// How often one caller may call the webhook address. The address is open to anybody and each call that is
/// let in costs a read of the database, so calls are counted per caller, in a table of a fixed size.
/// </summary>
/// <remarks>
/// <para>
/// A caller is its remote address and nothing it sends: counting per account id as well would give every
/// invented id a count of its own. A caller who is refused loses nothing but time. A webhook call only
/// makes an account be read sooner, and the watcher reads every account an invoice waits on at the store's
/// interval whether a call came or not.
/// </para>
/// <para>
/// The counts are kept here and not in the rate limiter BTCPay Server has in front of its sign-in. That
/// one, in the version BTCPay Server 2.5.0 carries, was measured to keep every caller it has refused once,
/// long after the caller's count had gone down, so whoever calls an open address from many addresses makes
/// the server's memory grow for as long as it runs. Here the table never holds more than
/// <see cref="MaxCallers"/> callers, and a caller whose count is gone gives up its place to the next one
/// who needs it.
/// </para>
/// </remarks>
public sealed class WebhookRateLimit
{
    /// <summary>Calls one caller may make at once.</summary>
    public const int Burst = 100;

    /// <summary>
    /// Calls one caller may make each second for good. An exchange calls a few times per deposit, for all
    /// accounts of this server from the same few addresses, and a caller who was refused is let in again a
    /// fifth of a second later.
    /// </summary>
    public const int PerSecond = 5;

    /// <summary>
    /// Callers counted at the same time. A caller takes a place from its first call until its count is
    /// back at nothing, a fifth of a second for each call it made. While every place is taken a caller
    /// without one is refused, which also bounds what strangers from any number of addresses can make this
    /// server do: this many times <see cref="PerSecond"/> calls a second.
    /// </summary>
    public const int MaxCallers = 256;

    private readonly TimeProvider _time;
    private readonly long _perCall;
    private readonly long _mostAhead;

    /// <summary>
    /// For each caller the moment its count is back at nothing. Every call that is let in moves it on by
    /// the time one call takes to be forgotten, and a caller whose moment has passed counts for nothing.
    /// </summary>
    private readonly Dictionary<string, long> _countedUntil = new(MaxCallers);

    /// <summary>No caller in the table can be forgotten before this moment, so a full table is not searched before it.</summary>
    private long _nobodyLeavesBefore = long.MaxValue;

    public WebhookRateLimit(TimeProvider time)
    {
        _time = time;
        // The clock that only runs forward: a count must not last longer because the date was set back.
        _perCall = time.TimestampFrequency / PerSecond;
        _mostAhead = (Burst - 1) * _perCall;
    }

    /// <summary>How many callers are counted right now.</summary>
    internal int Callers
    {
        get
        {
            lock (_countedUntil)
                return _countedUntil.Count;
        }
    }

    /// <summary>
    /// False when the caller is over its limit, or new while every place is taken. A call refused here
    /// must cost nothing more, and it changes no count: who keeps calling while refused waits no longer for it.
    /// </summary>
    public bool Admits(IPAddress? remoteAddress)
    {
        var caller = Caller(remoteAddress);
        lock (_countedUntil)
        {
            var now = _time.GetTimestamp();
            if (_countedUntil.TryGetValue(caller, out var until))
            {
                if (until - now > _mostAhead)
                    return false;
                _countedUntil[caller] = Math.Max(until, now) + _perCall;
                return true;
            }

            if (_countedUntil.Count >= MaxCallers && !ForgetThoseDone(now))
                return false;
            until = now + _perCall;
            _countedUntil.Add(caller, until);
            _nobodyLeavesBefore = Math.Min(_nobodyLeavesBefore, until);
            return true;
        }
    }

    /// <summary>
    /// Takes out every caller whose count is back at nothing. Only called when the table is full, and it
    /// looks through the table only when somebody can have left: a call moves a caller's moment on and never
    /// back, so the earliest moment seen last time still holds.
    /// </summary>
    private bool ForgetThoseDone(long now)
    {
        if (now < _nobodyLeavesBefore)
            return false;
        var earliest = long.MaxValue;
        foreach (var (caller, until) in _countedUntil)
        {
            if (until <= now)
                _countedUntil.Remove(caller);
            else if (until < earliest)
                earliest = until;
        }
        _nobodyLeavesBefore = earliest;
        return _countedUntil.Count < MaxCallers;
    }

    /// <summary>
    /// What calls are counted under. An IPv6 caller is its /64, because whoever holds one address there
    /// holds all of them. Calls without an address share one count.
    /// </summary>
    internal static string Caller(IPAddress? remoteAddress)
    {
        if (remoteAddress is null)
            return "unknown";
        if (remoteAddress.IsIPv4MappedToIPv6)
            remoteAddress = remoteAddress.MapToIPv4();
        if (remoteAddress.AddressFamily != AddressFamily.InterNetworkV6)
            return remoteAddress.ToString();
        var bytes = remoteAddress.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}
