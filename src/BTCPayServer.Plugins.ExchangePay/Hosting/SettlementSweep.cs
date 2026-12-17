using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Every five minutes, brings the settlement ledger in line with the deposits whose count mark and state
/// disagree (<see cref="SettlementLedger.SweepAsync"/>). Nothing to do on a server where no store ever
/// switched settlement on.
/// </summary>
public sealed class SettlementSweep(SettlementLedger ledger, RemovalState removal, TimeProvider time, ILogger<SettlementSweep> logger) : IPeriodicTask
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private const string WholeRun = "run";

    private readonly FaultLog _faults = new(time);

    public async Task Do(CancellationToken cancellationToken)
    {
        // The server goes on calling this until it restarts, also while the plugin's data is being removed.
        using var turn = removal.Enter();
        if (turn is null)
            return;
        try
        {
            await ledger.SweepAsync(cancellationToken);
            if (_faults.Clear(WholeRun))
                logger.LogInformation("The settlement ledger's sweep works again");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (_faults.IsNews(WholeRun))
                logger.LogError(ex, "The settlement ledger's sweep failed; it is tried again in five minutes");
        }
    }
}
