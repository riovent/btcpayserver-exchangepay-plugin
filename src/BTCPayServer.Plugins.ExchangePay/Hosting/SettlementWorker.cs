using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// The worker of settlement. It runs in every BTCPay process, wakes every
/// <see cref="Tick"/> and at once when this process made a pool due, and on each pass: carries on the
/// runs it holds or whose holder's lease ran out, sends the late lookups that are due, follows the open
/// requests of runs that have ended, and plans the pools that are due. It does nothing while no store has
/// settlement switched on and no run is open. The withdrawals that pay payouts come first in a pass: a
/// person pressed Send for each of them.
/// </summary>
public sealed class SettlementWorker(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    MoneyRequests requests,
    SettlementRuns runs,
    SettlementPlanner planner,
    SettlementBooking booking,
    SettlementArrivals arrivals,
    PayoutWithdrawals payouts,
    SettlementSignal signal,
    TimeProvider time,
    ILogger<SettlementWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    /// <summary>The most runs, and the most pools, one pass takes on.</summary>
    internal const int Batch = 100;

    private readonly FaultLog _faults = new(time);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken);
                if (_faults.Clear("pass"))
                    logger.LogInformation("The settlement worker works again");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                if (_faults.IsNews("pass"))
                    logger.LogError(e, "A pass of the settlement worker failed; it is tried again in {Seconds} seconds", Tick.TotalSeconds);
            }
            await signal.WaitAsync(Tick, stoppingToken);
        }
    }

    /// <summary>One pass. Each run, lookup and pool is worked on by itself: one that fails does not stop the others.</summary>
    public async Task PassAsync(CancellationToken cancellationToken = default)
    {
        List<string> runIds;
        List<string> lateKeys;
        List<(string StepId, string RunId)> leftOpen;
        List<(string PoolId, string StoreId)> fresh;
        List<string> due;
        var owner = requests.LeaseOwner;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            // Every query that takes a batch has an order: without one the database returns whichever
            // rows it likes, and the server's log gets a warning about it from Entity Framework.
            runIds = await db.SettlementRuns.AsNoTracking()
                .Where(r => r.FinishedAt == null &&
                            (r.State == SettlementRunState.Ready || r.State == SettlementRunState.Running || r.State == SettlementRunState.NeedsPerson) &&
                            (r.LeaseOwner == owner || r.LeaseOwner == null || r.LeaseUntil < now))
                .OrderBy(r => r.CreatedAt).Select(r => r.Id).Take(Batch).ToListAsync(cancellationToken);
            lateKeys = await (
                from s in db.SettlementSteps.AsNoTracking()
                join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
                where s.State == SettlementStepState.NotSent && s.NextLookupAt <= now && s.LookupUntil > now
                select r.HoldKey).Distinct().OrderBy(k => k).Take(Batch).ToListAsync(cancellationToken);
            // Payout withdrawals a person settled are looked up with the steps of their hold key.
            var latePayoutKeys = await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => (w.State == PayoutWithdrawalState.NotSent || w.State == PayoutWithdrawalState.Failed) &&
                            w.NextLookupAt <= now && w.LookupUntil > now)
                .Select(w => w.HoldKey).Distinct().OrderBy(k => k).Take(Batch).ToListAsync(cancellationToken);
            lateKeys = lateKeys.Union(latePayoutKeys, StringComparer.Ordinal).ToList();
            leftOpen = (await (
                from s in db.SettlementSteps.AsNoTracking()
                join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
                where r.FinishedAt != null &&
                      (s.State == SettlementStepState.Sending || s.State == SettlementStepState.Accepted || s.State == SettlementStepState.Unknown) &&
                      (s.NextLookupAt == null || s.NextLookupAt <= now) &&
                      (r.LeaseOwner == owner || r.LeaseOwner == null || r.LeaseUntil < now)
                orderby s.NextLookupAt, s.Id
                select new { StepId = s.Id, RunId = r.Id }).Take(Batch).ToListAsync(cancellationToken))
                .Select(x => (x.StepId, x.RunId)).ToList();
            fresh = (await db.SettlementPools.AsNoTracking()
                .Where(p => p.Available > 0m && p.PlanAfter == null && p.PlanNote == null &&
                            !db.SettlementRuns.Any(r => r.PoolId == p.Id && r.FinishedAt == null))
                .OrderBy(p => p.Id).Select(p => new { p.Id, p.StoreId }).Take(Batch).ToListAsync(cancellationToken))
                .Select(x => (x.Id, x.StoreId)).ToList();
            due = await db.SettlementPools.AsNoTracking()
                .Where(p => p.Available > 0m && p.PlanAfter <= now)
                .OrderBy(p => p.PlanAfter).Select(p => p.Id).Take(Batch).ToListAsync(cancellationToken);
        }

        PayoutWork? payoutWork = null;
        await SafelyAsync("payouts", async () => payoutWork = await payouts.FindWorkAsync(cancellationToken), cancellationToken);
        foreach (var rowId in payoutWork?.Process ?? [])
            await SafelyAsync($"payout:{rowId}", () => payouts.ProcessAsync(rowId, cancellationToken), cancellationToken);
        foreach (var rowId in payoutWork?.Sync ?? [])
            await SafelyAsync($"payout-sync:{rowId}", () => payouts.SyncAsync(rowId, cancellationToken), cancellationToken);

        foreach (var runId in runIds)
            await SafelyAsync($"run:{runId}", async () =>
            {
                if (await requests.TakeRunAsync(runId, cancellationToken))
                    await runs.ProcessAsync(runId, cancellationToken);
            }, cancellationToken);

        foreach (var holdKey in lateKeys)
            await SafelyAsync($"late:{holdKey}", () => requests.LookUpLateAsync(holdKey, booking, beforeSend: false, cancellationToken), cancellationToken);

        foreach (var (stepId, runId) in leftOpen)
            await SafelyAsync($"step:{stepId}", async () =>
            {
                if (await requests.TakeRunAsync(runId, cancellationToken))
                    await requests.FollowAsync(stepId, booking, cancellationToken);
            }, cancellationToken);

        if (fresh.Count > 0)
            await SafelyAsync("fresh", () => ScheduleFreshAsync(fresh, cancellationToken), cancellationToken);

        foreach (var poolId in due)
            await SafelyAsync($"pool:{poolId}", async () =>
            {
                var outcome = await planner.PlanAsync(poolId, cancellationToken);
                if (outcome.RunId is { } runId && await requests.TakeRunAsync(runId, cancellationToken))
                    await runs.ProcessAsync(runId, cancellationToken);
            }, cancellationToken);

        // Last, so that a transfer sent in this pass is awaited at once.
        await SafelyAsync("arrivals", () => arrivals.PassAsync(cancellationToken), cancellationToken);
    }

    /// <summary>A pool that got something available and was never planned is due by its store's trigger.</summary>
    private async Task ScheduleFreshAsync(List<(string PoolId, string StoreId)> pools, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.NowAsync(cancellationToken);
        foreach (var store in pools.GroupBy(p => p.StoreId))
        {
            var settings = await SettlementSql.SettingsAsync(db, store.Key, share: false, cancellationToken);
            if (!settings.Enabled || SettlementSchedule.WhenAvailable(settings, now) is not { } when)
                continue;
            var ids = store.Select(p => p.PoolId).ToList();
            await db.SettlementPools.Where(p => ids.Contains(p.Id) && p.PlanAfter == null && p.PlanNote == null)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.PlanAfter, when), cancellationToken);
        }
    }

    private async Task SafelyAsync(string key, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work();
            _faults.Clear(key);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            if (_faults.IsNews(key))
                logger.LogError(e, "Settlement: work on {Key} failed; it is tried again at the next pass", key);
        }
    }
}
