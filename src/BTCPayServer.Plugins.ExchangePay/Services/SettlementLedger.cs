using System.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What <see cref="SettlementLedger.SyncDepositAsync"/> found and wrote.</summary>
public enum LedgerSync
{
    /// <summary>The deposit row does not exist.</summary>
    NotFound,
    /// <summary>The count mark already says what the deposit's state calls for.</summary>
    Unchanged,
    /// <summary>The deposit was added to its pool.</summary>
    Counted,
    /// <summary>The deposit was taken out of its pool again.</summary>
    Reversed,
    /// <summary>The deposit's amount changed: the old one was taken out, the new one added.</summary>
    Recounted
}

/// <summary>
/// The ledger of settlement: what the plugin credited per store, exchange account
/// and asset, and therefore the most it may ever sell or send from there. A deposit adds to its pool
/// once, when the plugin recorded a settled BTCPay payment for it and the store's ledger had started
/// when it was first seen; it is taken out again when that stops being true. Every change of a pool is
/// an entry, and entries are never changed or removed (the database refuses it).
/// </summary>
/// <remarks>
/// Locks are always taken in one order, so that no two of these transactions wait for each other: the
/// store's settings row, then the deposit row, then the pool rows. A deposit is counted at most once at
/// any time: its mark <see cref="DepositData.SettlementCounted"/> is set only where it is empty and
/// cleared only where it holds the amount that is taken out, in the same transaction as the entry.
/// </remarks>
public sealed class SettlementLedger(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    StoreSettingsService storeSettings,
    ExchangePayAssets assets,
    SettlementSignal signal,
    TimeProvider time,
    ILogger<SettlementLedger> logger)
{
    /// <summary>The name a new ledger is recorded under in the decisions.</summary>
    public const string ResetLedgerAction = "ResetLedger";
    /// <summary>The note on the entries that bring a store's pools to zero when its ledger starts again.</summary>
    public const string LedgerStartedAgainNote = "ledger started again";
    /// <summary>The most deposits one look of the sweep takes; the rest follow at the next pass.</summary>
    internal const int SweepBatch = 500;
    private const int SyncTries = 3;

    internal const string NoMismatchPauseText =
        "A new ledger ends the pause that says the books do not add up. That pause is not open any more. Load the page again.";
    internal const string RunOpenText =
        "A sale, a transfer or a payout of this store has not ended. Start the ledger again once it has ended.";
    internal const string MainAccountNotFoundText = "The main account was not found in this store.";
    internal const string NotAMainAccountText = "The account chosen to send to is not a main account. Make it a main account first.";

    private const string Schema = ExchangePayConstants.DatabaseSchema;

    private const string SettingsForShare =
        $"SELECT \"Settings\"::text AS \"Value\" FROM \"{Schema}\".\"StoreSettings\" WHERE \"StoreId\" = {{0}} FOR SHARE";
    private const string LockDeposit = $"SELECT 1 FROM \"{Schema}\".\"Deposits\" WHERE \"Id\" = {{0}} FOR UPDATE";
    private const string MarkCounted =
        $"UPDATE \"{Schema}\".\"Deposits\" SET \"SettlementCounted\" = {{1}} WHERE \"Id\" = {{0}} AND \"SettlementCounted\" IS NULL";
    private const string MarkNotCounted =
        $"UPDATE \"{Schema}\".\"Deposits\" SET \"SettlementCounted\" = NULL WHERE \"Id\" = {{0}} AND \"SettlementCounted\" = {{1}}";
    internal const string CreatePool =
        $"INSERT INTO \"{Schema}\".\"SettlementPools\" (\"Id\", \"StoreId\", \"AccountKey\", \"Asset\", \"Available\", \"Reserved\", " +
        "\"Shortfall\", \"FailedRuns\", \"UpdatedAt\") VALUES ({0}, {1}, {2}, {3}, 0, 0, 0, 0, now()) " +
        "ON CONFLICT (\"StoreId\", \"AccountKey\", \"Asset\") DO NOTHING";
    internal const string PoolForUpdate =
        $"SELECT \"Id\" AS \"Value\" FROM \"{Schema}\".\"SettlementPools\" " +
        "WHERE \"StoreId\" = {0} AND \"AccountKey\" = {1} AND \"Asset\" = {2} FOR UPDATE";
    // An amount added pays a shortfall down first; what is left becomes available. The right-hand sides
    // read the row as it was, so both lines see the same old shortfall.
    // The wait after a failed run is not shortened: such a pool is made due only when it has no time set
    // any more, and never once it is stopped after the runs that failed in a row ({3}).
    private const string PlanNow =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"PlanAfter\" = now() " +
        "WHERE \"StoreId\" = {0} AND \"AccountKey\" = {1} AND \"Asset\" = {2} AND \"Available\" > 0 " +
        "AND (\"FailedRuns\" = 0 OR (\"PlanAfter\" IS NULL AND \"FailedRuns\" < {3}))";
    // On an interval a pool that has no time set gets one; a time that is set stays ({4} is the interval in minutes).
    private const string PlanAfterInterval =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"PlanAfter\" = now() + make_interval(mins => {{4}}) " +
        "WHERE \"StoreId\" = {0} AND \"AccountKey\" = {1} AND \"Asset\" = {2} AND \"Available\" > 0 " +
        "AND \"PlanAfter\" IS NULL AND \"FailedRuns\" < {3}";
    private const string PlanStoreNow =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"PlanAfter\" = now() " +
        "WHERE \"StoreId\" = {0} AND \"FailedRuns\" = 0 AND \"Available\" > 0";
    internal const string Credit =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Shortfall\" = GREATEST(\"Shortfall\" - {{1}}, 0), " +
        "\"Available\" = \"Available\" + GREATEST({1} - \"Shortfall\", 0), \"UpdatedAt\" = now() WHERE \"Id\" = {0}";
    // An amount taken out comes from what is available; what is not there any more is owed.
    internal const string Debit =
        $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Available\" = GREATEST(\"Available\" - {{1}}, 0), " +
        "\"Shortfall\" = \"Shortfall\" + GREATEST({1} - \"Available\", 0), \"UpdatedAt\" = now() WHERE \"Id\" = {0}";
    private const string AddEntry =
        $"INSERT INTO \"{Schema}\".\"SettlementEntries\" (\"PoolId\", \"Kind\", \"Amount\", \"DepositRowId\", \"DecisionId\", \"CreatedAt\", \"Note\") " +
        "VALUES ({0}, {1}, {2}, {3}, {4}, now(), {5})";

    // ---- Following the deposits ----------------------------------------------------------------

    /// <summary>
    /// The condition under which a deposit is counted, for the deposit as it is
    /// stored and the start of its store's ledger. The fourth condition there, that the deposit was read
    /// on a receiving account, holds for every row: a main account's deposits are never stored.
    /// </summary>
    public static bool Counts(DepositData deposit, DateTimeOffset? ledgerStartAt) =>
        deposit.InvoiceId is not null && deposit.PaymentId is not null &&
        deposit.State == DepositState.Settled &&
        deposit.PaymentStatus == nameof(RecordedPaymentStatus.Settled) &&
        deposit.Amount > 0 && !deposit.OutsideLedger &&
        ledgerStartAt is { } start && deposit.FirstSeen >= start;

    /// <summary>
    /// Brings the ledger in line with one deposit: counts it when it counts and is not counted, takes it
    /// out when it is counted and no longer counts, and does both when its amount changed. Called after
    /// every write of an owned deposit's payment, and by the sweep for what such a call missed.
    /// </summary>
    /// <param name="depositRowId">The id of the row in Deposits.</param>
    public async Task<LedgerSync> SyncDepositAsync(string depositRowId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(depositRowId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var storeId = await db.Deposits.AsNoTracking().Where(d => d.Id == depositRowId)
                .Select(d => new { d.StoreId }).FirstOrDefaultAsync(cancellationToken);
            if (storeId is null)
                return LedgerSync.NotFound;
            var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                SettlementSettings? settings = null;
                if (storeId.StoreId is { } store)
                {
                    var json = await db.Database.SqlQueryRaw<string>(SettingsForShare, store).FirstOrDefaultAsync(cancellationToken);
                    settings = json is null ? null : ExchangePayStoreSettings.Parse(json).Settlement;
                }
                var start = settings?.LedgerStartAt;
                await db.Database.ExecuteSqlRawAsync(LockDeposit, [depositRowId], cancellationToken);
                var row = await db.Deposits.AsNoTracking().FirstOrDefaultAsync(d => d.Id == depositRowId, cancellationToken);
                if (row is null)
                    return (LedgerSync?)LedgerSync.NotFound;
                // The settings row that was held belongs to the store the deposit had a moment ago. A
                // deposit that changed hands in between is looked at again.
                if (!string.Equals(row.StoreId, storeId.StoreId, StringComparison.Ordinal))
                    return null;
                var outcome = await SyncLockedAsync(db, row, Counts(row, start) ? row.Amount : null, cancellationToken);
                // A counted deposit makes its pool due by the store's trigger: at once
                // when the store settles on credit, after the interval when it settles on an interval and
                // the pool has no time set. Not while the pool waits after a failed run.
                if (outcome is LedgerSync.Counted or LedgerSync.Recounted && settings is { Enabled: true })
                {
                    if (settings.Trigger == SettlementTrigger.OnCredit)
                        await db.Database.ExecuteSqlRawAsync(PlanNow,
                            [row.StoreId!, row.AccountKey, row.Asset, SettlementRuns.FailedRunsToStop], cancellationToken);
                    else if (settings.Trigger == SettlementTrigger.Interval)
                        await db.Database.ExecuteSqlRawAsync(PlanAfterInterval,
                            [row.StoreId!, row.AccountKey, row.Asset, SettlementRuns.FailedRunsToStop, settings.IntervalMinutes], cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
                return outcome;
            });
            if (result is LedgerSync.Counted or LedgerSync.Recounted)
                signal.Raise();
            if (result is { } done)
                return done;
            if (attempt + 1 >= SyncTries)
            {
                logger.LogWarning("Deposit {DepositRowId} kept changing hands while the ledger looked at it. The sweep looks at it again.", depositRowId);
                return LedgerSync.Unchanged;
            }
        }
    }

    /// <summary>Writes the difference between the deposit's mark and what it calls for. The deposit row is held.</summary>
    private async Task<LedgerSync> SyncLockedAsync(ExchangePayDbContext db, DepositData row, decimal? target, CancellationToken cancellationToken)
    {
        var counted = row.SettlementCounted;
        if (counted == target)
            return LedgerSync.Unchanged;
        if (counted is { } old)
        {
            // A counted deposit has an owner with a payment on record, and neither changes any more, so its
            // pool is the one of its store, exchange account and asset.
            var pool = await PoolAsync(db, row.StoreId!, row.AccountKey, row.Asset, cancellationToken);
            if (await db.Database.ExecuteSqlRawAsync(MarkNotCounted, [row.Id, old], cancellationToken) != 1)
                throw new InvalidOperationException($"Deposit {row.Id} is not counted with {old} any more.");
            var shortBefore = await ShortfallAsync(db, pool, cancellationToken);
            await db.Database.ExecuteSqlRawAsync(Debit, [pool, old], cancellationToken);
            await db.Database.ExecuteSqlRawAsync(AddEntry,
                [pool, nameof(SettlementEntryKind.DepositReversal), -old, row.Id, null!, ""], cancellationToken);
            var shortAfter = await ShortfallAsync(db, pool, cancellationToken);
            if (shortAfter > shortBefore)
                logger.LogWarning("Store {StoreId}: deposit {DepositId} ({Amount} {Asset}) no longer counts after it was counted, and its pool no longer held all of it. {Missing} {Asset} are owed by the next payments of that asset.",
                    row.StoreId, row.DepositId, old, row.Asset, shortAfter - shortBefore, row.Asset);
            else
                logger.LogInformation("Store {StoreId}: deposit {DepositId} ({Amount} {Asset}) was taken out of the ledger again ({State}, payment {PaymentStatus})",
                    row.StoreId, row.DepositId, old, row.Asset, row.State, row.PaymentStatus ?? "none");
        }
        if (target is { } amount)
        {
            var pool = await PoolAsync(db, row.StoreId!, row.AccountKey, row.Asset, cancellationToken);
            if (await db.Database.ExecuteSqlRawAsync(MarkCounted, [row.Id, amount], cancellationToken) != 1)
                throw new InvalidOperationException($"Deposit {row.Id} is counted already.");
            await db.Database.ExecuteSqlRawAsync(Credit, [pool, amount], cancellationToken);
            await db.Database.ExecuteSqlRawAsync(AddEntry,
                [pool, nameof(SettlementEntryKind.DepositCredit), amount, row.Id, null!, ""], cancellationToken);
            logger.LogInformation("Store {StoreId}: deposit {DepositId} ({Amount} {Asset}) was counted in the ledger",
                row.StoreId, row.DepositId, amount, row.Asset);
            return counted is null ? LedgerSync.Counted : LedgerSync.Recounted;
        }
        return LedgerSync.Reversed;
    }

    /// <summary>The id of a pool, created when it does not exist yet, with its row held.</summary>
    private static async Task<string> PoolAsync(ExchangePayDbContext db, string storeId, string accountKey, string asset,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(CreatePool, [AccountService.NewId(), storeId, accountKey, asset], cancellationToken);
        return await db.Database.SqlQueryRaw<string>(PoolForUpdate, storeId, accountKey, asset).SingleAsync(cancellationToken);
    }

    private static Task<decimal> ShortfallAsync(ExchangePayDbContext db, string poolId, CancellationToken cancellationToken) =>
        db.SettlementPools.AsNoTracking().Where(p => p.Id == poolId).Select(p => p.Shortfall).SingleAsync(cancellationToken);

    // ---- The sweep -----------------------------------------------------------------------------

    /// <summary>
    /// The deposits a store's ledger should count and does not. The index
    /// <see cref="ExchangePayDbContext.UncountedIndex"/> holds the deposits with this condition, ordered by
    /// store and time, so that only those first seen since the ledger's start are read.
    /// </summary>
    internal const string UncountedQuery =
        $"SELECT \"Id\" AS \"Value\" FROM \"{Schema}\".\"Deposits\" " +
        "WHERE \"StoreId\" = {0} AND \"FirstSeen\" >= {1} AND " + ExchangePayDbContext.UncountedCondition +
        " ORDER BY \"FirstSeen\" LIMIT {2}";

    /// <summary>
    /// The deposits that are counted and should not be, or with another amount. The index
    /// <see cref="ExchangePayDbContext.MiscountedIndex"/> holds exactly these.
    /// </summary>
    internal const string MiscountedQuery =
        $"SELECT \"Id\" AS \"Value\" FROM \"{Schema}\".\"Deposits\" WHERE " + ExchangePayDbContext.MiscountedCondition +
        " ORDER BY \"Id\" LIMIT {0}";

    private const string StartedStores =
        $"SELECT \"StoreId\", \"Settings\"::text AS \"Settings\" FROM \"{Schema}\".\"StoreSettings\" " +
        "WHERE \"Settings\" -> 'Settlement' ->> 'LedgerStartAt' IS NOT NULL";

    /// <summary>
    /// Brings the ledger in line with the deposits whose mark and state disagree. BTCPay's payment and the
    /// deposit's row are written in two transactions, and the ledger in a third: a process that stops in
    /// between leaves a settled payment uncounted, which this finds. What it reads grows with the number
    /// of such deposits, not with the number of deposits.
    /// </summary>
    /// <returns>How many deposits were looked at.</returns>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var stores = await db.Database.SqlQueryRaw<StartedStore>(StartedStores).ToListAsync(cancellationToken);
            foreach (var store in stores)
            {
                if (ExchangePayStoreSettings.Parse(store.Settings).Settlement.LedgerStartAt is not { } start)
                    continue;
                ids.AddRange(await db.Database.SqlQueryRaw<string>(UncountedQuery, store.StoreId, start, SweepBatch).ToListAsync(cancellationToken));
            }
            ids.AddRange(await db.Database.SqlQueryRaw<string>(MiscountedQuery, SweepBatch).ToListAsync(cancellationToken));
        }
        var synced = 0;
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await SyncDepositAsync(id, cancellationToken) is not LedgerSync.Unchanged and not LedgerSync.NotFound)
                synced++;
        }
        if (synced > 0)
            logger.LogInformation("The ledger sweep brought {Count} deposits in line", synced);
        return ids.Count;
    }

    private sealed class StartedStore
    {
        public string StoreId { get; set; } = null!;
        public string Settings { get; set; } = null!;
    }

    // ---- Saving the settings, and starting the ledger again --------------------------------------

    /// <summary>
    /// Saves a store's settlement settings when they are valid. Switching <see cref="SettlementSettings.Enabled"/>
    /// on starts a new ledger in the same transaction (<see cref="ResetLedgerAsync"/>), recorded as the
    /// decision of <paramref name="userId"/>, and is refused while the store has a run or a payout
    /// withdrawal that has not ended. <see cref="SettlementSettings.LedgerStartAt"/> is never taken from
    /// <paramref name="settings"/>.
    /// </summary>
    /// <returns>What is wrong; empty when the settings were saved.</returns>
    public async Task<IReadOnlyList<string>> SaveSettingsAsync(string storeId, SettlementSettings settings, string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.IsEffective)
            throw new ArgumentException("The settings as they hold for one account are not the store's and can't be saved as them.", nameof(settings));
        var errors = settings.Validate().ToList();
        var target = settings.TargetAsset?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(target) && assets.Catalog.Find(target) is null)
            errors.Add($"{target} is not an asset this server knows.");
        if (errors.Count > 0)
            return errors;
        var wanted = JsonConvert.DeserializeObject<SettlementSettings>(JsonConvert.SerializeObject(settings))!.Normalize();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var (refused, json) = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var (stored, _) = await StoreSettingsService.LockAsync(db, storeId, cancellationToken);
            if (wanted.MainAccountId is { } mainAccountId &&
                await WhyNotMainAccountAsync(db, storeId, mainAccountId, cancellationToken) is { } notMain)
                return ((string?)notMain, (string?)null);
            wanted.LedgerStartAt = stored.Settlement.LedgerStartAt;
            if (wanted.Enabled && !stored.Settlement.Enabled)
            {
                var (refusal, start) = await ResetLockedAsync(db, storeId, userId, "", "settlement switched on", null, stored, time.GetUtcNow(), cancellationToken);
                if (refusal is not null)
                    return ((string?)refusal, (string?)null);
                wanted.LedgerStartAt = start;
            }
            stored.Settlement = wanted;
            var written = stored.ToJson();
            await StoreSettingsService.WriteAsync(db, storeId, written, cancellationToken);
            // Saved settings make the store's pools due at once, but for a manual trigger and for pools that
            // wait after a failed run.
            if (wanted.Enabled && wanted.Trigger != SettlementTrigger.Manual)
                await db.Database.ExecuteSqlRawAsync(PlanStoreNow, [storeId], cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ((string?)null, (string?)written);
        });
        if (refused is not null)
            return [refused];
        storeSettings.Remember(storeId, json!);
        signal.Raise();
        logger.LogInformation("Store {StoreId}: the settlement settings were saved by {UserId} (settlement {State})",
            storeId, userId, wanted.Enabled ? "on" : "off");
        return [];
    }

    /// <summary>
    /// Why an account can't be the store's main account, or null. Holds the
    /// account's row until the transaction ends, so that it is not deleted or given another role while the
    /// settings that name it are saved.
    /// </summary>
    private static async Task<string?> WhyNotMainAccountAsync(ExchangePayDbContext db, string storeId, string accountId,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            $"SELECT 1 FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = {{0}} FOR SHARE", [accountId], cancellationToken);
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId && a.StoreId == storeId, cancellationToken);
        if (account is null)
            return MainAccountNotFoundText;
        if (account.Role != AccountRole.Main)
            return NotAMainAccountText;
        return await AccountService.RoleConflictAsync(db, account.Exchange, account.AccountUid, account.AccountKey, AccountRole.Main,
            account.Id, ExchangeRegistry.Find(account.Exchange)?.DisplayName ?? account.Exchange, cancellationToken);
    }

    /// <summary>
    /// Starts a store's ledger again because a person said so (decision <c>ResetLedger</c>):
    /// every pool of the store is brought to zero with one entry, no deposit of the store is counted
    /// any more, and only deposits first seen from now on are counted. Refused while the store has a run or
    /// a payout withdrawal that has not ended. The decision is offered beside the pause it ends and names
    /// that pause (<paramref name="pauseId"/>): it is refused unless the pause is the store's own, says that
    /// the books do not add up and is still open, so that a form kept from an earlier pause, a form sent
    /// twice, or a request made up by hand starts nothing.
    /// </summary>
    /// <returns>Why it was refused; null when the ledger was started again.</returns>
    public async Task<string?> ResetLedgerAsync(string storeId, string userId, string pauseId, string? note,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(pauseId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var (refused, json) = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var (stored, _) = await StoreSettingsService.LockAsync(db, storeId, cancellationToken);
            // Asked while the settings row is held: every new ledger of the store holds that row, so the
            // pause one of them lifted is seen as lifted here.
            if (!await EndedByNewLedger(db, storeId, pauseId).AnyAsync(cancellationToken))
                return ((string?)NoMismatchPauseText, (string?)null);
            var (refusal, start) = await ResetLockedAsync(db, storeId, userId, DecisionText.Note(note), "by a person", pauseId, stored,
                time.GetUtcNow(), cancellationToken);
            if (refusal is not null)
                return ((string?)refusal, (string?)null);
            stored.Settlement.LedgerStartAt = start;
            var written = stored.ToJson();
            await StoreSettingsService.WriteAsync(db, storeId, written, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ((string?)null, (string?)written);
        });
        if (refused is not null)
            return refused;
        storeSettings.Remember(storeId, json!);
        logger.LogInformation("Store {StoreId}: the ledger was started again by {UserId}", storeId, userId);
        return null;
    }

    /// <summary>
    /// Whether a pause is the one a new ledger ends for this store: the page asks before it shows the
    /// question, and the decision asks again inside its transaction.
    /// </summary>
    public async Task<bool> EndsWithNewLedgerAsync(string storeId, string pauseId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(pauseId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await EndedByNewLedger(db, storeId, pauseId).AnyAsync(cancellationToken);
    }

    /// <summary>The open pause of this store, by its id, that says the books do not add up.</summary>
    private static IQueryable<SettlementPauseData> EndedByNewLedger(ExchangePayDbContext db, string storeId, string pauseId)
    {
        var scope = SettlementPauseData.StoreScope(storeId);
        return db.SettlementPauses.AsNoTracking().Where(p =>
            p.Id == pauseId && p.Scope == scope && p.Reason == SettlementPauseReason.LedgerMismatch && p.LiftedAt == null);
    }

    /// <summary>
    /// The writes of a new ledger, inside a transaction that holds the store's settings row. The caller
    /// writes the returned start into the settings. <paramref name="now"/> is the server's clock, the one
    /// a deposit's <see cref="DepositData.FirstSeen"/> is taken from, because the two are compared.
    /// </summary>
    private static async Task<(string? Refusal, DateTimeOffset Start)> ResetLockedAsync(ExchangePayDbContext db, string storeId,
        string userId, string note, string why, string? pauseId, ExchangePayStoreSettings stored, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (await db.SettlementRuns.AnyAsync(r => r.StoreId == storeId && r.FinishedAt == null, cancellationToken) ||
            await db.PayoutWithdrawals.Where(PayoutWithdrawals.OnItsWay).AnyAsync(w => w.StoreId == storeId, cancellationToken))
            return (RunOpenText, default);
        // To the microsecond the database keeps, so that the sweep's query and the check in C# agree on a
        // deposit first seen at that very moment.
        now = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);

        await db.Database.ExecuteSqlRawAsync(
            $"SELECT 1 FROM \"{Schema}\".\"SettlementPools\" WHERE \"StoreId\" = {{0}} ORDER BY \"Id\" FOR UPDATE", [storeId], cancellationToken);
        var pools = await db.SettlementPools.AsNoTracking().Where(p => p.StoreId == storeId).OrderBy(p => p.Id).ToListAsync(cancellationToken);
        var poolIds = pools.Select(p => p.Id).ToArray();
        var sums = await db.SettlementEntries.AsNoTracking().Where(e => poolIds.Contains(e.PoolId))
            .GroupBy(e => e.PoolId).Select(g => new { PoolId = g.Key, Sum = g.Sum(e => e.Amount) })
            .ToDictionaryAsync(x => x.PoolId, x => x.Sum, StringComparer.Ordinal, cancellationToken);

        var decision = new DecisionData
        {
            Id = AccountService.NewId(),
            StoreId = storeId,
            UserId = userId,
            At = now,
            Action = ResetLedgerAction,
            Note = note,
            Details = JsonConvert.SerializeObject(new
            {
                why,
                pauseId,
                previousLedgerStartAt = stored.Settlement.LedgerStartAt,
                ledgerStartAt = now,
                pools = pools.Select(p => new
                {
                    p.Id, p.AccountKey, p.Asset, p.Available, p.Reserved, p.Shortfall,
                    entries = sums.GetValueOrDefault(p.Id)
                })
            })
        };
        db.Decisions.Add(decision);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var pool in pools)
        {
            if (sums.GetValueOrDefault(pool.Id) is var sum and not 0m)
                await db.Database.ExecuteSqlRawAsync(AddEntry,
                    [pool.Id, nameof(SettlementEntryKind.Adjustment), -sum, null!, decision.Id, LedgerStartedAgainNote], cancellationToken);
        }
        await db.SettlementPools.Where(p => p.StoreId == storeId).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Available, 0m)
            .SetProperty(p => p.Reserved, 0m)
            .SetProperty(p => p.Shortfall, 0m)
            .SetProperty(p => p.PlanAfter, (DateTimeOffset?)null)
            .SetProperty(p => p.PlanNote, (string?)null)
            .SetProperty(p => p.FailedRuns, 0)
            .SetProperty(p => p.UpdatedAt, now), cancellationToken);
        await db.Deposits.Where(d => d.StoreId == storeId && d.SettlementCounted != null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.SettlementCounted, (decimal?)null), cancellationToken);
        var scope = SettlementPauseData.StoreScope(storeId);
        await db.SettlementPauses.Where(p => p.Scope == scope && p.Reason == SettlementPauseReason.LedgerMismatch && p.LiftedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.LiftedAt, now)
                .SetProperty(p => p.LiftedBy, userId), cancellationToken);
        return (null, now);
    }

    /// <summary>
    /// Makes the store's pools due now and wakes the worker: a limit or a switch that kept a pool from
    /// being planned, the store's or one an exchange or an account has of its own, may be different now.
    /// </summary>
    public async Task PlanStoreNowAsync(string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await PlanStoreNowAsync(db, storeId, cancellationToken);
        signal.Raise();
    }

    /// <summary>
    /// Makes the pools of a store due at once, inside the caller's transaction, when the store settles by
    /// itself: saving an exchange account does this as saving the settings does,
    /// because what kept a pool from being planned, a switch of the account, may be different now. Pools
    /// that wait after a failed run keep their time.
    /// </summary>
    internal static async Task PlanStoreNowAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken)
    {
        var settings = await SettlementSql.SettingsAsync(db, storeId, share: false, cancellationToken);
        if (settings.Enabled && settings.Trigger != SettlementTrigger.Manual)
            await db.Database.ExecuteSqlRawAsync(PlanStoreNow, [storeId], cancellationToken);
    }

    /// <summary>
    /// Brings to zero the pools of an exchange account in a store whose last account row with that key is
    /// being removed, inside the caller's transaction. One entry per pool that is
    /// not zero, with the note "account removed".
    /// </summary>
    internal static async Task ClosePoolsAsync(ExchangePayDbContext db, string storeId, string accountKey, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            $"SELECT 1 FROM \"{Schema}\".\"SettlementPools\" WHERE \"StoreId\" = {{0}} AND \"AccountKey\" = {{1}} ORDER BY \"Id\" FOR UPDATE",
            [storeId, accountKey], cancellationToken);
        var poolIds = await db.SettlementPools.AsNoTracking().Where(p => p.StoreId == storeId && p.AccountKey == accountKey)
            .Select(p => p.Id).ToArrayAsync(cancellationToken);
        if (poolIds.Length == 0)
            return;
        var sums = await db.SettlementEntries.AsNoTracking().Where(e => poolIds.Contains(e.PoolId))
            .GroupBy(e => e.PoolId).Select(g => new { PoolId = g.Key, Sum = g.Sum(e => e.Amount) })
            .ToListAsync(cancellationToken);
        foreach (var pool in sums.Where(s => s.Sum != 0m).OrderBy(s => s.PoolId, StringComparer.Ordinal))
            await db.Database.ExecuteSqlRawAsync(AddEntry,
                [pool.PoolId, nameof(SettlementEntryKind.Adjustment), -pool.Sum, null!, null!, AccountRemovedNote], cancellationToken);
        var now = await db.NowAsync(cancellationToken);
        await db.SettlementPools.Where(p => p.StoreId == storeId && p.AccountKey == accountKey).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Available, 0m)
            .SetProperty(p => p.Reserved, 0m)
            .SetProperty(p => p.Shortfall, 0m)
            .SetProperty(p => p.PlanAfter, (DateTimeOffset?)null)
            .SetProperty(p => p.PlanNote, (string?)null)
            .SetProperty(p => p.UpdatedAt, now), cancellationToken);
    }

    /// <summary>The note on the entries that close the pools of a removed account.</summary>
    public const string AccountRemovedNote = "account removed";
}
