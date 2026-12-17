namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// The loop of a task that asks exchanges and so has a loop of its own: one run, a wait, the next run,
/// until the server stops. The server has three loops for the periodic tasks of itself and of every
/// plugin together, and a task that waits for an exchange would hold one of them for as long as it takes.
/// </summary>
internal static class OwnLoop
{
    /// <param name="run">One run. It lets no error out but the one of being stopped.</param>
    /// <param name="interval">From the end of one run to the start of the next. The first run is made at once.</param>
    public static async Task RunAsync(Func<CancellationToken, Task> run, TimeSpan interval, TimeProvider time, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await run(stoppingToken);
                await Task.Delay(interval, time, stoppingToken);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                // The server stops: whatever the run was in the middle of ends with it, without a word.
                break;
            }
        }
    }
}
