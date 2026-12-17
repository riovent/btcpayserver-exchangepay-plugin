using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Looks up the gift cards whose code was sent and whose outcome nobody knows
/// (<see cref="GiftCardPayments.LookUpAsync"/>): the answer of the exchange was lost, or the server stopped
/// before it was written down. Each such entry ends as redeemed and credited, as not redeemed, or with a
/// person. The lookups ask the exchange, so they have a loop of their own (<see cref="OwnLoop"/>).
/// </summary>
public sealed class GiftCardLookups(GiftCardPayments payments, TimeProvider time, ILogger<GiftCardLookups> logger) : BackgroundService
{
    /// <summary>From the end of one run to the start of the next.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const string WholeRun = "run";

    private readonly FaultLog _faults = new(time);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => OwnLoop.RunAsync(RunAsync, Interval, time, stoppingToken);

    /// <summary>
    /// One run. A run that fails is written to the log when the fault starts and when it is over, and is
    /// never the end of the loop. An exchange that does not answer is no fault of a run: the entry it was
    /// asked about is looked up again later, at growing intervals.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await payments.LookUpAsync(cancellationToken);
            if (_faults.Clear(WholeRun))
                logger.LogInformation("Looking up gift cards works again");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (_faults.IsNews(WholeRun))
                logger.LogError(ex, "Looking up gift cards failed; it is tried again in {Seconds} seconds", Interval.TotalSeconds);
        }
    }
}
