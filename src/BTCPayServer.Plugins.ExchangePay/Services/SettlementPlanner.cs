using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Rates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>How long a pool that got no run waits, by the kind of reason.</summary>
public enum PlanWait
{
    /// <summary>Nothing is planned until something changes: settings, a pause, an open run.</summary>
    Stops,
    /// <summary>The reason passes with time: no price, a price gap, the daily limit, a read that failed.</summary>
    Passes,
    /// <summary>The pool needs more money or a person: below a minimum, no market.</summary>
    NeedsMore
}

/// <summary>What planning one pool did.</summary>
/// <param name="RunId">The run that was made, or null.</param>
/// <param name="Note">Why no run was made, as the pool view shows it; null when a run was made.</param>
public sealed record PlanOutcome(string? RunId, string? Note);

/// <summary>When a pool is due again.</summary>
public static class SettlementSchedule
{
    public static readonly TimeSpan PassingWait = TimeSpan.FromMinutes(15);

    /// <summary>After planning made no run.</summary>
    public static DateTimeOffset? AfterNoRun(SettlementSettings settings, PlanWait wait, DateTimeOffset now) => (wait, settings.Trigger) switch
    {
        (PlanWait.Stops, _) => null,
        (_, SettlementTrigger.Manual) => null,
        (_, SettlementTrigger.Interval) => now + Interval(settings),
        (PlanWait.Passes, _) => now + PassingWait,
        _ => null
    };

    /// <summary>After a run of the pool ended. <paramref name="failedRuns"/> counts this run when it failed.</summary>
    public static DateTimeOffset? AfterRun(SettlementSettings settings, SettlementRunState end, int failedRuns, decimal availableLeft, DateTimeOffset now)
    {
        switch (end)
        {
            case SettlementRunState.Done:
                return availableLeft > 0m ? now : null;
            case SettlementRunState.Cancelled:
                return AfterNoRun(settings, PlanWait.Passes, now);
            case SettlementRunState.Failed:
                if (failedRuns >= SettlementRuns.FailedRunsToStop || settings.Trigger == SettlementTrigger.Manual)
                    return null;
                var wait = failedRuns <= 1 ? PassingWait : 2 * PassingWait;
                if (settings.Trigger == SettlementTrigger.Interval && Interval(settings) > wait)
                    wait = Interval(settings);
                return now + wait;
            default:
                return null;
        }
    }

    /// <summary>When a pool that got something available and has no time set is due.</summary>
    public static DateTimeOffset? WhenAvailable(SettlementSettings settings, DateTimeOffset now) => settings.Trigger switch
    {
        SettlementTrigger.OnCredit => now,
        SettlementTrigger.Interval => now + Interval(settings),
        _ => null
    };

    private static TimeSpan Interval(SettlementSettings settings) => TimeSpan.FromMinutes(settings.IntervalMinutes);
}

/// <summary>
/// Plans one pool: decides whether it is sold, reads the account's
/// deposits once more, finds the market, the price and the amount, and inserts the run together with its
/// reservation. A pool that is not sold is sent to the main account where the store says so, and kept on
/// the account otherwise.
/// </summary>
public sealed class SettlementPlanner(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    ISettlementPrices prices,
    IAccountHistoryReader history,
    IStoreGateway stores,
    SettlementForwarding forwarding,
    ILogger<SettlementPlanner> logger)
{
    public const string SwitchedOffText = "Settlement is switched off for this store.";
    public const string StoreGoneText = "BTCPay no longer has this store.";
    public const string PausedText = "Settlement is paused for this store or this exchange account.";
    public const string ShortfallText = "The pool owes {0} {1} from deposits that no longer count. The next payments of {1} pay it first.";
    public const string AccountGoneText = "The exchange account of this pool is no longer in this store.";
    public const string KeptText = "Kept on the account.";
    public const string NoMarketText = "No market for {0}/{1} on this account.";
    public const string NoMarketUsdtText =
        " Some exchanges do not trade USDT for customers in the EEA; if that is the cause, the account can be given another asset to sell for, for example USDC.";
    public const string NoPriceText = "No price for {0}/{1} on this exchange.";
    public const string PriceFarText = "The price on this exchange is far below the other exchanges.";
    public const string DailyLimitText = "The largest sum of sales a day is reached.";
    /// <summary>The limit an exchange or an account has of its own, beside the store's: where it is set.</summary>
    public const string OwnDailyLimitText = "The largest total of this account's own sales in 24 hours, set in {0}, is reached.";
    /// <summary>The exchange's own minimum for the market: its name, then the minimum.</summary>
    public const string BelowMinimumText = "The pool holds less than the smallest sale {0} takes on this market ({1}). It is sold once more has come in.";
    /// <summary>The "Smallest sale" of the store, an exchange or an account: the value, then where it is set.</summary>
    public const string BelowOwnMinimumText = "The pool holds less than the \"Smallest sale\" set in {1} ({0}). It is sold once more has come in.";
    public const string ReadFailedText = "The account's deposits could not be read: {0}";
    public const string MarketFailedText = "The market could not be read: {0}";

    /// <summary>How long one read of an account's deposits serves the other pools of the account.</summary>
    public static readonly TimeSpan ReadServes = TimeSpan.FromMinutes(1);

    private const string Schema = ExchangePayConstants.DatabaseSchema;
    /// <summary>The lock a new run of a store is entered under: a sale and a forward of one store are entered one after the other.</summary>
    internal static string PlanLock(string storeId) => "plan|" + storeId;

    /// <summary>
    /// The value of the conversions of a store into one asset in the last 24 hours, but for runs that
    /// ended without a sale request leaving the server.
    /// </summary>
    private const string SoldToday =
        $"SELECT COALESCE(SUM(r.\"PlannedValue\"), 0) AS \"Value\" FROM \"{Schema}\".\"SettlementRuns\" r " +
        "WHERE r.\"StoreId\" = {0} AND r.\"Kind\" = 'Convert' AND r.\"TargetAsset\" = {1} AND r.\"CreatedAt\" > now() - interval '24 hours' " +
        $"AND (r.\"FinishedAt\" IS NULL OR EXISTS (SELECT 1 FROM \"{Schema}\".\"SettlementSteps\" s " +
        "WHERE s.\"RunId\" = r.\"Id\" AND s.\"Kind\" = 'Sell' AND s.\"State\" NOT IN ('Planned', 'Cancelled')))";

    /// <summary>The same for one exchange account of the store, for the limit an exchange or an account has of its own.</summary>
    private const string SoldTodayByAccount =
        $"SELECT COALESCE(SUM(r.\"PlannedValue\"), 0) AS \"Value\" FROM \"{Schema}\".\"SettlementRuns\" r " +
        "WHERE r.\"StoreId\" = {0} AND r.\"Kind\" = 'Convert' AND r.\"TargetAsset\" = {1} AND r.\"AccountKey\" = {2} AND r.\"CreatedAt\" > now() - interval '24 hours' " +
        $"AND (r.\"FinishedAt\" IS NULL OR EXISTS (SELECT 1 FROM \"{Schema}\".\"SettlementSteps\" s " +
        "WHERE s.\"RunId\" = r.\"Id\" AND s.\"Kind\" = 'Sell' AND s.\"State\" NOT IN ('Planned', 'Cancelled')))";

    private readonly RecentReads<(string AccountKey, string Asset), (DateTimeOffset At, DateTimeOffset From)> _reads = new(read => read.At);

    /// <summary>Who switched conversion off: the store, or a value an exchange or an account has of its own.</summary>
    public static string ConversionOffText(SettingLayer by) => by switch
    {
        SettingLayer.Account => "Conversion is switched off for this account, in its own settings.",
        SettingLayer.Exchange => "Conversion is switched off for this exchange, in its own settings.",
        _ => "Conversion is switched off for this store."
    };

    /// <summary>Why an account does not sell its pools, or null when it does.</summary>
    /// <param name="settings">The settings as they hold for the account.</param>
    public static string? WhyNotConverting(AccountData account, SettlementSettings settings)
    {
        if (!settings.Convert)
            return ConversionOffText(settings.SourceOf(SettingCatalog.Convert));
        if (!account.Enabled)
            return "The exchange account is switched off.";
        if (!account.MayTrade)
            return "The exchange account may not sell.";
        if (AccountCapabilities.Parse(account.Capabilities) is not { SupportsTrading: true })
            return "The plugin can't sell on this exchange account.";
        if (account.AuthFailedAt is not null || account.MoneyKeyRefusedAt is not null)
            return "The exchange refused this account's key. Test the key first.";
        if (!AccountService.CheckStoredKey(account).Ok)
            return "The key of this account does not pass the check for selling. Test the key first.";
        return null;
    }

    /// <summary>Plans the pool when it is due and nothing stands in the way, and records why not otherwise.</summary>
    public async Task<PlanOutcome> PlanAsync(string poolId, CancellationToken cancellationToken = default)
    {
        SettlementPoolData? pool;
        ExchangePayStoreSettings store;
        SettlementSettings settings;
        AccountData? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            pool = await db.SettlementPools.AsNoTracking().FirstOrDefaultAsync(p => p.Id == poolId, cancellationToken);
            if (pool is null)
                return new PlanOutcome(null, "The pool does not exist.");
            store = await SettlementSql.StoreSettingsAsync(db, pool.StoreId, share: false, cancellationToken);
            // Until the account is known, the store's own values: what is asked of them here holds for the whole store.
            settings = store.Settlement;
            if (pool.Available <= 0m)
                return await NoRunAsync(pool, settings, PlanWait.Stops, pool.PlanNote ?? "", cancellationToken);
            if (!settings.Enabled)
                return await NoRunAsync(pool, settings, PlanWait.Stops, SwitchedOffText, cancellationToken);
            if (await db.SettlementRuns.AnyAsync(r => r.PoolId == pool.Id && r.FinishedAt == null, cancellationToken))
                return await NoRunAsync(pool, settings, PlanWait.Stops, pool.PlanNote ?? "", cancellationToken);
            if (pool.Shortfall > 0m)
                return await NoRunAsync(pool, settings, PlanWait.Stops, string.Format(ShortfallText, Digits.Plain(pool.Shortfall), pool.Asset), cancellationToken);
            var storeScope = SettlementPauseData.StoreScope(pool.StoreId);
            var accountScope = SettlementPauseData.AccountScope(pool.AccountKey);
            if (await db.SettlementPauses.AnyAsync(p => p.LiftedAt == null && (p.Scope == storeScope || p.Scope == accountScope), cancellationToken))
                return await NoRunAsync(pool, settings, PlanWait.Stops, PausedText, cancellationToken);
            account = await db.Accounts.AsNoTracking()
                .Where(a => a.StoreId == pool.StoreId && a.AccountKey == pool.AccountKey && a.Role == AccountRole.Receive)
                .OrderBy(a => a.Priority).FirstOrDefaultAsync(cancellationToken);
        }
        if (await stores.FindAsync(pool.StoreId, cancellationToken) is null)
            return await NoRunAsync(pool, settings, PlanWait.Stops, StoreGoneText, cancellationToken);
        if (account is null)
            return await NoRunAsync(pool, settings, PlanWait.Stops, AccountGoneText, cancellationToken);

        // From here on, what holds for this account: the store's values, its exchange's or its own.
        settings = SettlementSql.For(store, account);

        // The choice: a pool is sold, sent to the main account, or kept.
        var target = SettlementSql.TargetOf(account, settings);
        var notForwarding = SettlementForwarding.WhyNotForwarding(account, settings);
        string? notConverting = pool.Asset == target ? null : WhyNotConverting(account, settings);
        if (pool.Asset == target || !settings.Convert || (notConverting is not null && settings.ForwardUnconverted))
        {
            if (notForwarding is not null)
            {
                // A store that never asked for transfers needs no reason for a pool that stays where it is.
                // Where an exchange's or an account's own value is what keeps it, the note says so, because
                // the store's settings page would show transfers switched on.
                var forwardingAsked = settings.Forward || settings.SourceOf(SettingCatalog.Forward) != SettingLayer.Store;
                var why = pool.Asset == target ? (forwardingAsked ? notForwarding : null) : notConverting ?? notForwarding;
                return await NoRunAsync(pool, settings, PlanWait.Stops, why is null ? KeptText : $"{KeptText} {why}", cancellationToken);
            }
            return await ForwardAsync(pool, account, settings, cancellationToken);
        }
        if (notConverting is not null)
            return await NoRunAsync(pool, settings, PlanWait.Stops, $"{KeptText} {notConverting}", cancellationToken);

        // The deposits are read once more, so a deposit that failed after it was counted is
        // reversed before anything is reserved.
        if (await ReadBeforePlanningAsync(pool, account, settings, cancellationToken) is { } failed)
            return failed;

        // The market and the price.
        SpotMarket? market;
        try
        {
            market = await clients.GetClient(account).GetSpotMarketAsync(pool.Asset, target, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Pool {PoolId}: the market {Asset}/{Target} could not be read", pool.Id, pool.Asset, target);
            return await NoRunAsync(pool, settings, PlanWait.Passes, string.Format(MarketFailedText, ErrorText.Describe(e)), cancellationToken);
        }
        if (market is not { Enabled: true })
        {
            // An asset that cannot be sold goes to the main account as it is, where the store says so.
            if (settings.ForwardUnconverted && notForwarding is null)
                return await ForwardAsync(pool, account, settings, cancellationToken, depositsRead: true);
            var note = string.Format(NoMarketText, pool.Asset, target) + (target == "USDT" ? NoMarketUsdtText : "");
            return await NoRunAsync(pool, settings, PlanWait.NeedsMore, note, cancellationToken);
        }
        var bid = await prices.BidAsync(account.Exchange, pool.Asset, target, cancellationToken);
        if (bid is not > 0m)
            return await NoRunAsync(pool, settings, PlanWait.Passes, string.Format(NoPriceText, pool.Asset, target), cancellationToken);

        // The first check of the price: against the other exchanges.
        var others = await prices.OtherBidsAsync(account.Exchange, pool.Asset, target, cancellationToken);
        if (others.Count >= 2)
        {
            var median = TickerMedian.Median(others.Append(bid.Value));
            if (bid.Value < median * (1m - settings.MaxPriceGapPercent / 100m))
            {
                logger.LogWarning("Pool {PoolId}: the bid of {Exchange} for {Asset}/{Target}, {Bid}, is more than {Gap} percent below the median {Median} of {Count} exchanges. No sale.",
                    pool.Id, account.Exchange, pool.Asset, target, bid, settings.MaxPriceGapPercent, median, others.Count + 1);
                return await NoRunAsync(pool, settings, PlanWait.Passes, PriceFarText, cancellationToken);
            }
        }

        // The amount, the limits and the insert, in one transaction under the store's planning lock.
        var planned = await InsertAsync(pool, account, target, market, bid.Value, cancellationToken);
        if (planned.RunId is null && planned.Wait is { } wait)
            return await NoRunAsync(pool, settings, wait, planned.Note!, cancellationToken);
        return new PlanOutcome(planned.RunId, planned.Note);
    }

    /// <summary>A transfer of the pool to the main account, once the deposits were read again.</summary>
    private async Task<PlanOutcome> ForwardAsync(SettlementPoolData pool, AccountData account, SettlementSettings settings, CancellationToken cancellationToken,
        bool depositsRead = false)
    {
        if (!depositsRead && await ReadBeforePlanningAsync(pool, account, settings, cancellationToken) is { } failed)
            return failed;
        var planned = await forwarding.PlanAsync(pool, account, settings, cancellationToken);
        if (planned.RunId is null && planned.Wait is { } wait)
            return await NoRunAsync(pool, settings, wait, planned.Note ?? "", cancellationToken);
        return new PlanOutcome(planned.RunId, planned.Note);
    }

    /// <summary>Reads the account's deposits before a run is planned; the outcome to return when the read failed, otherwise null.</summary>
    private async Task<PlanOutcome?> ReadBeforePlanningAsync(SettlementPoolData pool, AccountData account, SettlementSettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            await ReadDepositsAsync(pool, account, cancellationToken);
            return null;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Pool {PoolId}: the deposits of {Asset} could not be read before planning", pool.Id, pool.Asset);
            return await NoRunAsync(pool, settings, PlanWait.Passes, string.Format(ReadFailedText, ErrorText.Describe(e)), cancellationToken);
        }
    }

    private sealed record Inserted(string? RunId, string? Note, PlanWait? Wait);

    private async Task<Inserted> InsertAsync(SettlementPoolData pool, AccountData account, string target, SpotMarket market, decimal bid,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SettlementSql.TransactAsync(dbFactory, async db =>
            {
                await NamedLocks.TakeAsync(db, PlanLock(pool.StoreId), cancellationToken);
                var store = await SettlementSql.StoreSettingsAsync(db, pool.StoreId, share: true, cancellationToken);
                var held = (await db.Accounts.FromSqlRaw(SettlementSql.ShareAccount, account.Id).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
                if (!store.Settlement.Enabled)
                    return new Inserted(null, SwitchedOffText, PlanWait.Stops);
                if (held is null)
                    return new Inserted(null, AccountGoneText, PlanWait.Stops);
                // The stored settings as they hold for the account as it is stored now.
                var settings = SettlementSql.For(store, held);
                if (WhyNotConverting(held, settings) is { } notConverting)
                    return new Inserted(null, $"{KeptText} {notConverting}", PlanWait.Stops);
                if (SettlementSql.TargetOf(held, settings) != target)
                    return new Inserted(null, null, null);
                var storeScope = SettlementPauseData.StoreScope(pool.StoreId);
                var accountScope = SettlementPauseData.AccountScope(pool.AccountKey);
                if (await db.SettlementPauses.AnyAsync(p => p.LiftedAt == null && (p.Scope == storeScope || p.Scope == accountScope), cancellationToken))
                    return new Inserted(null, PausedText, PlanWait.Stops);

                var current = (await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, pool.Id).AsNoTracking().ToListAsync(cancellationToken)).Single();
                if (current.Shortfall > 0m)
                    return new Inserted(null, string.Format(ShortfallText, Digits.Plain(current.Shortfall), current.Asset), PlanWait.Stops);
                if (current.Available <= 0m)
                    return new Inserted(null, "", PlanWait.Stops);

                var soldToday = (await db.Database.SqlQueryRaw<decimal>(SoldToday, pool.StoreId, target).ToListAsync(cancellationToken)).Single();
                var dayLeft = Math.Max(settings.MaxSaleValuePerDay - soldToday, 0m);
                // An exchange or an account can have a day's limit of its own. It never lifts the store's:
                // the smaller of the two is what is left.
                var ownLimit = false;
                if (settings.OwnMaxSaleValuePerDay is { } ownPerDay)
                {
                    var ownSold = (await db.Database.SqlQueryRaw<decimal>(SoldTodayByAccount, pool.StoreId, target, pool.AccountKey).ToListAsync(cancellationToken)).Single();
                    var ownLeft = Math.Max(ownPerDay - ownSold, 0m);
                    if (ownLeft < dayLeft)
                    {
                        dayLeft = ownLeft;
                        ownLimit = true;
                    }
                }
                var limits = new List<decimal> { current.Available, settings.MaxSaleValue / bid, dayLeft / bid };
                if (market.MaxAmount is > 0m and var maxAmount)
                    limits.Add(maxAmount);
                if (market.MaxValue is > 0m and var maxValue)
                    limits.Add(maxValue / bid);
                var amount = market.CutToStep(limits.Min());
                var value = amount * bid;
                var smallest = Math.Max(settings.MinSaleValue, market.MinValue ?? 0m);
                if (amount <= 0m || amount < (market.MinAmount ?? 0m) || value < smallest)
                {
                    // The daily limit passes with time; the rest needs more money.
                    var byDay = dayLeft / bid < current.Available && market.CutToStep(Math.Min(current.Available, settings.MaxSaleValue / bid)) is var free &&
                                free > 0m && free >= (market.MinAmount ?? 0m) && free * bid >= smallest;
                    if (byDay)
                        return new Inserted(null, ownLimit
                            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, OwnDailyLimitText,
                                SettingCatalog.WhereSet(settings.SourceOf(SettingCatalog.OwnSaleValuePerDay)))
                            : DailyLimitText, PlanWait.Passes);
                    // The note says whose minimum it is and where it can be lowered: the store's in Settings, one an
                    // exchange or an account has in its own settings; the market's own can't.
                    var exchangeName = PayoutPlanner.ExchangeName(held.Exchange);
                    string note;
                    if (market.MinAmount is > 0m and var minAmount && minAmount * bid >= smallest)
                        note = string.Format(System.Globalization.CultureInfo.InvariantCulture, BelowMinimumText, exchangeName, $"{Digits.Plain(minAmount)} {pool.Asset}");
                    else if (settings.MinSaleValue > (market.MinValue ?? 0m))
                        note = string.Format(System.Globalization.CultureInfo.InvariantCulture, BelowOwnMinimumText, $"{Digits.Plain(smallest)} {target}",
                            SettingCatalog.WhereSet(settings.SourceOf(SettingCatalog.MinSaleValue)));
                    else
                        note = string.Format(System.Globalization.CultureInfo.InvariantCulture, BelowMinimumText, exchangeName, $"{Digits.Plain(smallest)} {target}");
                    return new Inserted(null, note, PlanWait.NeedsMore);
                }

                if (await db.Database.ExecuteSqlRawAsync(SettlementSql.Reserve, [pool.Id, amount], cancellationToken) != 1)
                    return new Inserted(null, null, null);
                var now = await db.NowAsync(cancellationToken);
                var run = new SettlementRunData
                {
                    Id = AccountService.NewId(),
                    StoreId = pool.StoreId,
                    AccountId = held.Id,
                    AccountKey = pool.AccountKey,
                    HoldKey = AccountService.HoldKey(held),
                    Kind = SettlementRunKind.Convert,
                    Asset = pool.Asset,
                    TargetAsset = target,
                    PoolId = pool.Id,
                    Amount = amount,
                    ReservedAmount = amount,
                    State = SettlementRunState.Ready,
                    Reason = "",
                    PlannedPrice = bid,
                    PlannedValue = value,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.SettlementRuns.Add(run);
                await db.SaveChangesAsync(cancellationToken);
                await db.SettlementPools.Where(p => p.Id == pool.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(p => p.PlanAfter, (DateTimeOffset?)null)
                    .SetProperty(p => p.PlanNote, $"Sale of {Digits.Plain(amount)} {pool.Asset} planned at {Digits.Plain(bid)} {target}."), cancellationToken);
                logger.LogInformation("Store {StoreId}: run {RunId} sells {Amount} {Asset} for {Target} on account {AccountKey}, planned at {Price} ({Value} {Target})",
                    pool.StoreId, run.Id, amount, pool.Asset, target, pool.AccountKey, bid, value, target);
                return new Inserted(run.Id, null, null);
            }, cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another process planned the pool at the same moment; its run stands, and this reservation was rolled back.
            return new Inserted(null, null, null);
        }
    }

    /// <summary>Reads the deposits of the pool's asset since the oldest one counted after the pool's last finished run.</summary>
    private async Task ReadDepositsAsync(SettlementPoolData pool, AccountData account, CancellationToken cancellationToken)
    {
        DateTimeOffset now;
        DateTimeOffset? from;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            now = await db.NowAsync(cancellationToken);
            var lastRun = await db.SettlementRuns.Where(r => r.PoolId == pool.Id && r.FinishedAt != null)
                .MaxAsync(r => r.FinishedAt, cancellationToken);
            var since = lastRun ?? DateTimeOffset.MinValue;
            from = await (
                from e in db.SettlementEntries
                join d in db.Deposits on e.DepositRowId equals d.Id
                where e.PoolId == pool.Id && e.Kind == SettlementEntryKind.DepositCredit && e.CreatedAt > since
                select (DateTimeOffset?)d.Timestamp).MinAsync(cancellationToken);
        }
        if (from is null)
            return;
        var start = from.Value < now - DepositFollowPolicy.FollowReach ? now - DepositFollowPolicy.FollowReach : from.Value;
        var key = (pool.AccountKey, pool.Asset);
        if (_reads.TryGet(key, out var last) && now - last.At < ReadServes && last.From <= start)
            return;
        await ReadAsync(account, pool.Asset, start, now, cancellationToken);
        _reads.Note(key, (now, start), now);
    }

    /// <summary>One read of an account's deposits of one asset, processed the way the watcher does it.</summary>
    internal async Task ReadAsync(AccountData account, string asset, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        await history.ReadAsync(new HistoryRead(account.AccountKey, from - TimeSpan.FromMinutes(1), to, [asset]), cancellationToken);

    /// <summary>Records why no run was made and when the pool is due again.</summary>
    private async Task<PlanOutcome> NoRunAsync(SettlementPoolData pool, SettlementSettings settings, PlanWait wait, string note,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var now = await db.NowAsync(CancellationToken.None);
        var after = SettlementSchedule.AfterNoRun(settings, wait, now);
        await db.SettlementPools.Where(p => p.Id == pool.Id).ExecuteUpdateAsync(set => set
            .SetProperty(p => p.PlanAfter, after)
            .SetProperty(p => p.PlanNote, note), CancellationToken.None);
        if (note.Length > 0 && note != pool.PlanNote)
            logger.LogInformation("Pool {PoolId} ({Asset} of store {StoreId}) is not settled now: {Note}", pool.Id, pool.Asset, pool.StoreId, note);
        return new PlanOutcome(null, note);
    }
}
