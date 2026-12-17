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
/// <para>
/// What a pass finds is worked by exchange account: the work of one account one piece after the other, in
/// the order above, and accounts side by side, up to <see cref="AccountsOfAnExchangeAtOnce"/> of one
/// exchange. Accounts at different exchanges never wait for each other, so an exchange that answers slowly
/// or not at all holds up its own accounts only. The worker waits <see cref="Tick"/> for the accounts of a
/// pass and then looks for work again; an account that is still at work is left out until it has ended,
/// and what is due for it takes no place in what a pass takes on.
/// </para>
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
    /// <summary>The most accounts of one exchange that are worked on at the same time.</summary>
    internal const int AccountsOfAnExchangeAtOnce = 4;
    /// <summary>The lane of the pass over what should have arrived; it is no account's and no exchange's.</summary>
    private const string ArrivalsLane = "(arrivals)";

    private readonly FaultLog _faults = new(time);
    private WorkLanes? _lanes;

    // Made with the first pass: the log a lane's failure goes to is this worker's own.
    private WorkLanes Lanes => _lanes ??= new WorkLanes(AccountsOfAnExchangeAtOnce, (lane, e) =>
    {
        if (_faults.IsNews($"lane:{lane}"))
            logger.LogError(e, "Settlement: the work for {Lane} ended with a failure; it is tried again at the next pass", lane);
    });

    /// <summary>The accounts that were given work and have not ended it.</summary>
    internal int AccountsAtWork => _lanes?.WorkingLanes.Count(lane => lane != ArrivalsLane) ?? 0;

    /// <summary>Ends when every account that is at work at this moment has ended its work.</summary>
    internal Task WhenIdleAsync() => _lanes?.WhenIdleAsync() ?? Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                await PassAsync(Tick, stoppingToken);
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
            await signal.WaitAsync(UntilNextPass(System.Diagnostics.Stopwatch.GetElapsedTime(started)), stoppingToken);
        }
        // Work that was under way is stopped with the same signal: the worker has ended when it has.
        await WhenIdleAsync();
    }

    /// <summary>
    /// How long the worker waits for a signal before its next pass. A pass that waited for work which is
    /// still under way has spent that much of the wait already: the worker looks for work every
    /// <see cref="Tick"/>, however long an exchange takes to answer.
    /// </summary>
    internal TimeSpan UntilNextPass(TimeSpan passTook) =>
        (_lanes?.Working ?? 0) == 0 || passTook <= TimeSpan.Zero ? Tick : passTook >= Tick ? TimeSpan.Zero : Tick - passTook;

    /// <summary>
    /// One pass that is over when all its work is. Each run, lookup and pool is worked on by itself: one
    /// that fails does not stop the others.
    /// </summary>
    public Task PassAsync(CancellationToken cancellationToken = default) => PassAsync(Timeout.InfiniteTimeSpan, cancellationToken);

    /// <summary>
    /// One pass that waits no longer than <paramref name="wait"/> for the accounts it gave work to. What is
    /// not over by then goes on, and the next pass leaves those accounts out.
    /// </summary>
    internal async Task PassAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        // The accounts that are still at work on what an earlier pass gave them. Nothing is looked for on
        // their behalf: it would only take the places of work that can be done.
        IReadOnlyList<string> busy = [.. Lanes.WorkingLanes.Where(lane => lane != ArrivalsLane)];
        var (runIds, lateKeys, leftOpen, fresh, due) = await FindAsync(busy, cancellationToken);

        PayoutWork? payoutWork = null;
        await SafelyAsync("payouts", async () => payoutWork = await payouts.FindWorkAsync(busy, cancellationToken), cancellationToken);

        // The work of the pass, by exchange account and in the order it is done in. The account is named
        // by the key under which its money is held, so no two pieces of one account are worked at once.
        var work = new AccountWork();
        foreach (var rowId in payoutWork?.Process ?? [])
            work.Add(payoutWork!.HoldKeys[rowId], $"payout:{rowId}", () => payouts.ProcessAsync(rowId, cancellationToken));
        foreach (var rowId in payoutWork?.Sync ?? [])
            work.Add(payoutWork!.HoldKeys[rowId], $"payout-sync:{rowId}", () => payouts.SyncAsync(rowId, cancellationToken));

        foreach (var (runId, holdKey) in runIds)
            work.Add(holdKey, $"run:{runId}", async () =>
            {
                if (await requests.TakeRunAsync(runId, cancellationToken))
                    await runs.ProcessAsync(runId, cancellationToken);
            });

        foreach (var holdKey in lateKeys)
            work.Add(holdKey, $"late:{holdKey}", () => requests.LookUpLateAsync(holdKey, booking, beforeSend: false, cancellationToken));

        foreach (var (stepId, runId, holdKey) in leftOpen)
            work.Add(holdKey, $"step:{stepId}", async () =>
            {
                if (await requests.TakeRunAsync(runId, cancellationToken))
                    await requests.FollowAsync(stepId, booking, cancellationToken);
            });

        // A pool names its account by the account's own key, which is the key its money is held under
        // wherever the exchange tells its accounts apart.
        foreach (var (poolId, accountKey) in due)
            work.Add(accountKey, $"pool:{poolId}", async () =>
            {
                var outcome = await planner.PlanAsync(poolId, cancellationToken);
                if (outcome.RunId is { } runId && await requests.TakeRunAsync(runId, cancellationToken))
                    await runs.ProcessAsync(runId, cancellationToken);
            });

        // An account that started work since this pass looked is left as it is: what was found for it is
        // found again when it has ended. Every key of an account starts with its exchange.
        foreach (var (account, pieces) in work.ByAccount)
            Lanes.TryStart(account, AccountService.ExchangeOfKey(account), async () =>
            {
                foreach (var (key, piece) in pieces)
                    await SafelyAsync(key, piece, cancellationToken);
            });
        await WaitAsync(wait, cancellationToken);

        if (fresh.Count > 0)
            await SafelyAsync("fresh", () => ScheduleFreshAsync(fresh, cancellationToken), cancellationToken);

        // Last, so that a transfer sent in this pass is awaited at once.
        Lanes.TryStart(ArrivalsLane, ArrivalsLane, () => SafelyAsync("arrivals", () => arrivals.PassAsync(cancellationToken), cancellationToken));
        // One wait for the whole pass: what the accounts took of it is not waited a second time.
        var left = wait == Timeout.InfiniteTimeSpan ? wait : wait > waited.Elapsed ? wait - waited.Elapsed : TimeSpan.Zero;
        await WaitAsync(left, cancellationToken);
    }

    /// <summary>What a pass found to do, apart from the withdrawals that pay payouts.</summary>
    /// <param name="Runs">The open runs this process holds or may take, oldest first, each with its account.</param>
    /// <param name="LateKeys">The accounts with a request that was settled as not sent and is due for a late lookup.</param>
    /// <param name="LeftOpen">The open requests of runs that have ended, each with its run and its account.</param>
    /// <param name="Fresh">The pools that got something available and were never planned, each with its store.</param>
    /// <param name="Due">The pools that are due for planning, each with its account.</param>
    internal sealed record Found(
        IReadOnlyList<(string Id, string HoldKey)> Runs,
        IReadOnlyList<string> LateKeys,
        IReadOnlyList<(string StepId, string RunId, string HoldKey)> LeftOpen,
        IReadOnlyList<(string PoolId, string StoreId)> Fresh,
        IReadOnlyList<(string Id, string AccountKey)> Due);

    /// <summary>
    /// Looks for the work of a pass. Nothing is looked for on behalf of the accounts in
    /// <paramref name="busy"/>: each list takes on <see cref="Batch"/> at most, and what cannot be worked
    /// now must not take the places of what can.
    /// </summary>
    internal async Task<Found> FindAsync(IReadOnlyCollection<string> busy, CancellationToken cancellationToken = default)
    {
        List<(string Id, string HoldKey)> runIds;
        List<string> lateKeys;
        List<(string StepId, string RunId, string HoldKey)> leftOpen;
        List<(string PoolId, string StoreId)> fresh;
        List<(string Id, string AccountKey)> due;
        var owner = requests.LeaseOwner;
        var someBusy = busy.Count > 0;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            // Every query that takes a batch has an order: without one the database returns whichever
            // rows it likes, and the server's log gets a warning about it from Entity Framework.
            runIds = (await db.SettlementRuns.AsNoTracking()
                .Where(r => r.FinishedAt == null &&
                            (r.State == SettlementRunState.Ready || r.State == SettlementRunState.Running || r.State == SettlementRunState.NeedsPerson) &&
                            (r.LeaseOwner == owner || r.LeaseOwner == null || r.LeaseUntil < now) &&
                            (!someBusy || !busy.Contains(r.HoldKey)))
                .OrderBy(r => r.CreatedAt).Select(r => new { r.Id, r.HoldKey }).Take(Batch).ToListAsync(cancellationToken))
                .Select(x => (x.Id, x.HoldKey)).ToList();
            lateKeys = await (
                from s in db.SettlementSteps.AsNoTracking()
                join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
                where s.State == SettlementStepState.NotSent && s.NextLookupAt <= now && s.LookupUntil > now &&
                      (!someBusy || !busy.Contains(r.HoldKey))
                select r.HoldKey).Distinct().OrderBy(k => k).Take(Batch).ToListAsync(cancellationToken);
            // Payout withdrawals a person settled are looked up with the steps of their hold key.
            var latePayoutKeys = await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => (w.State == PayoutWithdrawalState.NotSent || w.State == PayoutWithdrawalState.Failed) &&
                            w.NextLookupAt <= now && w.LookupUntil > now &&
                            (!someBusy || !busy.Contains(w.HoldKey)))
                .Select(w => w.HoldKey).Distinct().OrderBy(k => k).Take(Batch).ToListAsync(cancellationToken);
            lateKeys = lateKeys.Union(latePayoutKeys, StringComparer.Ordinal).ToList();
            leftOpen = (await (
                from s in db.SettlementSteps.AsNoTracking()
                join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
                where r.FinishedAt != null &&
                      (s.State == SettlementStepState.Sending || s.State == SettlementStepState.Accepted || s.State == SettlementStepState.Unknown) &&
                      (s.NextLookupAt == null || s.NextLookupAt <= now) &&
                      (r.LeaseOwner == owner || r.LeaseOwner == null || r.LeaseUntil < now) &&
                      (!someBusy || !busy.Contains(r.HoldKey))
                orderby s.NextLookupAt, s.Id
                select new { StepId = s.Id, RunId = r.Id, r.HoldKey }).Take(Batch).ToListAsync(cancellationToken))
                .Select(x => (x.StepId, x.RunId, x.HoldKey)).ToList();
            fresh = (await db.SettlementPools.AsNoTracking()
                .Where(p => p.Available > 0m && p.PlanAfter == null && p.PlanNote == null &&
                            !db.SettlementRuns.Any(r => r.PoolId == p.Id && r.FinishedAt == null))
                .OrderBy(p => p.Id).Select(p => new { p.Id, p.StoreId }).Take(Batch).ToListAsync(cancellationToken))
                .Select(x => (x.Id, x.StoreId)).ToList();
            due = (await db.SettlementPools.AsNoTracking()
                .Where(p => p.Available > 0m && p.PlanAfter <= now && (!someBusy || !busy.Contains(p.AccountKey)))
                .OrderBy(p => p.PlanAfter).Select(p => new { p.Id, p.AccountKey }).Take(Batch).ToListAsync(cancellationToken))
                .Select(x => (x.Id, x.AccountKey)).ToList();
        }
        return new Found(runIds, lateKeys, leftOpen, fresh, due);
    }

    /// <summary>
    /// Waits for the work that is under way, no longer than <paramref name="wait"/> by the clock on the
    /// wall: how long a pass waits has nothing to do with the time the books are kept in.
    /// </summary>
    private async Task WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        try
        {
            await Lanes.WhenIdleAsync().WaitAsync(wait, cancellationToken);
        }
        catch (TimeoutException)
        {
            // Some account takes longer than a pass waits. Its work goes on; the pass does not wait for it.
        }
        catch (OperationCanceledException)
        {
            // The work is stopped by the same signal. A pass that says it was stopped has nothing under way.
            await Lanes.WhenIdleAsync();
            throw;
        }
        // Work that was stopped ends without a word: the pass says that it did not come to its end.
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>The pieces of work of one pass, kept by exchange account in the order they were added in.</summary>
    private sealed class AccountWork
    {
        private readonly Dictionary<string, List<(string Key, Func<Task> Piece)>> _pieces = new(StringComparer.Ordinal);
        private readonly List<string> _accounts = [];

        public void Add(string account, string key, Func<Task> piece)
        {
            if (!_pieces.TryGetValue(account, out var pieces))
            {
                _pieces[account] = pieces = [];
                _accounts.Add(account);
            }
            pieces.Add((key, piece));
        }

        /// <summary>The accounts in the order their first piece was added in, each with its pieces.</summary>
        public IEnumerable<(string Account, IReadOnlyList<(string Key, Func<Task> Piece)> Pieces)> ByAccount =>
            _accounts.Select(account => (account, (IReadOnlyList<(string, Func<Task>)>)_pieces[account]));
    }

    /// <summary>A pool that got something available and was never planned is due by its store's trigger.</summary>
    private async Task ScheduleFreshAsync(IReadOnlyList<(string PoolId, string StoreId)> pools, CancellationToken cancellationToken)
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
