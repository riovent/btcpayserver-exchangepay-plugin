using System.Collections.Concurrent;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>How long a note of <see cref="RecentReads{TKey, TNote}"/> is kept, and how often the old ones are looked for.</summary>
internal static class RecentReads
{
    /// <summary>
    /// How long a note is kept. Far longer than any note is of use: the longest wait between two reads
    /// that a setting allows is ten minutes, and the longest a service keeps to by itself is an hour.
    /// </summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    /// <summary>How often the old notes are looked for, at most.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromHours(1);
}

/// <summary>
/// When something was last read, by what was read: the deposits of one asset on one account, for example.
/// A service that reads the same thing again and again keeps such a note so that it does not read more
/// often than is of use. A note is of use for minutes and a server runs for months, so what is older than
/// <see cref="RecentReads.Keep"/> is forgotten: the notes of accounts that are gone, or that nothing
/// reads any more, do not stay for as long as the server runs. A note that is missing means the same to
/// every user as one that is too old: read now.
/// </summary>
/// <typeparam name="TKey">What was read.</typeparam>
/// <typeparam name="TNote">What is noted about the read.</typeparam>
/// <param name="readAt">The time of the read a note is about.</param>
internal sealed class RecentReads<TKey, TNote>(Func<TNote, DateTimeOffset> readAt) where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, TNote> _notes = new();
    // When the old notes were last looked for, in ticks of UTC.
    private long _lookedAt;

    /// <summary>How many notes are kept.</summary>
    public int Count => _notes.Count;

    public bool TryGet(TKey key, out TNote note) => _notes.TryGetValue(key, out note!);

    /// <summary>Notes a read, and forgets the notes that are too old when they were not looked for lately.</summary>
    /// <param name="now">The time by the clock of whoever notes the read.</param>
    public void Note(TKey key, TNote note, DateTimeOffset now)
    {
        _notes[key] = note;
        ForgetOld(now);
    }

    /// <summary>Forgets every note, so that everything is read again at once.</summary>
    public void Clear() => _notes.Clear();

    private void ForgetOld(DateTimeOffset now)
    {
        var looked = Interlocked.Read(ref _lookedAt);
        var ticks = now.UtcTicks;
        if (ticks >= looked && ticks - looked < RecentReads.LookEvery.Ticks)
            return;
        // One of those that note a read at the same moment looks; the others go on.
        if (Interlocked.CompareExchange(ref _lookedAt, ticks, looked) != looked)
            return;
        foreach (var kept in _notes)
        {
            // Taken out only while it is still the note that was looked at: a read that is noted at this
            // moment stays.
            if (now - readAt(kept.Value) >= RecentReads.Keep)
                _notes.TryRemove(kept);
        }
    }
}
