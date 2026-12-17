using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Presenters;

/// <summary>
/// The plugin's numbers on a store's dashboard in BTCPay Server. They come from the plugin's own tables:
/// the dashboard is opened often, so nothing here asks an exchange, and every number is one count the
/// database answers from an index.
/// <para>
/// The numbers are read inside a page of BTCPay Server, and BTCPay Server takes an exception that leaves
/// a request with a plugin in its stack as that plugin's crash: it disables the plugin and restarts. So
/// a read that fails ends here, as a line in the log, and the dashboard is shown without the plugin's part.
/// </para>
/// </summary>
public sealed class StoreDashboard(IDbContextFactory<ExchangePayDbContext> dbFactory, DepositQueries deposits, RemovalState removal,
    ILogger<StoreDashboard> logger)
{
    /// <summary>The numbers of a store; null when there is nothing to show: no store, the plugin's data is being removed, or the read failed.</summary>
    public async Task<DashboardBoxViewModel?> ReadAsync(string? storeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storeId))
            return null;
        try
        {
            // A turn like every page takes: the removal waits for a dashboard that is being read.
            using var turn = removal.Enter();
            if (turn is null)
                return null;
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var accounts = db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId);
            var count = await accounts.CountAsync(cancellationToken);
            var runs = db.SettlementRuns.AsNoTracking().Where(r => r.StoreId == storeId && r.FinishedAt == null);
            return new DashboardBoxViewModel
            {
                StoreId = storeId,
                Accounts = count,
                KeysRefused = count == 0 ? 0 : await accounts.CountAsync(a => a.Enabled && a.AuthFailedAt != null, cancellationToken),
                // A deposit is the store's through one of its accounts: without an account there is none to count.
                DepositsWaiting = count == 0 ? 0 : await deposits.CountAsync(storeId, new DepositFilter { Owned = false, SetAside = false }, cancellationToken),
                // Runs and withdrawals keep their store when their account is taken away, so they are counted either way.
                RunsWaiting = await runs.CountAsync(r => r.State == SettlementRunState.NeedsPerson, cancellationToken) +
                              await runs.CountAsync(r => r.State == SettlementRunState.AwaitingApproval && r.Kind == SettlementRunKind.Forward, cancellationToken),
                PayoutsWaiting = await PayoutPages.CountNeedsAsync(db, storeId, cancellationToken),
                GiftCardsWaiting = await GiftCardPages.CountWaitingAsync(db, storeId, cancellationToken)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Whoever asked has left: nobody looks at the dashboard, and nothing went wrong.
            return null;
        }
        catch (Exception exception)
        {
            // The error's own text stays out of the log: nobody has checked what it holds.
            logger.LogWarning("Store {StoreId}: the dashboard's numbers could not be read ({Error})", storeId, exception.GetType().Name);
            return null;
        }
    }
}
