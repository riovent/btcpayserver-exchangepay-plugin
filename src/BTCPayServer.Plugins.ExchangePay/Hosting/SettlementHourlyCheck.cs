using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Every hour, the settlement checks (<see cref="SettlementChecks.RunHourlyAsync"/>): the
/// books of every pool, the balances of the exchange accounts that hold pools, and holds whose holder has
/// ended. One server process makes them, and at most once in fifty minutes, however many processes run.
/// <para>
/// The check has a loop of its own (<see cref="OwnLoop"/>) and is not one of BTCPay Server's periodic
/// tasks. It asks the exchanges for balances, one account after the other, and an exchange may take up to
/// a minute to answer.
/// </para>
/// </summary>
public sealed class SettlementHourlyCheck(SettlementChecks checks, TimeProvider time, ILogger<SettlementHourlyCheck> logger) : BackgroundService
{
    /// <summary>From the end of one run to the start of the next. The first run is made when the server starts.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private const string WholeRun = "run";

    private readonly FaultLog _faults = new(time);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => OwnLoop.RunAsync(RunAsync, Interval, time, stoppingToken);

    /// <summary>
    /// One run. A run that fails is written to the log when the fault starts and when it is over, and is
    /// never the end of the loop: the next run is made an hour later.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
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
