using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ExchangePay.Core.Exchanges;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The statements of the pools and runs that the parts of settlement share. Rows are always locked in
/// one fixed order: the run, the store's settings, a deposit, then the pools in the order of
/// their ids.
/// </summary>
internal static class SettlementSql
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;

    public const string StoreSettings =
        $"SELECT \"Settings\"::text AS \"Value\" FROM \"{Schema}\".\"StoreSettings\" WHERE \"StoreId\" = {{0}}";
    public const string ShareStoreSettings = StoreSettings + " FOR SHARE";
    public const string LockRun =
        $"SELECT * FROM \"{Schema}\".\"SettlementRuns\" WHERE \"Id\" = {{0}} FOR UPDATE";
    public const string LockLeasedRun =
        $"SELECT * FROM \"{Schema}\".\"SettlementRuns\" WHERE \"Id\" = {{0}} AND \"LeaseOwner\" = {{1}} FOR UPDATE";
    public const string LockPool =
        $"SELECT * FROM \"{Schema}\".\"SettlementPools\" WHERE \"Id\" = {{0}} FOR UPDATE";
    public const string ShareAccount =
        $"SELECT * FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = {{0}} FOR SHARE";

    /// <summary>What a run holds goes out of the reservation.</summary>
    public const string TakeReserved =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Reserved\" = \"Reserved\" - {{1}}, \"UpdatedAt\" = now() WHERE \"Id\" = {{0}}";
    /// <summary>What a run no longer needs goes back from the reservation; a shortfall is paid first.</summary>
    public const string ReturnReserved =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Reserved\" = \"Reserved\" - {{1}}, " +
        "\"Shortfall\" = GREATEST(\"Shortfall\" - {1}, 0), \"Available\" = \"Available\" + GREATEST({1} - \"Shortfall\", 0), " +
        "\"UpdatedAt\" = now() WHERE \"Id\" = {0}";
    /// <summary>A reservation for a new run; nothing when the pool no longer has that much.</summary>
    public const string Reserve =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Available\" = \"Available\" - {{1}}, \"Reserved\" = \"Reserved\" + {{1}}, " +
        "\"UpdatedAt\" = now() WHERE \"Id\" = {0} AND \"Available\" >= {1} AND \"Shortfall\" = 0";
    /// <summary>Takes from what is available, never more than there is.</summary>
    public const string TakeAvailable =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Available\" = \"Available\" - {{1}}, \"UpdatedAt\" = now() " +
        "WHERE \"Id\" = {0} AND \"Available\" >= {1}";
    public const string AddStepEntry =
        $"INSERT INTO \"{Schema}\".\"SettlementEntries\" (\"PoolId\", \"Kind\", \"Amount\", \"StepId\", \"CreatedAt\", \"Note\", \"DecisionId\") " +
        "VALUES ({0}, {1}, {2}, {3}, now(), {4}, {5})";
    /// <summary>An entry a person's decision makes, with no step.</summary>
    public const string AddDecisionEntry =
        $"INSERT INTO \"{Schema}\".\"SettlementEntries\" (\"PoolId\", \"Kind\", \"Amount\", \"DecisionId\", \"CreatedAt\", \"Note\") " +
        "VALUES ({0}, {1}, {2}, {3}, now(), {4})";
    /// <summary>An entry of a payout withdrawal; the database takes one of each kind per withdrawal.</summary>
    public const string AddPayoutEntry =
        $"INSERT INTO \"{Schema}\".\"SettlementEntries\" (\"PoolId\", \"Kind\", \"Amount\", \"PayoutWithdrawalId\", \"CreatedAt\", \"Note\", \"DecisionId\") " +
        "VALUES ({0}, {1}, {2}, {3}, now(), {4}, {5})";
    public const string AddPause =
        $"INSERT INTO \"{Schema}\".\"SettlementPauses\" (\"Id\", \"Scope\", \"Reason\", \"Detail\", \"CreatedAt\") " +
        "VALUES ({0}, {1}, {2}, {3}, now()) ON CONFLICT (\"Scope\", \"Reason\") WHERE \"LiftedAt\" IS NULL DO NOTHING";

    /// <summary>The settings of a store as they are stored; the defaults when nothing is.</summary>
    /// <summary>
    /// Takes up to an amount from what a pool has available, and says how much it took. What the pool does
    /// not have is not taken, and never becomes a debt of the pool. The caller holds the pool's lock.
    /// </summary>
    public static async Task<decimal> TakeAsFarAsAvailableAsync(ExchangePayDbContext db, string poolId, decimal amount, CancellationToken cancellationToken)
    {
        var available = await db.SettlementPools.Where(p => p.Id == poolId).Select(p => p.Available).SingleAsync(cancellationToken);
        var take = Math.Min(amount, available);
        return take > 0m && await db.Database.ExecuteSqlRawAsync(TakeAvailable, [poolId, take], cancellationToken) == 1 ? take : 0m;
    }

    public static async Task<ExchangePayStoreSettings> StoreSettingsAsync(ExchangePayDbContext db, string storeId, bool share, CancellationToken cancellationToken)
    {
        var json = (await db.Database.SqlQueryRaw<string>(share ? ShareStoreSettings : StoreSettings, storeId).ToListAsync(cancellationToken)).FirstOrDefault();
        return ExchangePayStoreSettings.Parse(json);
    }

    /// <summary>
    /// The settlement settings of a store as they are stored; the defaults when nothing is. The store's own
    /// values: what holds for one account is <see cref="SettingsAsync(ExchangePayDbContext, AccountData, bool, CancellationToken)"/>.
    /// </summary>
    public static async Task<SettlementSettings> SettingsAsync(ExchangePayDbContext db, string storeId, bool share, CancellationToken cancellationToken) =>
        (await StoreSettingsAsync(db, storeId, share, cancellationToken)).Settlement;

    /// <summary>
    /// The settlement settings as they hold for one account: the store's values, over them the ones of the
    /// account's exchange, over those the account's own.
    /// </summary>
    public static async Task<SettlementSettings> SettingsAsync(ExchangePayDbContext db, AccountData account, bool share, CancellationToken cancellationToken) =>
        For(await StoreSettingsAsync(db, account.StoreId, share, cancellationToken), account);

    /// <summary>The settlement settings as they hold for the account a run was planned for.</summary>
    public static async Task<SettlementSettings> SettingsAsync(ExchangePayDbContext db, SettlementRunData run, bool share, CancellationToken cancellationToken) =>
        For(await StoreSettingsAsync(db, run.StoreId, share, cancellationToken), run);

    /// <summary>The settlement part of a store's settings as it holds for one account.</summary>
    public static SettlementSettings For(ExchangePayStoreSettings store, AccountData account) =>
        store.EffectiveFor(account.Exchange, account.Id).Settlement;

    /// <summary>
    /// The settlement part of a store's settings as it holds for the account of a run. The exchange is read
    /// from the run's account key, so the values of the exchange hold also when the account row is gone.
    /// </summary>
    public static SettlementSettings For(ExchangePayStoreSettings store, SettlementRunData run) =>
        store.EffectiveFor(AccountService.ExchangeOfKey(run.AccountKey), run.AccountId).Settlement;

    /// <summary>
    /// The asset an account sells for: its own, otherwise the one of <paramref name="settings"/>, which is
    /// its exchange's where the settings are the ones that hold for the account, and the store's otherwise.
    /// </summary>
    public static string TargetOf(AccountData account, SettlementSettings settings) =>
        (string.IsNullOrWhiteSpace(account.SettlementTarget) ? settings.TargetAsset : account.SettlementTarget).Trim().ToUpperInvariant();

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction and commits it when the work returns. The database's
    /// retrying strategy may run it again after a fault, each time on a context of its own.
    /// </summary>
    public static async Task<T> TransactAsync<T>(IDbContextFactory<ExchangePayDbContext> dbFactory, Func<ExchangePayDbContext, Task<T>> work,
        CancellationToken cancellationToken)
    {
        await using var outer = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await outer.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var result = await work(db);
            await transaction.CommitAsync(token);
            return result;
        }, cancellationToken);
    }
}

/// <summary>
/// Books what a step of a conversion run moved: the sale's amount out of the
/// asset's pool, its proceeds into the target asset's pool, and its fee. Transfers between an account's
/// wallets move nothing the ledger counts, so they book nothing. Every entry names its step, and the
/// database takes one entry of each kind per step, so a step is never booked twice.
/// </summary>
public sealed class SettlementBooking(ILogger<SettlementBooking> logger) : ISettlementBooking
{
    public const string PriceFarOffText = "The last sale got a much worse price than the market showed.";

    public Task BookAsync(ExchangePayDbContext db, SettlementRunData run, SettlementStepData step, CancellationToken cancellationToken) =>
        BookAsync(db, run, step, null, null, cancellationToken);

    /// <summary>
    /// Books a step that a person's decision settled: every entry names the decision, and carries
    /// <paramref name="givenBy"/> as "figures given by {user}" when the figures are the person's word.
    /// </summary>
    internal async Task BookAsync(ExchangePayDbContext db, SettlementRunData run, SettlementStepData step, string? decisionId, string? givenBy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(step);
        if (step.Kind == SettlementStepKind.Withdraw)
        {
            await BookWithdrawalAsync(db, run, step, decisionId, givenBy, cancellationToken);
            return;
        }
        if (step.Kind != SettlementStepKind.Sell)
            return;
        if (run.Kind != SettlementRunKind.Convert)
            throw new InvalidOperationException($"Run {run.Id} is not a conversion, and only a conversion sells.");
        var sold = step.Sold ?? 0m;
        if (sold <= 0m)
            return;
        if (await db.SettlementEntries.AnyAsync(e => e.StepId == step.Id, cancellationToken))
            return;

        // Read without a lock: the settings row comes before the run in the order of locks. The price guard
        // is the one of the run's account.
        var settings = await SettlementSql.SettingsAsync(db, run, share: false, cancellationToken);
        var now = await db.NowAsync(cancellationToken);
        var locked = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockRun, run.Id).ToListAsync(cancellationToken)).Single();
        var target = locked.TargetAsset ?? throw new InvalidOperationException($"Run {run.Id} has no target asset.");

        await db.Database.ExecuteSqlRawAsync(SettlementLedger.CreatePool, [AccountService.NewId(), locked.StoreId, locked.AccountKey, target], cancellationToken);
        var targetPoolId = await db.SettlementPools.Where(p => p.StoreId == locked.StoreId && p.AccountKey == locked.AccountKey && p.Asset == target)
            .Select(p => p.Id).SingleAsync(cancellationToken);
        var fee = step.Fee ?? 0m;
        var feeAsset = step.FeeAsset?.Trim().ToUpperInvariant();
        string? feePoolId = null;
        if (fee > 0m && feeAsset is not null && feeAsset != locked.Asset && feeAsset != target)
            feePoolId = await db.SettlementPools.Where(p => p.StoreId == locked.StoreId && p.AccountKey == locked.AccountKey && p.Asset == feeAsset)
                .Select(p => p.Id).FirstOrDefaultAsync(cancellationToken);
        foreach (var poolId in new[] { locked.PoolId, targetPoolId, feePoolId }.OfType<string>().Distinct().Order(StringComparer.Ordinal))
            await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, poolId).ToListAsync(cancellationToken);

        // The amount sold: from the run's reservation first; what a sale found late took beyond it is
        // taken from the pool, and owed by the next payments where the pool no longer has it.
        var fromReserved = Math.Min(sold, locked.ReservedAmount);
        if (fromReserved > 0m)
            await db.Database.ExecuteSqlRawAsync(SettlementSql.TakeReserved, [locked.PoolId, fromReserved], cancellationToken);
        if (sold > fromReserved)
            await db.Database.ExecuteSqlRawAsync(SettlementLedger.Debit, [locked.PoolId, sold - fromReserved], cancellationToken);
        locked.ReservedAmount -= fromReserved;
        await db.Database.ExecuteSqlRawAsync(SettlementSql.AddStepEntry,
            [locked.PoolId, nameof(SettlementEntryKind.SaleOut), -sold, step.Id, Note(givenBy, ""), decisionId!], cancellationToken);

        // The proceeds, less a fee taken in the target asset.
        var received = step.Received ?? 0m;
        if (feeAsset == target)
            received -= fee;
        if (received > 0m)
        {
            await db.Database.ExecuteSqlRawAsync(SettlementLedger.Credit, [targetPoolId, received], cancellationToken);
            await db.Database.ExecuteSqlRawAsync(SettlementSql.AddStepEntry,
                [targetPoolId, nameof(SettlementEntryKind.SaleIn), received, step.Id, Note(givenBy, ""), decisionId!], cancellationToken);
            // What a sale produced is carried on at once, whatever the trigger.
            await db.SettlementPools.Where(p => p.Id == targetPoolId)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.PlanAfter, now), cancellationToken);
        }
        else if (received < 0m)
            logger.LogWarning("Run {RunId}: the sale's fee of {Fee} {Target} is more than its proceeds of {Received}. Nothing is booked into the {Target} pool.",
                locked.Id, fee, target, step.Received, target);

        // A fee in the sold asset comes out of what the run still holds, then out of what is available; a
        // fee in a third asset out of that asset's pool, as far as it has it. A fee is never owed.
        if (fee > 0m && feeAsset is not null && feeAsset != target)
        {
            var feePool = feeAsset == locked.Asset ? locked.PoolId : feePoolId;
            var taken = 0m;
            if (feeAsset == locked.Asset)
            {
                taken = Math.Min(fee, locked.ReservedAmount);
                if (taken > 0m)
                    await db.Database.ExecuteSqlRawAsync(SettlementSql.TakeReserved, [locked.PoolId, taken], cancellationToken);
                locked.ReservedAmount -= taken;
            }
            if (feePool is not null && fee > taken)
                taken += await SettlementSql.TakeAsFarAsAvailableAsync(db, feePool, fee - taken, cancellationToken);
            if (feePool is not null && taken > 0m)
                await db.Database.ExecuteSqlRawAsync(SettlementSql.AddStepEntry,
                    [feePool, nameof(SettlementEntryKind.Fee), -taken, step.Id,
                        Note(givenBy, taken < fee ? $"fee {Digits.Plain(fee)} {feeAsset}, {Digits.Plain(taken)} of it booked" : ""), decisionId!], cancellationToken);
        }
        locked.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        // The third check of the price guard.
        if (step.PriceBeforeSend is > 0m and var before && step.Received is > 0m)
        {
            var price = step.Received.Value / sold;
            var lowest = before * (1m - settings.MaxPriceGapPercent / 100m);
            if (price < lowest)
            {
                logger.LogWarning("Run {RunId}: the sale of {Sold} {Asset} got {Price} {Target} each, more than {Gap} percent below the {Before} read before it was sent. The exchange account is paused.",
                    locked.Id, sold, locked.Asset, price, target, settings.MaxPriceGapPercent, before);
                await db.Database.ExecuteSqlRawAsync(SettlementSql.AddPause,
                [
                    AccountService.NewId(), SettlementPauseData.AccountScope(locked.AccountKey), nameof(SettlementPauseReason.PriceFarOff),
                    JsonConvert.SerializeObject(new { runId = locked.Id, stepId = step.Id, orderId = step.ExternalId, price, priceBefore = before, gapPercent = settings.MaxPriceGapPercent })
                ], cancellationToken);
            }
        }
        logger.LogInformation("Run {RunId}: sold {Sold} {Asset} for {Received} {Target}, fee {Fee} {FeeAsset}",
            locked.Id, sold, locked.Asset, step.Received, target, step.Fee, step.FeeAsset);
    }

    /// <summary>The raw status a step carries when a person typed how much left the account.</summary>
    public const string LeftByPersonStatus = "amount that left given by a person";

    /// <summary>
    /// Books a withdrawal to the main account that is <c>Done</c>, with X its amount,
    /// P its planned fee and f the fee the exchange reported (P when it reported none). The run's
    /// reservation of X + P goes; what a late find took beyond it is taken from the pool. Where the fee
    /// comes on top: <c>ForwardOut</c> −X and <c>WithdrawFee</c> −f; a fee below P gives the rest back, one
    /// above P takes the difference from what is available as far as it goes. Where the fee comes out of
    /// the amount: <c>ForwardOut</c> −X, and P goes back. When a person typed how much left the account,
    /// that figure is one <c>ForwardOut</c> and the rest goes back.
    /// </summary>
    private async Task BookWithdrawalAsync(ExchangePayDbContext db, SettlementRunData run, SettlementStepData step, string? decisionId, string? givenBy,
        CancellationToken cancellationToken)
    {
        if (run.Kind != SettlementRunKind.Forward)
            throw new InvalidOperationException($"Run {run.Id} is not a transfer, and only a transfer withdraws.");
        if (step.State != SettlementStepState.Done)
            return;
        if (await db.SettlementEntries.AnyAsync(e => e.StepId == step.Id, cancellationToken))
            return;
        var now = await db.NowAsync(cancellationToken);
        var locked = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockRun, run.Id).ToListAsync(cancellationToken)).Single();
        await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, locked.PoolId).ToListAsync(cancellationToken);
        var exchange = await db.Accounts.AsNoTracking().Where(a => a.Id == locked.AccountId).Select(a => a.Exchange).FirstOrDefaultAsync(cancellationToken);
        var mode = exchange is null ? WithdrawFeeMode.Unknown : ExchangeRegistry.Find(exchange)?.WithdrawFeeMode ?? WithdrawFeeMode.Unknown;

        var amount = step.Amount;
        var planned = step.PlannedFee ?? 0m;
        var held = amount + planned;
        var fromReserved = Math.Min(held, locked.ReservedAmount);
        if (fromReserved > 0m)
            await db.Database.ExecuteSqlRawAsync(SettlementSql.TakeReserved, [locked.PoolId, fromReserved], cancellationToken);
        if (held > fromReserved)
            await db.Database.ExecuteSqlRawAsync(SettlementLedger.Debit, [locked.PoolId, held - fromReserved], cancellationToken);
        locked.ReservedAmount -= fromReserved;

        if (givenBy is not null && step.RawStatus == LeftByPersonStatus)
        {
            var left = Math.Min(step.Received ?? held, held);
            await db.Database.ExecuteSqlRawAsync(SettlementSql.AddStepEntry,
                [locked.PoolId, nameof(SettlementEntryKind.ForwardOut), -left, step.Id, Note(givenBy, "the amount that left the account, the fee included"), decisionId!], cancellationToken);
            if (held > left)
                await db.Database.ExecuteSqlRawAsync(SettlementLedger.Credit, [locked.PoolId, held - left], cancellationToken);
        }
        else
        {
            await db.Database.ExecuteSqlRawAsync(SettlementSql.AddStepEntry,
                [locked.PoolId, nameof(SettlementEntryKind.ForwardOut), -amount, step.Id, Note(givenBy, ""), decisionId!], cancellationToken);
            if (mode == WithdrawFeeMode.FromAmount)
            {
                if (planned > 0m)
                    await db.Database.ExecuteSqlRawAsync(SettlementLedger.Credit, [locked.PoolId, planned], cancellationToken);
            }
            else
            {
                var fee = step.Fee is >= 0m and var reported ? reported : planned;
                var booked = Math.Min(fee, planned);
                if (fee < planned)
                    await db.Database.ExecuteSqlRawAsync(SettlementLedger.Credit, [locked.PoolId, planned - fee], cancellationToken);
                else if (fee > planned)
                    booked += await SettlementSql.TakeAsFarAsAvailableAsync(db, locked.PoolId, fee - planned, cancellationToken);
                if (booked > 0m)
                    await db.Database.ExecuteSqlRawAsync(SettlementSql.AddStepEntry,
                        [locked.PoolId, nameof(SettlementEntryKind.WithdrawFee), -booked, step.Id,
                            Note(givenBy, booked < fee ? $"fee {Digits.Plain(fee)} {locked.Asset}, {Digits.Plain(booked)} of it booked" : ""), decisionId!],
                        cancellationToken);
            }
        }
        locked.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Run {RunId}: {Amount} {Asset} left for the main account, fee {Fee} (planned {Planned})",
            locked.Id, amount, locked.Asset, step.Fee, planned);
    }

    /// <summary>The note of an entry: "figures given by {user}" first when a person gave the figures.</summary>
    internal static string Note(string? givenBy, string note) =>
        givenBy is null ? note : note.Length == 0 ? $"figures given by {givenBy}" : $"figures given by {givenBy}; {note}";
}
