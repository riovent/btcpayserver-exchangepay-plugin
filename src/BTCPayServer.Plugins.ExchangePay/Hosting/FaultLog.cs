namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Remembers which faults a job that runs again and again has already written to the log, so that a fault
/// that lasts is logged when it starts and once an hour after that, not with every run.
/// </summary>
internal sealed class FaultLog(TimeProvider time)
{
    /// <summary>How long a fault that lasts stays quiet before it is logged again.</summary>
    public static readonly TimeSpan RemindAfter = TimeSpan.FromHours(1);

    private readonly Dictionary<string, DateTimeOffset> _logged = new(StringComparer.Ordinal);

    /// <summary>
    /// True when the fault has to be written to the log now: it is new, or it has lasted for another hour.
    /// </summary>
    /// <param name="key">What is at fault: the same key for the same thing in every run.</param>
    public bool IsNews(string key)
    {
        var now = time.GetUtcNow();
        lock (_logged)
        {
            // A clock that was set back must not keep a fault quiet for longer than the hour.
            if (_logged.TryGetValue(key, out var at) && now >= at && now - at < RemindAfter)
                return false;
            _logged[key] = now;
            return true;
        }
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
    public static string Names(IReadOnlyCollection<string> names, int max) =>
        names.Count <= max ? string.Join(", ", names) : $"{string.Join(", ", names.Take(max))}, and {names.Count - max} more";
}
