namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// A signal for one waiter. However often it is raised before the waiter looks, the waiter wakes once:
/// what it does then covers every raise before it.
/// </summary>
public sealed class WakeSignal
{
    private readonly SemaphoreSlim _raised = new(0, 1);

    /// <summary>Raises the signal. When it is raised already there is nothing to add.</summary>
    public void Raise()
    {
        try
        {
            _raised.Release();
        }
        catch (SemaphoreFullException)
        {
            // Raised already: the waiter wakes once for all of them.
        }
    }

    /// <summary>
    /// Waits until the signal is raised or the time is over, whichever comes first, and takes the signal
    /// down again. True when it was raised.
    /// </summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _raised.WaitAsync(timeout, cancellationToken);
}
