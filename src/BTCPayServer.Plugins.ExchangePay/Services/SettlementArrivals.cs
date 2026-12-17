using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Waits for transfers to arrive at the main account. A run's arrival is awaited
/// from the moment its withdrawal was requested, and no longer once the withdrawal ended without leaving.
/// The main account's deposits of the asset are read every 2 minutes in the first hour, every 15 minutes
/// up to a day after the withdrawal was taken, then hourly for 14 more days, the arrival marked overdue.
/// One read serves every run towards the same main account and asset. A deposit is matched by its
/// transaction id, or, where either side has none or the exchange moved the funds inside its own books,
/// by the network, address, memo, amount and time when exactly one deposit fits. A match is only taken
/// for a withdrawal that is <c>Done</c>: an arrival never settles a withdrawal by itself. Nothing found
/// here is written into the main account's deposits.
/// </summary>
public sealed class SettlementArrivals(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    ILogger<SettlementArrivals> logger)
{
    public static readonly TimeSpan FirstHour = TimeSpan.FromHours(1);
    public static readonly TimeSpan OverdueAfter = TimeSpan.FromHours(24);
    public static readonly TimeSpan OverdueFor = TimeSpan.FromDays(14);
    /// <summary>A deposit may be dated a little before the withdrawal was requested: the clocks differ.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromMinutes(2);

    private static readonly SettlementStepState[] Leaving =
        [SettlementStepState.Sending, SettlementStepState.Accepted, SettlementStepState.Unknown, SettlementStepState.Done];
    private static readonly SettlementStepState[] NotLeaving =
        [SettlementStepState.Failed, SettlementStepState.Refused, SettlementStepState.NotSent, SettlementStepState.Cancelled];

    private readonly RecentReads<(string MainAccountId, string Asset), DateTimeOffset> _reads = new(at => at);

    /// <summary>How often the deposits are read for a run, by how long ago its withdrawal was requested and taken; null when no longer.</summary>
    public static TimeSpan? ReadEvery(DateTimeOffset requestedAt, DateTimeOffset takenAt, DateTimeOffset now)
    {
        if (now - requestedAt < FirstHour)
            return TimeSpan.FromMinutes(2);
        if (now - takenAt < OverdueAfter)
            return TimeSpan.FromMinutes(15);
        if (now - takenAt < OverdueAfter + OverdueFor)
            return TimeSpan.FromHours(1);
        return null;
    }

    /// <summary>One pass: the states follow the withdrawals, then the deposits that are due are read and matched.</summary>
    /// <summary>Forgets when the main accounts were last read, so that the next pass reads them at once.</summary>
    internal void ReadAgain() => _reads.Clear();

    public async Task PassAsync(CancellationToken cancellationToken = default)
    {
        await FollowWithdrawalsAsync(cancellationToken);

        List<Awaited> awaited;
        DateTimeOffset now;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            now = await db.NowAsync(cancellationToken);
            awaited = await (
                from r in db.SettlementRuns.AsNoTracking()
                join s in db.SettlementSteps.AsNoTracking() on r.Id equals s.RunId
                join d in db.SettlementDestinations.AsNoTracking() on r.DestinationId equals d.Id
                where r.Kind == SettlementRunKind.Forward && s.Kind == SettlementStepKind.Withdraw && s.RequestedAt != null &&
                      (r.ArrivalState == ArrivalState.Waiting || r.ArrivalState == ArrivalState.Overdue) && s.State == SettlementStepState.Done
                select new Awaited(r, s, d)).ToListAsync(cancellationToken);
        }
        foreach (var group in awaited.GroupBy(a => (a.Destination.MainAccountId, a.Destination.Asset)))
        {
            var every = group.Select(a => ReadEvery(a.Step.RequestedAt!.Value, a.Step.AnsweredAt ?? a.Step.RequestedAt!.Value, now))
                .OfType<TimeSpan>().DefaultIfEmpty(TimeSpan.Zero).Min();
            if (every == TimeSpan.Zero)
                continue;
            if (_reads.TryGet(group.Key, out var last) && now - last < every)
                continue;
            _reads.Note(group.Key, now, now);
            try
            {
                await MatchAsync(group.Key.MainAccountId, group.Key.Asset, group.ToList(), now, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "The deposits of {Asset} of main account {MainAccountId} could not be read for arrivals", group.Key.Asset, group.Key.MainAccountId);
            }
        }
    }

    private sealed record Awaited(SettlementRunData Run, SettlementStepData Step, SettlementDestinationData Destination);

    /// <summary>The arrival state of each transfer follows its withdrawal: awaited while it may leave, not once it did not, overdue after a day.</summary>
    private async Task FollowWithdrawalsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.NowAsync(cancellationToken);
        // Asked by the column that says "a transfer nobody awaits yet", which an index holds: by the
        // kind and the arrival state, PostgreSQL expects thousands of such runs and reads every run.
        await db.SettlementRuns
            .Where(r => r.NotAwaited &&
                        db.SettlementSteps.Any(s => s.RunId == r.Id && s.Kind == SettlementStepKind.Withdraw && s.RequestedAt != null && Leaving.Contains(s.State)))
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ArrivalState, ArrivalState.Waiting).SetProperty(r => r.UpdatedAt, now), cancellationToken);
        await db.SettlementRuns
            .Where(r => r.Kind == SettlementRunKind.Forward && (r.ArrivalState == ArrivalState.Waiting || r.ArrivalState == ArrivalState.Overdue) &&
                        !db.SettlementSteps.Any(s => s.RunId == r.Id && s.Kind == SettlementStepKind.Withdraw && Leaving.Contains(s.State)) &&
                        db.SettlementSteps.Any(s => s.RunId == r.Id && s.Kind == SettlementStepKind.Withdraw && NotLeaving.Contains(s.State)))
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ArrivalState, ArrivalState.None).SetProperty(r => r.UpdatedAt, now), cancellationToken);
        var overdue = now - OverdueAfter;
        var late = await db.SettlementRuns
            .Where(r => r.Kind == SettlementRunKind.Forward && r.ArrivalState == ArrivalState.Waiting &&
                        db.SettlementSteps.Any(s => s.RunId == r.Id && s.Kind == SettlementStepKind.Withdraw && (s.AnsweredAt ?? s.RequestedAt) < overdue))
            .Select(r => r.Id).ToListAsync(cancellationToken);
        if (late.Count == 0)
            return;
        await db.SettlementRuns.Where(r => late.Contains(r.Id) && r.ArrivalState == ArrivalState.Waiting)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ArrivalState, ArrivalState.Overdue).SetProperty(r => r.UpdatedAt, now), cancellationToken);
        foreach (var id in late)
            logger.LogWarning("Run {RunId}: the transfer has not arrived at the main account a day after it was taken", id);
    }

    private async Task MatchAsync(string mainAccountId, string asset, List<Awaited> runs, DateTimeOffset now, CancellationToken cancellationToken)
    {
        AccountData? main;
        List<string> taken;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            main = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == mainAccountId, cancellationToken);
            taken = await (
                from r in db.SettlementRuns.AsNoTracking()
                join d in db.SettlementDestinations.AsNoTracking() on r.DestinationId equals d.Id
                where d.MainAccountId == mainAccountId && d.Asset == asset && r.ArrivalDepositId != null
                select r.ArrivalDepositId!).ToListAsync(cancellationToken);
        }
        if (main is null)
            return;
        var from = runs.Min(r => r.Step.RequestedAt!.Value) - Slack;
        IReadOnlyList<DepositRecord> deposits;
        using (var limit = new CancellationTokenSource(MoneyRequests.CallLimit))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken))
            deposits = await clients.GetClient(main).GetDepositsAsync(new DepositQuery { From = from, To = now, Assets = [asset] }, linked.Token);
        deposits = deposits.Where(d => string.Equals(d.Asset, asset, StringComparison.OrdinalIgnoreCase)).ToArray();

        foreach (var awaited in runs.OrderBy(r => r.Step.RequestedAt))
        {
            var record = Find(awaited, deposits, taken);
            if (record is null)
                continue;
            if (record.State is DepositState.Pending or DepositState.Processing or DepositState.Held)
            {
                logger.LogInformation("Run {RunId}: the transfer is seen at the main account ({Deposit}), not credited yet", awaited.Run.Id, record.DepositId);
                continue;
            }
            if (record.State != DepositState.Settled)
                continue;
            if (await ArrivedAsync(awaited.Run, record.DepositId, record.Amount, null, cancellationToken))
            {
                taken.Add(record.DepositId);
                logger.LogInformation("Run {RunId}: {Amount} {Asset} arrived at the main account ({Deposit})", awaited.Run.Id, record.Amount, asset, record.DepositId);
            }
        }
    }

    /// <summary>The deposit that is this transfer's arrival, or null when none fits or more than one could be.</summary>
    internal static DepositRecord? Find(SettlementRunData run, SettlementStepData step, SettlementDestinationData destination,
        IReadOnlyList<DepositRecord> deposits, ICollection<string> taken) =>
        Find(new Awaited(run, step, destination), deposits, taken);

    private static DepositRecord? Find(Awaited awaited, IReadOnlyList<DepositRecord> deposits, ICollection<string> taken)
    {
        var (run, step, destination) = awaited;
        var free = deposits.Where(d => !taken.Contains(d.DepositId) && d.State != DepositState.Failed).ToArray();
        if (!string.IsNullOrWhiteSpace(step.TxId))
        {
            var byTx = free.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.TxId) && string.Equals(d.TxId.Trim(), step.TxId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byTx is not null)
                return byTx;
        }
        var fee = step.PlannedFee ?? 0m;
        var since = step.RequestedAt!.Value - Slack;
        // A transfer between two accounts of one exchange never reaches a chain: what each side calls its
        // transaction id is the exchange's own reference, and the two need not be the same text.
        var fits = free.Where(d =>
                (string.IsNullOrWhiteSpace(step.TxId) || string.IsNullOrWhiteSpace(d.TxId) || d.IsInternal) &&
                (d.NetworkId is null || d.NetworkId == destination.NetworkId) &&
                (string.IsNullOrWhiteSpace(d.Address) || string.Equals(d.Address.Trim(), destination.Address.Trim(), StringComparison.Ordinal)) &&
                (string.IsNullOrWhiteSpace(d.Memo) || string.Equals(d.Memo.Trim(), (destination.Memo ?? "").Trim(), StringComparison.Ordinal)) &&
                (run.ExpectedArrival is { } expected ? d.Amount == expected : d.Amount >= run.Amount - fee && d.Amount <= run.Amount) &&
                d.Timestamp >= since)
            .ToArray();
        return fits.Length == 1 ? fits[0] : null;
    }

    /// <summary>
    /// Marks a run's transfer arrived, and its destination proven when no transfer had arrived there
    /// before. False when the arrival was no longer awaited or the deposit is already another run's.
    /// </summary>
    internal async Task<bool> ArrivedAsync(SettlementRunData run, string? depositId, decimal? amount, string? decisionId, CancellationToken cancellationToken)
    {
        try
        {
            return await SettlementSql.TransactAsync(dbFactory, db => ArrivedAsync(db, run.Id, depositId, amount, cancellationToken), cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    /// <summary>The same, inside the caller's transaction.</summary>
    internal static async Task<bool> ArrivedAsync(ExchangePayDbContext db, string runId, string? depositId, decimal? amount, CancellationToken cancellationToken)
    {
        var now = await db.NowAsync(cancellationToken);
        var locked = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockRun, runId).ToListAsync(cancellationToken)).FirstOrDefault();
        if (locked is null || locked.ArrivalState is not (ArrivalState.Waiting or ArrivalState.Overdue))
            return false;
        locked.ArrivalState = ArrivalState.Arrived;
        locked.ArrivalDepositId = depositId;
        locked.ArrivedAmount = amount;
        locked.ArrivedAt = now;
        locked.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        // The first transfer that arrives proves the address, whether it was a proof transfer or, where no
        // person confirms addresses, an ordinary one.
        await db.SettlementDestinations.Where(d => d.Id == locked.DestinationId && d.ProvenAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.ProvenAt, now)
                .SetProperty(d => d.ConfirmedAt, d => d.ConfirmedAt ?? now), cancellationToken);
        // The pools of the asset that wait for the proof or for this transfer are planned again.
        if (await db.SettlementDestinations.AsNoTracking().Where(d => d.Id == locked.DestinationId).Select(d => new { d.StoreId, d.Asset })
                .FirstOrDefaultAsync(cancellationToken) is { } where &&
            (await SettlementSql.SettingsAsync(db, where.StoreId, share: false, cancellationToken)) is { Enabled: true } settings &&
            settings.Trigger != Configuration.SettlementTrigger.Manual)
            await db.SettlementPools.Where(p => p.StoreId == where.StoreId && p.Asset == where.Asset && p.Available > 0m &&
                                                p.FailedRuns < SettlementRuns.FailedRunsToStop && (p.PlanAfter == null || p.PlanAfter > now))
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.PlanAfter, now), cancellationToken);
        return true;
    }
}
