namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Whether the removal of the plugin's data has begun in this server process. It never goes back: once the
/// tables are on their way out nothing of the plugin may read or write them again, and the server is
/// restarted after a removal.
/// <para>
/// Work that reads or writes the plugin's tables for somebody outside (a page, a webhook, a payer's
/// invoice, a periodic task) takes a turn with <see cref="Enter"/> and gives it back when it is done, so
/// that the removal can wait until nobody is in the middle of something before the tables go.
/// </para>
/// </summary>
public sealed class RemovalState
{
    private int _begun;
    private int _atWork;

    public bool Begun => Volatile.Read(ref _begun) != 0;

    /// <summary>How many pieces of work hold a turn right now.</summary>
    public int AtWork => Volatile.Read(ref _atWork);

    public void Begin() => Interlocked.Exchange(ref _begun, 1);

    /// <summary>A turn for one piece of work; null once the removal has begun.</summary>
    public IDisposable? Enter()
    {
        // Counted first and asked second, both with a full barrier: either the removal that begins in
        // between finds this piece of work in the count, or this piece of work finds the removal begun.
        Interlocked.Increment(ref _atWork);
        if (!Begun)
            return new Turn(this);
        Interlocked.Decrement(ref _atWork);
        return null;
    }

    /// <summary>Waits until nobody holds a turn, for the given time at most. True when nobody does.</summary>
    public async Task<bool> WaitUntilIdleAsync(TimeSpan patience, CancellationToken cancellationToken = default)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (AtWork > 0)
        {
            if (waited.Elapsed >= patience)
                return false;
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private sealed class Turn(RemovalState state) : IDisposable
    {
        private int _givenBack;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _givenBack, 1) == 0)
                Interlocked.Decrement(ref state._atWork);
        }
    }
}
