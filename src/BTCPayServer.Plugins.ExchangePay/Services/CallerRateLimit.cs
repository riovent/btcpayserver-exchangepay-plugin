using System.Net;
using System.Net.Sockets;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// How often one caller may call an address that is open to anybody. Each call that is let in costs at
/// least a read of the database, so calls are counted per caller, in a table of a fixed size, and all
/// callers together are counted as well.
/// </summary>
/// <remarks>
/// <para>
/// A caller is its remote address and nothing it sends: counting by anything a caller writes would give
/// every invented value a count of its own. A caller who is refused loses nothing but time.
/// </para>
/// <para>
/// The counts are kept here and not in the rate limiter BTCPay Server has in front of its sign-in. That
/// one, in the version BTCPay Server 2.5.0 carries, was measured to keep every caller it has refused once,
/// long after the caller's count had gone down, so whoever calls an open address from many addresses makes
/// the server's memory grow for as long as it runs. Here the table never holds more than
/// <see cref="MaxCallers"/> callers.
/// </para>
/// <para>
/// A newcomer always finds a place. While every place is taken it gets the place of the caller whose count
/// ends first, so that strangers who fill the table cannot keep out the one caller the address is there
/// for. That caller's count is forgotten with its place, which is why the calls of all callers together
/// have a limit of their own: it is what bounds the work strangers from any number of addresses can make
/// this server do.
/// </para>
/// </remarks>
public abstract class CallerRateLimit
{
    /// <summary>Calls one caller may make at once.</summary>
    public const int Burst = 100;

    /// <summary>
    /// Calls one caller may make each second for good. A caller who was refused is let in again a fifth of
    /// a second later.
    /// </summary>
    public const int PerSecond = 5;

    /// <summary>
    /// Callers counted at the same time. A caller keeps its place from its first call until its count is
    /// back at nothing, a fifth of a second for each call it made, unless a newcomer needs the place first.
    /// </summary>
    public const int MaxCallers = 256;

    /// <summary>
    /// Calls all callers together may make at once and each second for good: what a full table of callers,
    /// each at its own limit, comes to.
    /// </summary>
    public const int BurstOfAll = MaxCallers * Burst;

    /// <inheritdoc cref="BurstOfAll"/>
    public const int PerSecondOfAll = MaxCallers * PerSecond;

    private readonly TimeProvider _time;
    private readonly long _perCall;
    private readonly long _mostAhead;
    private readonly Int128 _perCallOfAll;
    private readonly Int128 _mostAheadOfAll;

    /// <summary>
    /// For each caller the moment its count is back at nothing. Every call that is let in moves it on by
    /// the time one call takes to be forgotten, and a caller whose moment has passed counts for nothing.
    /// </summary>
    private readonly Dictionary<string, long> _countedUntil = new(MaxCallers);

    /// <summary>
    /// The same moment for all callers together, in <see cref="PerSecondOfAll"/> parts of a tick of the
    /// clock: one call of all callers is forgotten sooner than a coarse clock ticks once.
    /// </summary>
    private Int128 _allCountedUntil;

    protected CallerRateLimit(TimeProvider time)
    {
        _time = time;
        // The clock that only runs forward: a count must not last longer because the date was set back.
        _perCall = time.TimestampFrequency / PerSecond;
        _mostAhead = (Burst - 1) * _perCall;
        _perCallOfAll = time.TimestampFrequency;
        _mostAheadOfAll = (BurstOfAll - 1) * _perCallOfAll;
        _allCountedUntil = PartsOf(time.GetTimestamp());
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
    /// False when the caller is over its limit, or all callers together are over theirs. A call refused
    /// here must cost nothing more, and it changes no count: who keeps calling while refused waits no
    /// longer for it.
    /// </summary>
    public bool Admits(IPAddress? remoteAddress)
    {
        var caller = Caller(remoteAddress);
        lock (_countedUntil)
        {
            var now = _time.GetTimestamp();
            var known = _countedUntil.TryGetValue(caller, out var until);
            if (known && until - now > _mostAhead)
                return false;
            var nowOfAll = PartsOf(now);
            if (_allCountedUntil - nowOfAll > _mostAheadOfAll)
                return false;

            if (!known && _countedUntil.Count >= MaxCallers)
                MakeRoom(now);
            _countedUntil[caller] = (known ? Math.Max(until, now) : now) + _perCall;
            _allCountedUntil = Int128.Max(_allCountedUntil, nowOfAll) + _perCallOfAll;
            return true;
        }
    }

    /// <summary>A moment of the clock in the parts of a tick the count of all callers is kept in.</summary>
    private static Int128 PartsOf(long timestamp) => (Int128)timestamp * PerSecondOfAll;

    /// <summary>
    /// Takes out every caller whose count is back at nothing and, when there is none, the caller whose
    /// count ends first. Only called when the table is full and a newcomer was let in, so the limit of all
    /// callers together bounds how often the table is looked through.
    /// </summary>
    private void MakeRoom(long now)
    {
        string? first = null;
        var earliest = long.MaxValue;
        var done = 0;
        foreach (var (caller, until) in _countedUntil)
        {
            if (until <= now)
            {
                _countedUntil.Remove(caller);
                done++;
            }
            else if (until < earliest)
            {
                earliest = until;
                first = caller;
            }
        }
        if (done == 0 && first is not null)
            _countedUntil.Remove(first);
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
