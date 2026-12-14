using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Every hour, the settlement checks (<see cref="SettlementChecks.RunHourlyAsync"/>): the
/// books of every pool, the balances of the exchange accounts that hold pools, and holds whose holder has
/// ended. One server process makes them, and at most once in fifty minutes, however many processes run.
/// </summary>
public sealed class SettlementHourlyCheck(SettlementChecks checks, TimeProvider time, ILogger<SettlementHourlyCheck> logger) : IPeriodicTask
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private const string WholeRun = "run";

    private readonly FaultLog _faults = new(time);

    public async Task Do(CancellationToken cancellationToken)
    {
        try
        {
            await checks.RunHourlyAsync(cancellationToken);
            if (_faults.Clear(WholeRun))
                logger.LogInformation("The hourly settlement check works again");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (_faults.IsNews(WholeRun))
                logger.LogError(ex, "The hourly settlement check failed; it is tried again in an hour");
        }
    }
}
