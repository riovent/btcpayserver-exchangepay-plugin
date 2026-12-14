using System.Data;
using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What the balance check found for one asset of an exchange account.</summary>
/// <param name="Balance">What the exchange shows.</param>
/// <param name="Claimed">What the ledger has in it there.</param>
public sealed record AssetFigures(string Asset, decimal Balance, decimal Claimed)
{
    public bool Lower => Balance < Claimed;
}

/// <summary>What the balance check of one exchange account came to.</summary>
/// <param name="Error">Why the balance could not be read, or the check not made; null when it was made.</param>
public sealed record AccountCheck(string AccountKey, string? Error, IReadOnlyList<AssetFigures> Assets)
{
    /// <summary>The balance was read, and no asset is lower than the ledger claims.</summary>
    public bool Passed => Error is null && Assets.All(a => !a.Lower);
}

/// <summary>A pool whose books do not add up.</summary>
public sealed record BooksMismatch(string PoolId, string StoreId, string AccountKey, string Asset, decimal Available, decimal Reserved,
    decimal Shortfall, decimal Entries, decimal Held);

/// <summary>
/// The hourly check of settlement and the balance check that lifting a pause runs
/// again. The checks only object: they pause, log and free holds; they never add to a pool
/// or send a request.
/// </summary>
public sealed class SettlementChecks(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    TimeProvider time,
    ILogger<SettlementChecks> logger)
{
    /// <summary>The key of the row in PluginState that holds when the last hourly pass began.</summary>
    public const string HourlyKey = "SettlementHourlyCheckAt";
    /// <summary>A process makes a pass only when no process began one in this time.</summary>
    public static readonly TimeSpan HourlyGap = TimeSpan.FromMinutes(50);

    public const string KeyRefusedText = "The exchange refused this account's key. Test the key first.";
    public const string NoAccountText = "No exchange account of this store uses this key any more.";
    public const string RateLimitedText = "The exchange asked for fewer requests. Try again after {0:u}.";
    public const string ReadFailedText = "The balance could not be read: {0}";
    public const string SentMeanwhileText = "A request left this account while its balance was read. Try again.";

    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string HourlyLock = "SELECT pg_try_advisory_xact_lock(hashtext('exchangepay-hourly')) AS \"Value\"";
    private const string WriteHourly =
        $"INSERT INTO \"{Schema}\".\"PluginState\" (\"Key\", \"Value\") VALUES ({{0}}, {{1}}) " +
        "ON CONFLICT (\"Key\") DO UPDATE SET \"Value\" = EXCLUDED.\"Value\"";

    /// <summary>
    /// One statement, so that every figure is read from the same moment: the pools whose figures differ
    /// from the sum of their entries, or whose reservation differs from what their open runs and open
    /// payout withdrawals hold.
    /// </summary>
    private const string Books =
        "SELECT p.\"Id\" AS \"PoolId\", p.\"StoreId\", p.\"AccountKey\", p.\"Asset\", p.\"Available\", p.\"Reserved\", p.\"Shortfall\", " +
        "x.\"Entries\", x.\"Held\" FROM \"" + Schema + "\".\"SettlementPools\" p CROSS JOIN LATERAL (SELECT " +
        "COALESCE((SELECT sum(e.\"Amount\") FROM \"" + Schema + "\".\"SettlementEntries\" e WHERE e.\"PoolId\" = p.\"Id\"), 0) AS \"Entries\", " +
        "COALESCE((SELECT sum(r.\"ReservedAmount\") FROM \"" + Schema + "\".\"SettlementRuns\" r WHERE r.\"PoolId\" = p.\"Id\" AND r.\"FinishedAt\" IS NULL), 0) + " +
        "COALESCE((SELECT sum(w.\"PoolAmount\") FROM \"" + Schema + "\".\"PayoutWithdrawals\" w WHERE w.\"PoolId\" = p.\"Id\" AND w.\"FinishedAt\" IS NULL), 0) AS \"Held\") x " +
        "WHERE p.\"Available\" + p.\"Reserved\" - p.\"Shortfall\" <> x.\"Entries\" OR p.\"Reserved\" <> x.\"Held\" ORDER BY p.\"Id\"";

    /// <summary>Holds whose holder has ended, or is not there at all.</summary>
    private const string StaleHolds =
        "SELECT l.\"HoldKey\" AS \"Key\", l.\"HeldBy\" AS \"Holder\" FROM \"" + Schema + "\".\"ExchangeAccountLimits\" l WHERE " +
        "(l.\"HeldBy\" LIKE 'run:%' AND NOT EXISTS (SELECT 1 FROM \"" + Schema + "\".\"SettlementRuns\" r " +
        "WHERE 'run:' || r.\"Id\" = l.\"HeldBy\" AND r.\"FinishedAt\" IS NULL)) OR " +
        "(l.\"HeldBy\" LIKE 'payout:%' AND NOT EXISTS (SELECT 1 FROM \"" + Schema + "\".\"PayoutWithdrawals\" w " +
        "WHERE 'payout:' || w.\"Id\" = l.\"HeldBy\" AND w.\"FinishedAt\" IS NULL))";

    private sealed class HoldRow
    {
        public string Key { get; set; } = null!;
        public string Holder { get; set; } = null!;
    }

    /// <summary>
    /// The hourly pass, in one process: the first to take the advisory lock <c>exchangepay-hourly</c> while
    /// no pass began in the last <see cref="HourlyGap"/>. False when another process has it, or had it.
    /// Each check runs by itself: one that fails does not stop the others.
    /// </summary>
    public async Task<bool> RunHourlyAsync(CancellationToken cancellationToken = default)
    {
        var mine = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            if (!await db.Database.SqlQueryRaw<bool>(HourlyLock).SingleAsync(cancellationToken))
                return false;
            var now = await db.NowAsync(cancellationToken);
            var last = await db.PluginState.AsNoTracking().Where(s => s.Key == HourlyKey).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
            if (DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) && now - at < HourlyGap)
                return false;
            await db.Database.ExecuteSqlRawAsync(WriteHourly, [HourlyKey, now.ToString("O", CultureInfo.InvariantCulture)], cancellationToken);
            return true;
        }, cancellationToken);
        if (!mine)
            return false;

        await SafelyAsync("books", () => CheckBooksAsync(cancellationToken), cancellationToken);
        await SafelyAsync("balances", () => CheckBalancesAsync(cancellationToken), cancellationToken);
        await SafelyAsync("holds", () => FreeStaleHoldsAsync(cancellationToken), cancellationToken);
        return true;
    }

    private async Task SafelyAsync(string what, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work();
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(e, "The hourly settlement check of the {What} failed; it is made again in an hour", what);
        }
    }

    /// <summary>Check 1: a pool whose books do not add up pauses its store with <c>LedgerMismatch</c>.</summary>
    public async Task<IReadOnlyList<BooksMismatch>> CheckBooksAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var wrong = await db.Database.SqlQueryRaw<BooksMismatch>(Books).ToListAsync(cancellationToken);
        foreach (var pool in wrong)
        {
            logger.LogError("The books of pool {PoolId} ({Asset} of store {StoreId}) do not add up: available {Available}, reserved {Reserved}, " +
                            "shortfall {Shortfall}, entries {Entries}, held by open runs and payouts {Held}. The store is paused.",
                pool.PoolId, pool.Asset, pool.StoreId, pool.Available, pool.Reserved, pool.Shortfall, pool.Entries, pool.Held);
            await db.Database.ExecuteSqlRawAsync(SettlementSql.AddPause,
            [
                AccountService.NewId(), SettlementPauseData.StoreScope(pool.StoreId), nameof(SettlementPauseReason.LedgerMismatch),
                JsonConvert.SerializeObject(new
                {
                    poolId = pool.PoolId, asset = pool.Asset, accountKey = pool.AccountKey, available = pool.Available, reserved = pool.Reserved,
                    shortfall = pool.Shortfall, entries = pool.Entries, held = pool.Held
                })
            ], cancellationToken);
        }
        return wrong;
    }

    /// <summary>
    /// Check 2 for every exchange account that may sell, withdraw or pay payouts, whose key was not
    /// refused, that the exchange does not limit and whose hold is free. A lower balance pauses the account.
    /// </summary>
    public async Task CheckBalancesAsync(CancellationToken cancellationToken = default)
    {
        List<string> keys;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            keys = await db.Accounts.AsNoTracking()
                .Where(a => (a.MayTrade || a.MayWithdraw || a.PayPayouts) && a.AuthFailedAt == null &&
                            db.SettlementPools.Any(p => p.AccountKey == a.AccountKey))
                .Select(a => a.AccountKey).Distinct().OrderBy(k => k).ToListAsync(cancellationToken);
        foreach (var key in keys)
        {
            AccountCheck? check;
            try
            {
                check = await CheckAccountAsync(key, hourly: true, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "The hourly balance check of {AccountKey} failed. It settles nothing.", key);
                continue;
            }
            if (check is null || check.Error is not null || check.Passed)
                continue;
            await PauseForBalanceAsync(check, cancellationToken);
        }
    }

    /// <summary>Pauses an account whose balance is lower than the ledger claims there.</summary>
    private async Task PauseForBalanceAsync(AccountCheck check, CancellationToken cancellationToken)
    {
        var lower = check.Assets.Where(a => a.Lower).ToList();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var exchange = await db.Accounts.AsNoTracking().Where(a => a.AccountKey == check.AccountKey).Select(a => a.Exchange).FirstOrDefaultAsync(cancellationToken);
        var first = lower[0];
        logger.LogWarning("Exchange account {AccountKey}: the balance of {Asset} is {Balance}, the ledger claims {Claimed}. The account is paused.",
            check.AccountKey, first.Asset, first.Balance, first.Claimed);
        await db.Database.ExecuteSqlRawAsync(SettlementSql.AddPause,
        [
            AccountService.NewId(), SettlementPauseData.AccountScope(check.AccountKey), nameof(SettlementPauseReason.BalanceLowerThanLedger),
            JsonConvert.SerializeObject(new
            {
                asset = first.Asset, balance = first.Balance, claimed = first.Claimed, exchange,
                assets = lower.Select(a => new { asset = a.Asset, balance = a.Balance, claimed = a.Claimed })
            })
        ], cancellationToken);
    }

    /// <summary>
    /// Reads the balance of every asset with a pool on one exchange account and compares it with what the
    /// ledger claims there. In the hourly pass (<paramref name="hourly"/>) an account the exchange limits or
    /// whose hold is taken is skipped (null); for a person who lifts a pause it is read all the same, and
    /// a limit is an error.
    /// </summary>
    public async Task<AccountCheck?> CheckAccountAsync(string accountKey, bool hourly, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountKey);
        AccountData? account;
        List<string> assets;
        DateTimeOffset before;
        Dictionary<string, decimal> claimed;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            account = await db.Accounts.AsNoTracking().Where(a => a.AccountKey == accountKey)
                .OrderBy(a => a.AuthFailedAt != null).ThenBy(a => !a.Enabled).ThenBy(a => a.Id).FirstOrDefaultAsync(cancellationToken);
            if (account is null)
                return new AccountCheck(accountKey, NoAccountText, []);
            if (account.AuthFailedAt is not null || account.MoneyKeyRefusedAt is not null)
                return hourly ? null : new AccountCheck(accountKey, KeyRefusedText, []);
            assets = await db.SettlementPools.AsNoTracking().Where(p => p.AccountKey == accountKey)
                .Select(p => p.Asset).Distinct().OrderBy(a => a).ToListAsync(cancellationToken);
            if (assets.Count == 0)
                return new AccountCheck(accountKey, null, []);
            if (await AccountLimits.RateLimitedUntilAsync(db, AccountService.HoldKey(account), cancellationToken) is { } until)
                return hourly ? null : new AccountCheck(accountKey, string.Format(CultureInfo.InvariantCulture, RateLimitedText, until), []);
            if (hourly && await AccountLimits.HolderAsync(db, AccountService.HoldKey(account), cancellationToken) is not null)
                return null;
            (before, claimed) = await ClaimedAsync(db, accountKey, cancellationToken);
        }

        IReadOnlyList<AssetBalance> balances;
        try
        {
            var client = clients.GetClient(account);
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            balances = client.SupportsWithdrawal
                ? await client.GetBalancesAsync(assets, linked.Token)
                : await client.GetTradingBalancesAsync(assets, linked.Token);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "The balance of {AccountKey} could not be read for the check of the ledger.", accountKey);
            return hourly ? null : new AccountCheck(accountKey, string.Format(CultureInfo.InvariantCulture, ReadFailedText, ErrorText.Describe(e)), []);
        }

        // A request that left while the balance was read may have taken from it: the reading proves nothing.
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var sent = await db.SettlementSteps.AnyAsync(s => s.RequestedAt >= before &&
                                                             db.SettlementRuns.Any(r => r.Id == s.RunId && r.AccountKey == accountKey), cancellationToken) ||
                       await db.PayoutWithdrawals.AnyAsync(w => w.AccountKey == accountKey && w.RequestedAt >= before, cancellationToken);
            if (sent || (hourly && await AccountLimits.HolderAsync(db, AccountService.HoldKey(account), cancellationToken) is not null))
                return hourly ? null : new AccountCheck(accountKey, SentMeanwhileText, []);
        }

        var figures = assets.Select(asset => new AssetFigures(asset,
            balances.Where(b => string.Equals(b.Asset, asset, StringComparison.OrdinalIgnoreCase)).Sum(b => b.Available),
            claimed.GetValueOrDefault(asset))).ToList();
        return new AccountCheck(accountKey, null, figures);
    }

    /// <summary>
    /// What the ledger claims on an exchange account, per asset: what is available in the pools
    /// of every store, what open runs hold that sent nothing yet, and what open payout withdrawals hold that
    /// were not requested yet. Read in one snapshot, with the database's time it was read at.
    /// </summary>
    internal static Task<(DateTimeOffset At, Dictionary<string, decimal> Claimed)> ClaimedAsync(ExchangePayDbContext db, string accountKey,
        CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            var at = await db.NowAsync(cancellationToken);
            var pools = await db.SettlementPools.AsNoTracking().Where(p => p.AccountKey == accountKey)
                .GroupBy(p => p.Asset).Select(g => new { Asset = g.Key, Sum = g.Sum(p => p.Available) }).ToListAsync(cancellationToken);
            var runs = await db.SettlementRuns.AsNoTracking()
                .Where(r => r.AccountKey == accountKey && r.FinishedAt == null && !db.SettlementSteps.Any(s => s.RunId == r.Id && s.RequestedAt != null))
                .GroupBy(r => r.Asset).Select(g => new { Asset = g.Key, Sum = g.Sum(r => r.ReservedAmount) }).ToListAsync(cancellationToken);
            var payouts = await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => w.AccountKey == accountKey && w.FinishedAt == null && w.RequestedAt == null && w.PoolId != null)
                .GroupBy(w => w.Asset).Select(g => new { Asset = g.Key, Sum = g.Sum(w => w.PoolAmount) }).ToListAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            var claimed = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in pools.Concat(runs).Concat(payouts))
                claimed[row.Asset] = claimed.GetValueOrDefault(row.Asset) + row.Sum;
            return (at, claimed);
        });

    /// <summary>Check 3: a hold whose holder has ended is freed, and logged as an error.</summary>
    public async Task<int> FreeStaleHoldsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var stale = await db.Database.SqlQueryRaw<HoldRow>(StaleHolds).ToListAsync(cancellationToken);
        var freed = 0;
        foreach (var hold in stale)
        {
            if (!await AccountLimits.ReleaseHoldAsync(db, hold.Key, hold.Holder, cancellationToken))
                continue;
            freed++;
            logger.LogError("The hold of {HoldKey} was still taken by {Holder}, which has ended. It is free again.", hold.Key, hold.Holder);
        }
        return freed;
    }
}
