namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Remembers which faults a job that runs again and again has already written to the log, so that a fault
/// that lasts is logged when it starts and once an hour after that, not with every run.
/// </summary>
internal sealed class FaultLog(TimeProvider time)
{
    /// <summary>How long a fault that lasts stays quiet before it is logged again.</summary>
    public static readonly TimeSpan RemindAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a fault is remembered that nobody asked about again. A job asks about a fault that lasts
    /// with every run, and says so when it is over. A fault that was not asked about for this long belongs
    /// to something the job no longer works on, a payout that a person ended in the meantime for example:
    /// nobody will ever say that it is over, and its mark would stay for as long as the server runs.
    /// </summary>
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(1);

    private readonly Dictionary<string, DateTimeOffset> _logged = new(StringComparer.Ordinal);
    private DateTimeOffset _lookedForOld = DateTimeOffset.MinValue;

    /// <summary>How many faults are remembered.</summary>
    internal int Count
    {
        get
        {
            lock (_logged)
                return _logged.Count;
        }
    }

    /// <summary>
    /// True when the fault has to be written to the log now: it is new, or it has lasted for another hour.
    /// </summary>
    /// <param name="key">What is at fault: the same key for the same thing in every run.</param>
    public bool IsNews(string key)
    {
        var now = time.GetUtcNow();
        lock (_logged)
        {
            ForgetOld(now);
            // A clock that was set back must not keep a fault quiet for longer than the hour.
            if (_logged.TryGetValue(key, out var at) && now >= at && now - at < RemindAfter)
                return false;
            _logged[key] = now;
            return true;
        }
    }

    /// <summary>
    /// Takes out what nobody asked about for <see cref="ForgetAfter"/>. Looked for once an hour at most:
    /// going through every mark with every question would cost more than the marks do.
    /// </summary>
    private void ForgetOld(DateTimeOffset now)
    {
        if (now >= _lookedForOld && now - _lookedForOld < RemindAfter)
            return;
        _lookedForOld = now;
        foreach (var key in _logged.Where(mark => now - mark.Value >= ForgetAfter).Select(mark => mark.Key).ToArray())
            _logged.Remove(key);
    }

    /// <summary>The fault is over. True when it had been logged, so that its end is worth a line as well.</summary>
    public bool Clear(string key)
    {
        lock (_logged)
            return _logged.Remove(key);
    }

    /// <summary>Forgets every fault that is not among those the run that just ended ran into.</summary>
    public void KeepOnly(IReadOnlySet<string> stillAtFault)
    {
        lock (_logged)
        {
            foreach (var key in _logged.Keys.Where(k => !stillAtFault.Contains(k)).ToArray())
                _logged.Remove(key);
        }
    }

    /// <summary>
    /// What a line that only counted would pass over, by name: the first <paramref name="max"/> of them,
    /// and how many more there are. A fault that is marked as logged must have been named somewhere.
    /// </summary>
    public static string Names(IReadOnlyCollection<string> names, int max) => Names(names, max, names.Count);

    /// <summary>The same for a run that kept the names of the first of them only and counted the rest.</summary>
    /// <param name="total">How many there are in all; <paramref name="names"/> holds the first of them.</param>
    public static string Names(IReadOnlyCollection<string> names, int max, int total)
    {
        var shown = names.Take(max).ToArray();
        return total <= shown.Length ? string.Join(", ", shown) : $"{string.Join(", ", shown)}, and {total - shown.Length} more";
    }
}
