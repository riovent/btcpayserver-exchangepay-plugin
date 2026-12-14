using System.Collections.Concurrent;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Carries a conversion run from <c>Ready</c> to its end: takes
/// the hold, inserts its steps one at a time, sends and follows them through <see cref="MoneyRequests"/>,
/// and ends the run in one transaction with the return of what it still holds. It works only on runs this
/// process holds the lease of.
/// </summary>
public sealed class SettlementRuns(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    MoneyRequests requests,
    SettlementBooking booking,
    SettlementPlanner planner,
    ISettlementPrices prices,
    ExchangeClientProvider clients,
    IStoreGateway stores,
    SettlementForwarding forwarding,
    ILogger<SettlementRuns> logger)
{
    /// <summary>After this many failed runs in a row a pool is not planned again until a person looks.</summary>
    public const int FailedRunsToStop = 3;
    /// <summary>A transfer back is tried again after these waits; after the last, the run needs a person.</summary>
    public static readonly TimeSpan[] TransferBackWaits = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];
    /// <summary>A run that waited longer than this before its first step reads the deposits again.</summary>
    public static readonly TimeSpan ReadAgainAfter = TimeSpan.FromMinutes(10);
    /// <summary>The most steps one call moves a run on, so that one run does not keep the worker.</summary>
    private const int MovesPerCall = 12;

    public const string WaitsForHoldText = "Waits: another request on this exchange account is not finished.";
    public const string ReadFailedText = "Waits: the deposits of this account could not be read again before the first request.";
    public const string NoPriceBeforeSaleText = "The price could not be read just before the sale.";
    public const string PriceFellText = "The price fell from {0} to {1}, more than {2} percent, after the sale was planned.";
    public const string NoMarketText = "The exchange no longer offers the market {0}/{1} on this account.";
    public const string TransferBackFailedText = "The transfer back to the funding wallet failed {0} times.";
    public const string RunEndedText = "The run ended.";

    private readonly ConcurrentDictionary<string, bool> _readAgain = new(StringComparer.Ordinal);

    private static bool Ended(SettlementStepState state) =>
        state is SettlementStepState.Done or SettlementStepState.Failed or SettlementStepState.Refused
            or SettlementStepState.NotSent or SettlementStepState.Cancelled;

    private static decimal SoldBy(SettlementStepData? sell) =>
        sell is { State: SettlementStepState.Done or SettlementStepState.Failed, Sold: > 0m and var sold } ? sold : 0m;

    /// <summary>Moves the run on as far as it can go now. Does nothing when this process does not hold its lease.</summary>
    public async Task ProcessAsync(string runId, CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < MovesPerCall; i++)
        {
            if (!await MoveAsync(runId, cancellationToken))
                return;
        }
    }

    /// <summary>One move. True when the run changed and is worth another look at once.</summary>
    private async Task<bool> MoveAsync(string runId, CancellationToken cancellationToken)
    {
        SettlementRunData? run;
        List<SettlementStepData> steps;
        AccountData? account;
        DateTimeOffset now;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            run = await db.SettlementRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);
            if (run is null || run.FinishedAt is not null || run.LeaseOwner != requests.LeaseOwner)
                return false;
            steps = await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync(cancellationToken);
            account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == run.AccountId, cancellationToken);
            now = await db.NowAsync(cancellationToken);
        }

        switch (run.State)
        {
            case SettlementRunState.Ready:
                return await StartAsync(run, account, now, cancellationToken);
            case SettlementRunState.Running:
            case SettlementRunState.NeedsPerson:
                break;
            default:
                return false;
        }

        if (steps.Count == 0)
        {
            if (run.State != SettlementRunState.Running)
                return false;
            if (account is null)
                return await EndAsync(run, SettlementRunState.Cancelled, "The exchange account of this run no longer exists.", cancellationToken);
            if (run.Kind == SettlementRunKind.Forward)
            {
                var (draft, why) = await forwarding.WithdrawalAsync(run, account, cancellationToken);
                return draft is null
                    ? await EndAsync(run, SettlementRunState.Cancelled, why!, cancellationToken)
                    : await AddAsync(run, draft, null, cancellationToken);
            }
            return AccountCapabilities.Parse(account.Capabilities) is { HasSeparateTradingWallet: true }
                ? await AddAsync(run, new SettlementStepData
                {
                    Seq = 1, Kind = SettlementStepKind.TransferToTrading, Asset = run.Asset, Amount = run.Amount,
                    FromWallet = WalletKind.Funding, ToWallet = WalletKind.Trading
                }, null, cancellationToken)
                : await AddSellAsync(run, account, 1, wallet: false, cancellationToken);
        }

        var last = steps[^1];
        if (!Ended(last.State))
        {
            StepProgress progress;
            if (last.State == SettlementStepState.Planned)
            {
                if (run.State != SettlementRunState.Running || last.NextLookupAt > now)
                    return false;
                progress = await requests.SendAsync(last.Id, booking, cancellationToken,
                    last.Kind == SettlementStepKind.Sell && account is not null ? PriceCheck(run, account)
                    : last.Kind == SettlementStepKind.Withdraw ? forwarding.SendCheck(run) : null);
            }
            else
            {
                if (last.State != SettlementStepState.Sending && last.NextLookupAt is { } next && next > now)
                    return await NeedsPersonAsync(run, MoneyRequests.NeedsPerson(last, now), cancellationToken);
                progress = await requests.FollowAsync(last.Id, booking, cancellationToken);
            }
            if (progress.LeaseLost)
                return false;
            if (Ended(progress.State))
                return true;
            return await NeedsPersonAsync(run, progress.NeedsPerson, cancellationToken);
        }

        if (run.State == SettlementRunState.NeedsPerson)
        {
            // The step that stopped the run ended after the run stopped: a lookup settled it after all.
            if (last.UpdatedAt > run.UpdatedAt)
                return await SetStateAsync(run, SettlementRunState.Running, "", cancellationToken);
            return false;
        }
        var movedByHand = last.Kind == SettlementStepKind.TransferToFunding && last.State != SettlementStepState.Done &&
                          await MovedByHandAsync(last.Id, cancellationToken);
        return await NextAsync(run, account, steps, last, movedByHand, cancellationToken);
    }

    /// <summary>Whether a person said that the funds of a failed transfer back are in the funding wallet (decision MovedByHand).</summary>
    private async Task<bool> MovedByHandAsync(string stepId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Decisions.AnyAsync(d => d.StepId == stepId && d.Action == SettlementDecisions.MovedByHandAction, cancellationToken);
    }

    /// <summary>A <c>Ready</c> run: still allowed, the deposits read again when it waited long, the hold, then <c>Running</c>.</summary>
    private async Task<bool> StartAsync(SettlementRunData run, AccountData? account, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await WhyNotStartingAsync(run, account, cancellationToken) is { } why)
            return await EndAsync(run, SettlementRunState.Cancelled, why, cancellationToken);
        if (now - run.CreatedAt > ReadAgainAfter && !_readAgain.ContainsKey(run.Id))
        {
            try
            {
                await planner.ReadAsync(account!, run.Asset, run.CreatedAt - ReadAgainAfter, now, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "Run {RunId}: the deposits of {Asset} could not be read again before the first request", run.Id, run.Asset);
                await SetReasonAsync(run, ReadFailedText, cancellationToken);
                return false;
            }
            _readAgain[run.Id] = true;
            if (await WhyNotStartingAsync(run, account, cancellationToken) is { } after)
                return await EndAsync(run, SettlementRunState.Cancelled, after, cancellationToken);
        }
        if (!await requests.TakeHoldAsync(run.Id, cancellationToken))
        {
            await SetReasonAsync(run, WaitsForHoldText, cancellationToken);
            return false;
        }
        _readAgain.TryRemove(run.Id, out _);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var started = await db.SettlementRuns
            .Where(r => r.Id == run.Id && r.State == SettlementRunState.Ready && r.LeaseOwner == requests.LeaseOwner)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.State, SettlementRunState.Running)
                .SetProperty(r => r.Reason, "")
                .SetProperty(r => r.UpdatedAt, now), cancellationToken);
        if (started == 1)
        {
            if (run.Kind == SettlementRunKind.Forward)
                logger.LogInformation("Run {RunId}: started, sending {Amount} {Asset} to the main account", run.Id, run.Amount, run.Asset);
            else
                logger.LogInformation("Run {RunId}: started, selling {Amount} {Asset} for {Target}", run.Id, run.Amount, run.Asset, run.TargetAsset);
        }
        return started == 1;
    }

    /// <summary>Why a <c>Ready</c> run is cancelled: settings, the account, a pause, a shortfall, the store.</summary>
    private async Task<string?> WhyNotStartingAsync(SettlementRunData run, AccountData? account, CancellationToken cancellationToken)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var settings = await SettlementSql.SettingsAsync(db, run.StoreId, share: false, cancellationToken);
            if (!settings.Enabled)
                return SettlementPlanner.SwitchedOffText;
            if (account is null)
                return "The exchange account of this run no longer exists.";
            if (run.Kind == SettlementRunKind.Forward)
            {
                if (await forwarding.WhyNotStartingAsync(run, account, settings, cancellationToken) is { } notForwarding)
                    return notForwarding;
            }
            else
            {
                if (SettlementPlanner.WhyNotConverting(account, settings) is { } notConverting)
                    return notConverting;
                if (SettlementSql.TargetOf(account, settings) != run.TargetAsset)
                    return "The asset this account sells for has changed.";
            }
            var storeScope = SettlementPauseData.StoreScope(run.StoreId);
            var accountScope = SettlementPauseData.AccountScope(run.AccountKey);
            if (await db.SettlementPauses.AnyAsync(p => p.LiftedAt == null && (p.Scope == storeScope || p.Scope == accountScope), cancellationToken))
                return SettlementPlanner.PausedText;
            if (await db.SettlementPools.AnyAsync(p => p.Id == run.PoolId && p.Shortfall > 0m, cancellationToken))
                return "The pool has a shortfall to make up first.";
        }
        if (await stores.FindAsync(run.StoreId, cancellationToken) is null)
            return SettlementPlanner.StoreGoneText;
        return null;
    }

    /// <summary>The second check of the price guard, just before the sale is sent.</summary>
    private Func<SettlementStepData, CancellationToken, Task<SendCheckResult>> PriceCheck(SettlementRunData run, AccountData account) =>
        async (_, cancellationToken) =>
        {
            SettlementSettings settings;
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
                settings = await SettlementSql.SettingsAsync(db, run.StoreId, share: false, cancellationToken);
            var bid = await prices.BidAsync(account.Exchange, run.Asset, run.TargetAsset!, cancellationToken);
            if (bid is not > 0m)
                return new SendCheckResult(NoPriceBeforeSaleText, null);
            if (run.PlannedPrice is > 0m and var planned && bid.Value < planned * (1m - settings.MaxPriceGapPercent / 100m))
                return new SendCheckResult(string.Format(PriceFellText, SettlementPlanner.Plain(planned), SettlementPlanner.Plain(bid.Value), SettlementPlanner.Plain(settings.MaxPriceGapPercent)), null);
            return new SendCheckResult(null, bid.Value);
        };

    /// <summary>What a run does after the outcome of its last step.</summary>
    /// <param name="movedByHand">A person said the funds of the last step, a failed transfer back, are back: it counts as done.</param>
    private async Task<bool> NextAsync(SettlementRunData run, AccountData? account, List<SettlementStepData> steps, SettlementStepData last,
        bool movedByHand, CancellationToken cancellationToken)
    {
        if (run.Kind == SettlementRunKind.Forward)
        {
            if (last.Kind != SettlementStepKind.Withdraw)
                throw new InvalidOperationException($"Run {run.Id} has a step of kind {last.Kind}, which a transfer does not make.");
            return last.State switch
            {
                SettlementStepState.Done => await EndAsync(run, SettlementRunState.Done, SentText(run, last), cancellationToken),
                SettlementStepState.Cancelled => await EndAsync(run, SettlementRunState.Cancelled, last.Error ?? "The withdrawal was not sent.", cancellationToken),
                _ => await EndAsync(run, SettlementRunState.Failed, last.Error ?? $"The withdrawal ended {last.State}.", cancellationToken)
            };
        }
        var wallet = steps.Any(s => s.Kind == SettlementStepKind.TransferToTrading);
        var sell = steps.LastOrDefault(s => s.Kind == SettlementStepKind.Sell);
        var sold = SoldBy(sell);
        var target = run.TargetAsset!;
        var seq = last.Seq + 1;
        switch (last.Kind)
        {
            case SettlementStepKind.TransferToTrading:
                if (last.State == SettlementStepState.Done)
                {
                    if (account is null)
                        return await AddBackAsync(run, run.Asset, run.Amount, seq, null, cancellationToken);
                    return await AddSellAsync(run, account, seq, wallet: true, cancellationToken);
                }
                return await EndAsync(run, last.State == SettlementStepState.Cancelled ? SettlementRunState.Cancelled : SettlementRunState.Failed,
                    last.Error ?? $"The transfer to the trading wallet ended {last.State}.", cancellationToken);

            case SettlementStepKind.Sell:
                if (sold > 0m)
                {
                    if (!wallet)
                        return await EndAsync(run, SettlementRunState.Done, SoldText(run, last), cancellationToken);
                    var proceeds = ProceedsOf(last, target);
                    if (proceeds > 0m)
                        return await AddBackAsync(run, target, proceeds, seq, null, cancellationToken);
                    var rest = RestOf(run, last);
                    return rest > 0m
                        ? await AddBackAsync(run, run.Asset, rest, seq, null, cancellationToken)
                        : await EndAsync(run, SettlementRunState.Done, SoldText(run, last), cancellationToken);
                }
                if (wallet)
                    return await AddBackAsync(run, run.Asset, run.Amount, seq, null, cancellationToken);
                return await EndAsync(run, last.State == SettlementStepState.Cancelled ? SettlementRunState.Cancelled : SettlementRunState.Failed,
                    last.Error ?? $"The sale ended {last.State}.", cancellationToken);

            case SettlementStepKind.TransferToFunding:
                switch (movedByHand ? SettlementStepState.Done : last.State)
                {
                    case SettlementStepState.Done:
                        if (last.Asset == target && sold > 0m)
                        {
                            var rest = RestOf(run, sell!);
                            if (rest > 0m)
                                return await AddBackAsync(run, run.Asset, rest, seq, null, cancellationToken);
                        }
                        if (sold > 0m)
                            return await EndAsync(run, SettlementRunState.Done, SoldText(run, sell!), cancellationToken);
                        return await EndAsync(run, sell is null || sell.State == SettlementStepState.Cancelled ? SettlementRunState.Cancelled : SettlementRunState.Failed,
                            sell?.Error ?? (sell is null ? string.Format(NoMarketText, run.Asset, target) : $"The sale ended {sell.State}."), cancellationToken);
                    case SettlementStepState.Cancelled:
                        return await NeedsPersonAsync(run, last.Error ?? "The transfer back to the funding wallet was not sent.", cancellationToken);
                    default:
                        var failures = steps.Count(s => s.Kind == SettlementStepKind.TransferToFunding && s.Asset == last.Asset &&
                                                        s.State is SettlementStepState.Failed or SettlementStepState.Refused or SettlementStepState.NotSent);
                        if (failures > TransferBackWaits.Length)
                            return await NeedsPersonAsync(run, string.Format(TransferBackFailedText, failures), cancellationToken);
                        return await AddBackAsync(run, last.Asset, last.Amount, seq, TransferBackWaits[failures - 1], cancellationToken);
                }

            default:
                throw new InvalidOperationException($"Run {run.Id} has a step of kind {last.Kind}, which a conversion does not make.");
        }
    }

    /// <summary>What a sale's proceeds are once a fee in the target asset is taken off.</summary>
    private static decimal ProceedsOf(SettlementStepData sell, string target) =>
        Math.Max((sell.Received ?? 0m) - (string.Equals(sell.FeeAsset, target, StringComparison.OrdinalIgnoreCase) ? sell.Fee ?? 0m : 0m), 0m);

    /// <summary>The unsold rest: the run's amount less what was sold and a fee taken in the sold asset.</summary>
    private static decimal RestOf(SettlementRunData run, SettlementStepData sell) =>
        Math.Max(run.Amount - SoldBy(sell) - (string.Equals(sell.FeeAsset, run.Asset, StringComparison.OrdinalIgnoreCase) ? sell.Fee ?? 0m : 0m), 0m);

    private static string SentText(SettlementRunData run, SettlementStepData withdrawal) =>
        $"Sent {SettlementPlanner.Plain(withdrawal.Amount)} {run.Asset} to the main account over {withdrawal.NetworkId}" +
        ((withdrawal.Fee ?? withdrawal.PlannedFee) is > 0m and var fee ? $", fee {SettlementPlanner.Plain(fee)} {run.Asset}." : ".");

    private static string SoldText(SettlementRunData run, SettlementStepData sell) =>
        $"Sold {SettlementPlanner.Plain(SoldBy(sell))} {run.Asset} for {SettlementPlanner.Plain(sell.Received ?? 0m)} {run.TargetAsset}" +
        (sell.Fee is > 0m and var fee ? $", fee {SettlementPlanner.Plain(fee)} {sell.FeeAsset}." : ".");

    private async Task<bool> AddSellAsync(SettlementRunData run, AccountData account, int seq, bool wallet, CancellationToken cancellationToken)
    {
        SpotMarket? market;
        try
        {
            market = await clients.GetClient(account).GetSpotMarketAsync(run.Asset, run.TargetAsset!, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Run {RunId}: the market {Asset}/{Target} could not be read. Tried again at the next pass.", run.Id, run.Asset, run.TargetAsset);
            return false;
        }
        if (market is not { Enabled: true })
        {
            var why = string.Format(NoMarketText, run.Asset, run.TargetAsset);
            return wallet
                ? await AddBackAsync(run, run.Asset, run.Amount, seq, null, cancellationToken)
                : await EndAsync(run, SettlementRunState.Cancelled, why, cancellationToken);
        }
        return await AddAsync(run, new SettlementStepData
        {
            Seq = seq, Kind = SettlementStepKind.Sell, Asset = run.Asset, Amount = run.Amount, Market = market.Symbol
        }, null, cancellationToken);
    }

    /// <summary>A transfer from the trading wallet back to the funding wallet.</summary>
    private Task<bool> AddBackAsync(SettlementRunData run, string asset, decimal amount, int seq, TimeSpan? after, CancellationToken cancellationToken) =>
        AddAsync(run, new SettlementStepData
        {
            Seq = seq, Kind = SettlementStepKind.TransferToFunding, Asset = asset, Amount = amount,
            FromWallet = WalletKind.Trading, ToWallet = WalletKind.Funding
        }, after, cancellationToken);

    private async Task<bool> AddAsync(SettlementRunData run, SettlementStepData draft, TimeSpan? after, CancellationToken cancellationToken)
    {
        var step = await requests.AddStepAsync(run.Id, draft, cancellationToken);
        if (step is null)
            return false;
        logger.LogInformation("Run {RunId}: step {Seq}, {Kind} of {Amount} {Asset}", run.Id, step.Seq, step.Kind, step.Amount, step.Asset);
        if (after is { } wait)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await db.SettlementSteps.Where(s => s.Id == step.Id && s.State == SettlementStepState.Planned)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.NextLookupAt, step.CreatedAt + wait), cancellationToken);
            return false;
        }
        return true;
    }

    /// <summary>The run waits for a person, with the reason; null leaves it as it is.</summary>
    private async Task<bool> NeedsPersonAsync(SettlementRunData run, string? why, CancellationToken cancellationToken)
    {
        if (why is null || (run.State == SettlementRunState.NeedsPerson && run.Reason == why))
            return false;
        await SetStateAsync(run, SettlementRunState.NeedsPerson, why, cancellationToken);
        logger.LogWarning("Run {RunId} needs a person: {Reason}", run.Id, why);
        return false;
    }

    private async Task<bool> SetStateAsync(SettlementRunData run, SettlementRunState state, string reason, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.NowAsync(cancellationToken);
        return await db.SettlementRuns
            .Where(r => r.Id == run.Id && r.LeaseOwner == requests.LeaseOwner && r.FinishedAt == null &&
                        (r.State == SettlementRunState.Running || r.State == SettlementRunState.NeedsPerson))
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.State, state)
                .SetProperty(r => r.Reason, reason)
                .SetProperty(r => r.UpdatedAt, now), cancellationToken) == 1;
    }

    private async Task SetReasonAsync(SettlementRunData run, string reason, CancellationToken cancellationToken)
    {
        if (run.Reason == reason)
            return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.SettlementRuns.Where(r => r.Id == run.Id && r.LeaseOwner == requests.LeaseOwner && r.FinishedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Reason, reason), cancellationToken);
    }

    /// <summary>
    /// Ends the run in one transaction: its state, what it still holds back into the pool,
    /// its hold, steps that were never sent, and when the pool is planned again.
    /// </summary>
    public async Task<bool> EndAsync(SettlementRunData run, SettlementRunState state, string reason, CancellationToken cancellationToken)
    {
        if (state is not (SettlementRunState.Done or SettlementRunState.Failed or SettlementRunState.Cancelled))
            throw new ArgumentOutOfRangeException(nameof(state), "A run ends Done, Failed or Cancelled.");
        SettlementSettings settings;
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
            settings = await SettlementSql.SettingsAsync(db, run.StoreId, share: false, CancellationToken.None);
        var ended = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            var locked = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockLeasedRun, run.Id, requests.LeaseOwner).ToListAsync(CancellationToken.None)).FirstOrDefault();
            if (locked is null || locked.FinishedAt is not null)
                return false;
            var now = await db.NowAsync(CancellationToken.None);
            var pool = (await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, locked.PoolId).AsNoTracking().ToListAsync(CancellationToken.None)).Single();
            var returned = Math.Min(locked.ReservedAmount, pool.Reserved);
            if (returned > 0m)
                await db.Database.ExecuteSqlRawAsync(SettlementSql.ReturnReserved, [locked.PoolId, returned], CancellationToken.None);
            locked.ReservedAmount = 0m;
            await AccountLimits.ReleaseHoldAsync(db, locked.HoldKey, AccountLimits.RunHolder(locked.Id), CancellationToken.None);
            await db.SettlementSteps.Where(s => s.RunId == locked.Id && s.State == SettlementStepState.Planned)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(s => s.State, SettlementStepState.Cancelled)
                    .SetProperty(s => s.Error, RunEndedText)
                    .SetProperty(s => s.NextLookupAt, (DateTimeOffset?)null)
                    .SetProperty(s => s.UpdatedAt, now), CancellationToken.None);
            locked.State = state;
            locked.Reason = reason;
            locked.FinishedAt = now;
            locked.UpdatedAt = now;
            locked.LeaseOwner = null;
            locked.LeaseUntil = null;
            await db.SaveChangesAsync(CancellationToken.None);
            if (locked.Kind == SettlementRunKind.Forward && state != SettlementRunState.Done)
                await SettlementForwarding.ClearProofAsync(db, locked, CancellationToken.None);

            var after = await db.SettlementPools.AsNoTracking().Where(p => p.Id == locked.PoolId).Select(p => new { p.Available, p.FailedRuns }).SingleAsync(CancellationToken.None);
            var failed = state switch
            {
                SettlementRunState.Done => 0,
                SettlementRunState.Failed => after.FailedRuns + 1,
                _ => after.FailedRuns
            };
            var planAfter = SettlementSchedule.AfterRun(settings, state, failed, after.Available, now);
            var what = locked.Kind == SettlementRunKind.Forward ? "transfer" : "sale";
            var note = state switch
            {
                SettlementRunState.Done => $"The last {what} ended: {reason}",
                SettlementRunState.Failed when failed >= FailedRunsToStop =>
                    $"{failed} {what}s in a row failed. The pool waits until a person looks. The last: {reason}",
                _ => $"The last {what} ended {state.ToString().ToLowerInvariant()}: {reason}"
            };
            await db.SettlementPools.Where(p => p.Id == locked.PoolId).ExecuteUpdateAsync(set => set
                .SetProperty(p => p.FailedRuns, failed)
                .SetProperty(p => p.PlanAfter, planAfter)
                .SetProperty(p => p.PlanNote, note), CancellationToken.None);
            return true;
        }, CancellationToken.None);
        if (ended)
            logger.Log(state == SettlementRunState.Failed ? LogLevel.Warning : LogLevel.Information,
                "Run {RunId} ended {State}: {Reason}", run.Id, state, reason);
        return false;
    }
}
