using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What a person's decision came to.</summary>
public sealed record DecisionOutcome
{
    /// <summary>Why the decision was refused; null when it was written.</summary>
    public string? Refusal { get; init; }
    /// <summary>The row in ExchangePayDecisions, when the decision was written.</summary>
    public string? DecisionId { get; init; }
    /// <summary>StepHappened: the exchange cannot answer a lookup by this id, so the form takes the person's word.</summary>
    public bool NeedsWord { get; init; }
    /// <summary>
    /// StepDidNotHappen and StepFailedAtExchange: refused because the balance is lower than before the
    /// request. The second form shows both and takes the decision only with its box ticked.
    /// </summary>
    public bool NeedsBalanceBox { get; init; }
    /// <summary>
    /// StepHappened and PayoutHappened by an id: refused because the withdrawal the exchange lists under
    /// the id says something else than the request (<see cref="ListedWithdrawalCheck"/>). The second form
    /// shows the difference and takes the decision only with its box ticked.
    /// </summary>
    public bool NeedsDifferenceBox { get; init; }
    public decimal? BalanceBefore { get; init; }
    public decimal? BalanceNow { get; init; }
    /// <summary>With <see cref="NeedsBalanceBox"/>: what deposits put into the balance since the request, when they were read.</summary>
    public decimal? CreditedSince { get; init; }
    /// <summary>With <see cref="NeedsBalanceBox"/>: what was credited since the request could not be counted, so the balance shows nothing.</summary>
    public bool DepositsUncounted { get; init; }
    /// <summary>LiftPause: what the balance check found, when it was run.</summary>
    public AccountCheck? Check { get; init; }
    /// <summary>
    /// ApproveForward: the decision was written, but the transfer could no longer be sent and was cancelled
    /// in its place. The sentence that says why, for the page: it must not answer "approved" then.
    /// </summary>
    public string? Cancelled { get; init; }

    public bool Written => Refusal is null;

    internal static DecisionOutcome No(string why) => new() { Refusal = why };
    internal static DecisionOutcome Yes(string decisionId) => new() { DecisionId = decisionId };
}

/// <summary>The figures of a step a person gives when the exchange cannot be asked.</summary>
/// <param name="Sold">For a sale: what it sold, at most the step's amount.</param>
/// <param name="Received">For a sale: what it brought.</param>
/// <param name="Fee">For a sale: its fee, in <paramref name="FeeAsset"/>.</param>
public sealed record GivenFigures(decimal Sold = 0m, decimal Received = 0m, decimal Fee = 0m, string? FeeAsset = null);

/// <summary>
/// A person's decisions about settlement. Every
/// decision is one transaction: a row in ExchangePayDecisions and the change it stands for, guarded by the
/// state it expects and by the <c>UpdatedAt</c> of the row the person's form was made for. No decision
/// sends a request: where a request follows, the worker sends it under the rules for requests that move
/// money. Who may decide is the page's business; here each decision checks only that what it changes
/// belongs to the store it is taken for.
/// </summary>
public sealed class SettlementDecisions(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    MoneyRequests requests,
    SettlementBooking booking,
    SettlementChecks checks,
    SettlementSignal signal,
    ExchangeClientProvider clients,
    SettlementForwarding forwarding,
    AccountCatalogues catalogues,
    CreditedSince credited,
    TimeProvider time,
    ILogger<SettlementDecisions> logger)
{
    public const string SettleNowAction = "SettleNow";
    public const string PauseAction = "Pause";
    public const string ResumeAction = "Resume";
    public const string LiftPauseAction = "LiftPause";
    public const string RetryPoolAction = "RetryPool";
    public const string StepHappenedAction = "StepHappened";
    public const string StepDidNotHappenAction = "StepDidNotHappen";
    public const string StepFailedAtExchangeAction = "StepFailedAtExchange";
    public const string RetryTransferBackAction = "RetryTransferBack";
    public const string MovedByHandAction = "MovedByHand";
    public const string ShortfallWriteOffAction = "ShortfallWriteOff";
    public const string TakeOutOfPoolAction = "TakeOutOfPool";
    public const string ConfirmDestinationAction = "ConfirmDestination";
    public const string ReplaceDestinationAction = "ReplaceDestination";
    public const string ConfirmArrivalAction = "ConfirmArrival";
    public const string ApproveForwardAction = "ApproveForward";
    public const string DeclineForwardAction = "DeclineForward";

    public const string SwitchedOffText = "Settlement is switched off for this store.";
    public const string NothingToSettleText = "No pool of this store has anything to settle.";
    public const string AlreadyPausedText = "Settlement is already paused for this store.";
    public const string NotPausedText = "Settlement is not paused by a person for this store.";
    public const string PauseNotOpenText = "This pause has been lifted already.";
    public const string UseResumeText = "A pause a person set is ended with Resume.";
    public const string LedgerMismatchText = "This pause ends when a new ledger is started.";
    public const string NotThisStoreText = "This is not one of this store's.";
    public const string LookFirstText = "Tick the box to confirm that you looked at what happened.";
    public const string SameAccountFirstText = "Tick the box to confirm that the key belongs to the same account as before.";
    public const string CheckFailedText = "The balance check does not pass: {0}";
    public const string PoolChangedText = "The pool changed after this page was opened. Look at it again.";
    public const string RunChangedText = "The run changed after this page was opened. Look at it again.";
    public const string NotStoppedText = "The pool is not stopped after failed runs.";
    public const string NoShortfallText = "The pool has no shortfall.";
    public const string AmountText = "Give an amount above zero.";
    public const string NotThatMuchText = "The pool has {0} {1} available, less than {2}.";
    public const string NotOpenForStepText = "This decision is not open for this request now.";
    public const string IdTakenText = "This id already belongs to {0}.";
    /// <summary>What <see cref="IdTakenText"/> names when the other request is not this store's: its id is not this store's to see.</summary>
    public const string OtherStoresRequestText = "a request another store made with this exchange account";
    public const string NeedsWordText = "The exchange cannot look this request up by that id. Give its figures as the exchange's website shows them.";
    public const string AskFailedText = "The exchange could not be asked: {0}";
    public const string StillOpenText = "The exchange still shows this request as open.";
    public const string SaleDoesNotFitText = "The exchange reports {0} {1} sold by this order, more than the {2} of this request.";
    public const string WithdrawalDoesNotFitText = "The exchange reports {0} {1} for this withdrawal; this request is for {2} with a fee of {3}.";
    public const string FiguresText = "Give what was sold, above zero and at most {0}, what it brought and its fee, none below zero.";
    public const string NothingReceivedText = "Give what the sale brought, above zero. A sale that sold something brought something.";
    public const string ReceivedTooHighText = "{0} {1} is more than twice what {2} {3} were worth at the price of {4} read for this sale. Check the figures: what a person gives here is booked into the {1} pool.";
    /// <summary>How far above the price read for a sale a person's figure for its proceeds may be: a typing slip, not a price, is beyond it.</summary>
    public const decimal GivenProceedsFactor = 2m;
    public const string BalanceLowerText =
        "The balance is lower than before the request ({0} now, {1} before); it may have happened. Look at the history of the exchange.";
    /// <summary>{0} the balance now, {1} before the request, {2} what was credited since, {3} what the balance would be at least.</summary>
    public const string BalanceHiddenText =
        "The balance is not lower than before the request ({0} now, {1} before), but {2} was credited to the account since then: " +
        "without the request it would be {3} or more. It may have happened. Look at the history of the exchange.";
    public const string BalanceUnreadText = "The balance could not be read: {0}";
    /// <summary>{0} why not: what the exchange's read failed with, or <see cref="CreditedSince.UndatedText"/>.</summary>
    public const string DepositsUncountedText =
        "What was credited to the account since the request could not be counted ({0}), so the balance cannot show that " +
        "the request did not happen. Look at the history of the exchange.";
    public const string AccountGoneText = "The exchange account of this run no longer exists.";
    public const string NotOverTransferBackText = "The run does not wait for a person over a transfer back to the funding wallet.";
    public const string NotSentByPersonText = "A person settled this request as not sent.";
    public const string FailedByPersonText = "A person settled this request as failed at the exchange.";
    public const string DestinationNotReadText = "This address is not waiting to be confirmed.";
    public const string ProofAmountText = "Give the amount of the proof transfer: above zero.";
    public const string NotReplaceableText = "This address can be replaced only when it is suspended or a transfer to it is overdue.";
    public const string MainGoneText = "The main account of this address is no longer one of this store's.";
    public const string ArrivalNotOpenText = "This transfer's arrival is not awaited, or its withdrawal is not done.";
    public const string NotAwaitingApprovalText = "This transfer does not wait for approval.";
    public const string DeclinedText = "A person declined the transfer.";
    public const string NotApprovedText = "The transfer could not be approved and was cancelled: {0}";
    public const string LeftText = "Give how much left the account, the fee included: zero up to {0}.";
    public const string ClosedByPersonText = "A person closed this order as it was last seen; what it sells after this is not booked.";

    /// <summary>A step that has not been listed this long after it was taken can be settled by a person.</summary>
    public static readonly TimeSpan NotListedFor = TimeSpan.FromHours(1);
    /// <summary>A sale open this long can be closed as it was last seen.</summary>
    public static readonly TimeSpan SaleOpenFor = TimeSpan.FromMinutes(30);
    /// <summary>A withdrawal pending this long can be settled by a person.</summary>
    public static readonly TimeSpan WithdrawalPendingFor = TimeSpan.FromHours(24);

    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string AddPersonPause =
        $"INSERT INTO \"{Schema}\".\"SettlementPauses\" (\"Id\", \"Scope\", \"Reason\", \"Detail\", \"CreatedAt\", \"CreatedBy\") " +
        "VALUES ({0}, {1}, {2}, {3}, now(), {4}) ON CONFLICT (\"Scope\", \"Reason\") WHERE \"LiftedAt\" IS NULL DO NOTHING";
    internal static string IdLock(string holdKey) => "id|" + holdKey;
    private const string LockAccountRow = $"SELECT 1 AS \"Value\" FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = {{0}} FOR UPDATE";

    // ---- The store --------------------------------------------------------------------------------

    /// <summary>SettleNow: every pool of the store with something available is due at once, whatever the trigger.</summary>
    public async Task<DecisionOutcome> SettleNowAsync(string storeId, string userId, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        var outcome = await DecideAsync(storeId, userId, SettleNowAction, note, async (db, decision, now) =>
        {
            var settings = await SettlementSql.SettingsAsync(db, storeId, share: true, cancellationToken);
            if (!settings.Enabled)
                return SwitchedOffText;
            var due = await db.SettlementPools
                .Where(p => p.StoreId == storeId && p.Available > 0m && p.FailedRuns < SettlementRuns.FailedRunsToStop)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.PlanAfter, now), cancellationToken);
            if (due == 0)
                return NothingToSettleText;
            decision.Details = JsonConvert.SerializeObject(new { pools = due });
            return null;
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    /// <summary>Pause: a <c>ByPerson</c> pause of the store.</summary>
    public Task<DecisionOutcome> PauseAsync(string storeId, string userId, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        return DecideAsync(storeId, userId, PauseAction, note, async (db, decision, _) =>
        {
            var pauseId = AccountService.NewId();
            var added = await db.Database.ExecuteSqlRawAsync(AddPersonPause,
                [pauseId, SettlementPauseData.StoreScope(storeId), nameof(SettlementPauseReason.ByPerson), JsonConvert.SerializeObject(new { userId }), userId],
                cancellationToken);
            if (added == 0)
                return AlreadyPausedText;
            decision.Details = JsonConvert.SerializeObject(new { pauseId });
            return null;
        }, cancellationToken);
    }

    /// <summary>Resume: ends the store's <c>ByPerson</c> pause, and makes its pools due when the store settles by itself.</summary>
    public async Task<DecisionOutcome> ResumeAsync(string storeId, string userId, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        var scope = SettlementPauseData.StoreScope(storeId);
        var outcome = await DecideAsync(storeId, userId, ResumeAction, note, async (db, decision, now) =>
        {
            var pause = await db.SettlementPauses.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Scope == scope && p.Reason == SettlementPauseReason.ByPerson && p.LiftedAt == null, cancellationToken);
            if (pause is null || await LiftAsync(db, pause.Id, userId, now, cancellationToken) == 0)
                return NotPausedText;
            decision.Details = JsonConvert.SerializeObject(new { pauseId = pause.Id });
            await PlanAgainAsync(db, storeId, null, now, cancellationToken);
            return null;
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    /// <summary>
    /// LiftPause: ends a pause the plugin set on an exchange account the store uses. For
    /// <c>PriceFarOff</c> and <c>LateResult</c> the person confirms having looked; for
    /// <c>BalanceLowerThanLedger</c> and <c>KeyChanged</c> the balance check runs again and must pass, and
    /// <c>KeyChanged</c> needs the person's word that the key belongs to the same account.
    /// </summary>
    public async Task<DecisionOutcome> LiftPauseAsync(string storeId, string userId, string pauseId, bool looked = false, bool sameAccount = false,
        string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pauseId);
        SettlementPauseData? pause;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            pause = await db.SettlementPauses.AsNoTracking().FirstOrDefaultAsync(p => p.Id == pauseId, cancellationToken);
            if (pause is null || pause.LiftedAt is not null)
                return DecisionOutcome.No(PauseNotOpenText);
            if (pause.Reason == SettlementPauseReason.ByPerson)
                return DecisionOutcome.No(UseResumeText);
            if (pause.Reason == SettlementPauseReason.LedgerMismatch)
                return DecisionOutcome.No(LedgerMismatchText);
            if (SettlementPauseData.AccountKeyOf(pause.Scope) is not { } key || !await db.Accounts.AnyAsync(a => a.StoreId == storeId && a.AccountKey == key, cancellationToken))
                return DecisionOutcome.No(NotThisStoreText);
        }
        var accountKey = SettlementPauseData.AccountKeyOf(pause.Scope)!;
        switch (pause.Reason)
        {
            case SettlementPauseReason.PriceFarOff or SettlementPauseReason.LateResult when !looked:
                return DecisionOutcome.No(LookFirstText);
            case SettlementPauseReason.KeyChanged when !sameAccount:
                return DecisionOutcome.No(SameAccountFirstText);
        }
        AccountCheck? check = null;
        if (pause.Reason is SettlementPauseReason.BalanceLowerThanLedger or SettlementPauseReason.KeyChanged)
        {
            check = await checks.CheckAccountAsync(accountKey, hourly: false, cancellationToken);
            if (check is null || !check.Passed)
                return new DecisionOutcome { Refusal = string.Format(CultureInfo.InvariantCulture, CheckFailedText, Describe(check)), Check = check };
        }

        var outcome = await DecideAsync(storeId, userId, LiftPauseAction, note, async (db, decision, now) =>
        {
            if (await LiftAsync(db, pause.Id, userId, now, cancellationToken) == 0)
                return PauseNotOpenText;
            decision.AccountId = await db.Accounts.Where(a => a.StoreId == storeId && a.AccountKey == accountKey)
                .Select(a => a.Id).FirstOrDefaultAsync(cancellationToken);
            // The record is this store's: it keeps the detail of a pause that a row of this store raised, and
            // of another store's only that there was one.
            var ofAnotherStore = (await PauseDetails.OfOtherStoresAsync(db, storeId, [pause], cancellationToken)).Count > 0;
            decision.Details = JsonConvert.SerializeObject(new
            {
                pauseId = pause.Id, reason = pause.Reason.ToString(), detail = ofAnotherStore ? null : pause.Detail, ofAnotherStore, looked, sameAccount,
                check = check?.Assets.Select(a => new { asset = a.Asset, balance = a.Balance, claimed = a.Claimed })
            });
            var stores = await db.SettlementPools.Where(p => p.AccountKey == accountKey).Select(p => p.StoreId).Distinct().ToListAsync(cancellationToken);
            foreach (var store in stores.Order(StringComparer.Ordinal))
                await PlanAgainAsync(db, store, accountKey, now, cancellationToken);
            return null;
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome with { Check = check };
    }

    private static string Describe(AccountCheck? check) =>
        check is null ? "it could not be made." :
        check.Error ?? string.Join("; ", check.Assets.Where(a => a.Lower).Select(a =>
            $"{a.Asset}: the exchange shows {Digits.Plain(a.Balance)}, the ledger expects at least {Digits.Plain(a.Claimed)}"));

    private static Task<int> LiftAsync(ExchangePayDbContext db, string pauseId, string userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.SettlementPauses.Where(p => p.Id == pauseId && p.LiftedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.LiftedAt, now).SetProperty(p => p.LiftedBy, userId), cancellationToken);

    /// <summary>The store's pools of an account, or all its pools, are due at once when the store settles by itself.</summary>
    private static async Task PlanAgainAsync(ExchangePayDbContext db, string storeId, string? accountKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = await SettlementSql.SettingsAsync(db, storeId, share: false, cancellationToken);
        if (!settings.Enabled || settings.Trigger == SettlementTrigger.Manual)
            return;
        await db.SettlementPools
            .Where(p => p.StoreId == storeId && (accountKey == null || p.AccountKey == accountKey) && p.Available > 0m &&
                        p.FailedRuns < SettlementRuns.FailedRunsToStop)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.PlanAfter, now), cancellationToken);
    }

    // ---- Pools ------------------------------------------------------------------------------------

    /// <summary>RetryPool: a pool stopped after three failed runs in a row is planned again.</summary>
    public async Task<DecisionOutcome> RetryPoolAsync(string storeId, string userId, string poolId, DateTimeOffset seenUpdatedAt, string? note = null,
        CancellationToken cancellationToken = default)
    {
        var outcome = await PoolDecisionAsync(storeId, userId, poolId, seenUpdatedAt, RetryPoolAction, note, (db, pool, decision, now) =>
        {
            if (pool.FailedRuns < SettlementRuns.FailedRunsToStop)
                return Task.FromResult<string?>(NotStoppedText);
            decision.Details = JsonConvert.SerializeObject(new { failedRuns = pool.FailedRuns, planNote = pool.PlanNote });
            pool.FailedRuns = 0;
            pool.PlanAfter = now;
            pool.PlanNote = null;
            return Task.FromResult<string?>(null);
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    /// <summary>ShortfallWriteOff: the pool's shortfall is written off with an adjustment, and the pool owes nothing.</summary>
    public Task<DecisionOutcome> ShortfallWriteOffAsync(string storeId, string userId, string poolId, DateTimeOffset seenUpdatedAt, string? note = null,
        CancellationToken cancellationToken = default) =>
        PoolDecisionAsync(storeId, userId, poolId, seenUpdatedAt, ShortfallWriteOffAction, note, async (db, pool, decision, _) =>
        {
            if (pool.Shortfall <= 0m)
                return NoShortfallText;
            var shortfall = pool.Shortfall;
            decision.Details = JsonConvert.SerializeObject(new { shortfall });
            await SaveDecisionAsync(db, decision, cancellationToken);
            await db.Database.ExecuteSqlRawAsync(SettlementSql.AddDecisionEntry,
                [pool.Id, nameof(SettlementEntryKind.Adjustment), shortfall, decision.Id, "shortfall written off"], cancellationToken);
            pool.Shortfall = 0m;
            return null;
        }, cancellationToken);

    /// <summary>
    /// TakeOutOfPool: lowers what is available by an adjustment. It is how a person tells the ledger that
    /// the merchant moved funds at the exchange on purpose.
    /// </summary>
    public Task<DecisionOutcome> TakeOutOfPoolAsync(string storeId, string userId, string poolId, decimal amount, DateTimeOffset seenUpdatedAt,
        string? note = null, CancellationToken cancellationToken = default)
    {
        if (amount <= 0m)
            return Task.FromResult(DecisionOutcome.No(AmountText));
        return PoolDecisionAsync(storeId, userId, poolId, seenUpdatedAt, TakeOutOfPoolAction, note, async (db, pool, decision, _) =>
        {
            if (pool.Available < amount)
                return string.Format(CultureInfo.InvariantCulture, NotThatMuchText, Digits.Plain(pool.Available), pool.Asset, Digits.Plain(amount));
            decision.Details = JsonConvert.SerializeObject(new { amount, availableBefore = pool.Available });
            await SaveDecisionAsync(db, decision, cancellationToken);
            await db.Database.ExecuteSqlRawAsync(SettlementSql.AddDecisionEntry,
                [pool.Id, nameof(SettlementEntryKind.Adjustment), -amount, decision.Id, "taken out of the pool"], cancellationToken);
            pool.Available -= amount;
            return null;
        }, cancellationToken);
    }

    private async Task<DecisionOutcome> PoolDecisionAsync(string storeId, string userId, string poolId, DateTimeOffset seenUpdatedAt, string action,
        string? note, Func<ExchangePayDbContext, SettlementPoolData, DecisionData, DateTimeOffset, Task<string?>> change, CancellationToken cancellationToken)
    {
        Require(storeId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolId);
        return await DecideAsync(storeId, userId, action, note, async (db, decision, now) =>
        {
            var pool = (await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, poolId).ToListAsync(cancellationToken)).SingleOrDefault();
            if (pool is null || pool.StoreId != storeId)
                return NotThisStoreText;
            if (pool.UpdatedAt != seenUpdatedAt)
                return PoolChangedText;
            decision.PoolId = pool.Id;
            if (await change(db, pool, decision, now) is { } refusal)
                return refusal;
            pool.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    // ---- Runs that wait over a transfer back ----------------------------------------------------------

    /// <summary>RetryTransferBack: a new transfer from the trading wallet back to the funding wallet, planned for the worker to send.</summary>
    public Task<DecisionOutcome> RetryTransferBackAsync(string storeId, string userId, string runId, DateTimeOffset seenUpdatedAt, string? note = null,
        CancellationToken cancellationToken = default) =>
        TransferBackAsync(storeId, userId, runId, seenUpdatedAt, note, retry: true, cancellationToken);

    /// <summary>
    /// MovedByHand: the person's word that the funds are back in the funding wallet. No step is made; the run
    /// goes on as if the transfer back were done. Should the funds not be there, the next request that
    /// needs them finds the balance too low and stops the account.
    /// </summary>
    public Task<DecisionOutcome> MovedByHandAsync(string storeId, string userId, string runId, DateTimeOffset seenUpdatedAt, string? note = null,
        CancellationToken cancellationToken = default) =>
        TransferBackAsync(storeId, userId, runId, seenUpdatedAt, note, retry: false, cancellationToken);

    private async Task<DecisionOutcome> TransferBackAsync(string storeId, string userId, string runId, DateTimeOffset seenUpdatedAt, string? note,
        bool retry, CancellationToken cancellationToken)
    {
        Require(storeId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var clientId = retry ? await requests.NewClientIdAsync(cancellationToken) : null;
        var outcome = await DecideAsync(storeId, userId, retry ? RetryTransferBackAction : MovedByHandAction, note, async (db, decision, now) =>
        {
            var run = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockRun, runId).ToListAsync(cancellationToken)).SingleOrDefault();
            if (run is null || run.StoreId != storeId)
                return NotThisStoreText;
            if (run.FinishedAt is not null)
                return MoneyRequests.RunEndedDecisionText;
            if (run.UpdatedAt != seenUpdatedAt)
                return RunChangedText;
            var last = await db.SettlementSteps.Where(s => s.RunId == run.Id).OrderByDescending(s => s.Seq).FirstOrDefaultAsync(cancellationToken);
            if (run.State != SettlementRunState.NeedsPerson || last is not { Kind: SettlementStepKind.TransferToFunding } ||
                last.State is not (SettlementStepState.Failed or SettlementStepState.Refused or SettlementStepState.NotSent or SettlementStepState.Cancelled))
                return NotOverTransferBackText;
            decision.RunId = run.Id;
            decision.StepId = last.Id;
            decision.AccountId = run.AccountId;
            decision.PoolId = run.PoolId;
            SettlementStepData? step = null;
            if (retry)
            {
                if ((await db.Database.SqlQueryRaw<int>(LockAccountRow, run.AccountId).ToListAsync(cancellationToken)).Count == 0)
                    return AccountGoneText;
                step = new SettlementStepData
                {
                    Id = AccountService.NewId(),
                    RunId = run.Id,
                    Seq = last.Seq + 1,
                    Kind = SettlementStepKind.TransferToFunding,
                    ClientId = clientId!,
                    Asset = last.Asset,
                    Amount = last.Amount,
                    FromWallet = WalletKind.Trading,
                    ToWallet = WalletKind.Funding,
                    State = SettlementStepState.Planned,
                    NextLookupAt = now,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.SettlementSteps.Add(step);
            }
            decision.Details = JsonConvert.SerializeObject(new
            {
                stepId = last.Id, asset = last.Asset, amount = last.Amount, lastState = last.State.ToString(), reason = run.Reason, newStepId = step?.Id
            });
            run.State = SettlementRunState.Running;
            run.Reason = "";
            run.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    // ---- Transfers to the main account -------------------------------------------------

    /// <summary>
    /// ConfirmDestination: a person confirms the main account's address that was read (state <c>Read</c>)
    /// and the amount of the proof transfer. Refused, and the address suspended, when it is one that a
    /// receiving account was given. With no amount given, the default amount is taken;
    /// where no minimum is known the person must give one.
    /// </summary>
    public async Task<DecisionOutcome> ConfirmDestinationAsync(string storeId, string userId, string destinationId, decimal? proofAmount = null,
        string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationId);
        SettlementDestinationData? destination;
        decimal? amount = proofAmount;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            destination = await db.SettlementDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == destinationId && d.StoreId == storeId, cancellationToken);
            if (destination is null)
                return DecisionOutcome.No(NotThisStoreText);
            if (SettlementForwarding.StateOf(destination) != DestinationState.Read)
                return DecisionOutcome.No(DestinationNotReadText);
            if (amount is null)
            {
                bool Same(AssetNetwork n) => string.Equals(n.Asset, destination.Asset, StringComparison.OrdinalIgnoreCase) && n.NetworkId == destination.NetworkId;
                var senders = await db.Accounts.AsNoTracking()
                    .Where(a => a.StoreId == storeId && a.Role == AccountRole.Receive && a.MayWithdraw).Select(a => a.Id).ToListAsync(cancellationToken);
                var lists = await catalogues.OfAsync(db, senders.Append(destination.MainAccountId), cancellationToken);
                amount = SettlementForwarding.DefaultProofAmount(senders.SelectMany(id => lists[id]).Where(Same).ToList(),
                    lists[destination.MainAccountId].FirstOrDefault(Same));
            }
            if (amount is not > 0m)
                return DecisionOutcome.No(ProofAmountText);
            if (await SettlementForwarding.BelongsToReceiverAsync(db, destination.Address, destination.Memo, cancellationToken))
            {
                var now = await db.NowAsync(cancellationToken);
                await db.SettlementDestinations.Where(d => d.Id == destination.Id && d.SuspendedAt == null && d.ReplacedAt == null)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(d => d.SuspendedAt, now)
                        .SetProperty(d => d.SuspendedReason, SettlementForwarding.ReceiverAddressText), cancellationToken);
                logger.LogWarning("Destination {DestinationId} was suspended when it was to be confirmed: {Reason}", destination.Id, SettlementForwarding.ReceiverAddressText);
                return DecisionOutcome.No(SettlementForwarding.ReceiverAddressText);
            }
        }
        var outcome = await DecideAsync(storeId, userId, ConfirmDestinationAction, note, async (db, decision, now) =>
        {
            var confirmed = await db.SettlementDestinations
                .Where(d => d.Id == destinationId && d.ConfirmedAt == null && d.SuspendedAt == null && d.ReplacedAt == null)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(d => d.ConfirmedAt, now)
                    .SetProperty(d => d.ConfirmedBy, userId)
                    .SetProperty(d => d.ProofAmount, amount), cancellationToken);
            if (confirmed == 0)
                return DestinationNotReadText;
            decision.DestinationId = destinationId;
            decision.Details = JsonConvert.SerializeObject(new
            {
                destination.Asset, destination.NetworkId, destination.Address, destination.Memo, proofAmount = amount, given = proofAmount is not null
            });
            await PlanAgainAsync(db, storeId, null, now, cancellationToken);
            return null;
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    /// <summary>
    /// ReplaceDestination: a suspended address, or one a transfer to which is overdue, gives way to a new
    /// <c>Read</c> row from a fresh read of the main account; the old row stays as a record.
    /// Where a person confirms addresses the new row waits for that; elsewhere it is used at once.
    /// </summary>
    public async Task<DecisionOutcome> ReplaceDestinationAsync(string storeId, string userId, string destinationId, string? note = null,
        CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationId);
        SettlementDestinationData? old;
        AccountData? main;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            old = await db.SettlementDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == destinationId && d.StoreId == storeId, cancellationToken);
            if (old is null)
                return DecisionOutcome.No(NotThisStoreText);
            if (!await ReplaceableAsync(db, old, cancellationToken))
                return DecisionOutcome.No(NotReplaceableText);
            main = await db.Accounts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == old.MainAccountId && a.StoreId == storeId && a.Role == AccountRole.Main, cancellationToken);
            if (main is null)
                return DecisionOutcome.No(MainGoneText);
        }
        SettlementDestinationData fresh;
        try
        {
            fresh = await forwarding.ReadReplacementAsync(old, main, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Destination {DestinationId}: the main account's address could not be read for its replacement", old.Id);
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, SettlementForwarding.AddressReadFailedText, ErrorText.Describe(e)));
        }
        var outcome = await DecideAsync(storeId, userId, ReplaceDestinationAction, note, async (db, decision, now) =>
        {
            var locked = (await db.SettlementDestinations.FromSqlRaw(
                $"SELECT * FROM \"{Schema}\".\"SettlementDestinations\" WHERE \"Id\" = {{0}} FOR UPDATE", destinationId).ToListAsync(cancellationToken)).Single();
            if (!await ReplaceableAsync(db, locked, cancellationToken))
                return NotReplaceableText;
            locked.ReplacedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            fresh.ReadAt = now;
            db.SettlementDestinations.Add(fresh);
            await db.SaveChangesAsync(cancellationToken);
            decision.DestinationId = destinationId;
            decision.Details = JsonConvert.SerializeObject(new
            {
                newDestinationId = fresh.Id, oldAddress = old.Address, oldMemo = old.Memo, newAddress = fresh.Address, newMemo = fresh.Memo,
                suspendedReason = old.SuspendedReason
            });
            // Where no person confirms addresses the new one is used at once, so the pools are planned again.
            if (!(await SettlementSql.SettingsAsync(db, storeId, share: false, cancellationToken)).ConfirmsAddresses)
                await PlanAgainAsync(db, storeId, null, now, cancellationToken);
            return null;
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    private static async Task<bool> ReplaceableAsync(ExchangePayDbContext db, SettlementDestinationData destination, CancellationToken cancellationToken) =>
        destination.ReplacedAt is null &&
        (destination.SuspendedAt is not null ||
         await db.SettlementRuns.AnyAsync(r => r.DestinationId == destination.Id && r.ArrivalState == ArrivalState.Overdue, cancellationToken));

    /// <summary>Whether ConfirmArrival is open for a run: its arrival is awaited and its withdrawal is <c>Done</c>.</summary>
    public static bool ArrivalOpen(SettlementRunData run, SettlementStepData? withdrawal) =>
        run.Kind == SettlementRunKind.Forward && run.ArrivalState is ArrivalState.Waiting or ArrivalState.Overdue &&
        withdrawal is { Kind: SettlementStepKind.Withdraw, State: SettlementStepState.Done };

    /// <summary>ConfirmArrival: a person says the transfer arrived where no deposit could be matched; a proof makes its destination proven.</summary>
    public async Task<DecisionOutcome> ConfirmArrivalAsync(string storeId, string userId, string runId, DateTimeOffset seenUpdatedAt, string? note = null,
        CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var outcome = await DecideAsync(storeId, userId, ConfirmArrivalAction, note, async (db, decision, _) =>
        {
            var run = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockRun, runId).AsNoTracking().ToListAsync(cancellationToken)).SingleOrDefault();
            if (run is null || run.StoreId != storeId)
                return NotThisStoreText;
            if (run.UpdatedAt != seenUpdatedAt)
                return RunChangedText;
            var withdrawal = await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == runId && s.Kind == SettlementStepKind.Withdraw)
                .OrderByDescending(s => s.Seq).FirstOrDefaultAsync(cancellationToken);
            if (!ArrivalOpen(run, withdrawal))
                return ArrivalNotOpenText;
            if (!await SettlementArrivals.ArrivedAsync(db, runId, null, run.ExpectedArrival, cancellationToken))
                return ArrivalNotOpenText;
            decision.RunId = run.Id;
            decision.StepId = withdrawal!.Id;
            decision.AccountId = run.AccountId;
            decision.PoolId = run.PoolId;
            decision.DestinationId = run.DestinationId;
            decision.Details = JsonConvert.SerializeObject(new { run.IsProof, run.ExpectedArrival, arrival = run.ArrivalState.ToString(), withdrawal.TxId });
            return null;
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    /// <summary>
    /// ApproveForward: a transfer that waits for approval is <c>Ready</c>. Its network's stored fee and its
    /// destination are checked again first; where they no longer fit, the run is cancelled and its pool
    /// planned again.
    /// </summary>
    public async Task<DecisionOutcome> ApproveForwardAsync(string storeId, string userId, string runId, DateTimeOffset seenUpdatedAt, string? note = null,
        CancellationToken cancellationToken = default)
    {
        string? cancelled = null;
        var outcome = await AwaitingDecisionAsync(storeId, userId, runId, seenUpdatedAt, ApproveForwardAction, note, async (db, run, decision, now) =>
        {
            // The transaction may be run again: what an earlier try found counts for nothing.
            cancelled = null;
            if (await SettlementForwarding.WhyNotApprovedAsync(db, run, cancellationToken) is { } why)
            {
                var reason = string.Format(CultureInfo.InvariantCulture, NotApprovedText, why);
                await CancelAwaitingAsync(db, run, reason, planAgain: true, now, cancellationToken);
                decision.Details = JsonConvert.SerializeObject(new { approved = false, reason = why });
                cancelled = reason;
                return null;
            }
            run.State = SettlementRunState.Ready;
            run.ApprovedBy = decision.UserId;
            run.ApprovedAt = now;
            run.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            decision.Details = JsonConvert.SerializeObject(new { approved = true, run.Amount, fee = run.ReservedAmount - run.Amount, run.IsProof });
            return null;
        }, cancellationToken);
        // The decision is written either way. A person who approved has to be told when nothing will be sent.
        return outcome.Written && cancelled is not null ? outcome with { Cancelled = cancelled } : outcome;
    }

    /// <summary>DeclineForward: a transfer that waits for approval is cancelled and its reservation returns. The pool is planned again when it grows or on SettleNow.</summary>
    public Task<DecisionOutcome> DeclineForwardAsync(string storeId, string userId, string runId, DateTimeOffset seenUpdatedAt, string? note = null,
        CancellationToken cancellationToken = default) =>
        AwaitingDecisionAsync(storeId, userId, runId, seenUpdatedAt, DeclineForwardAction, note, async (db, run, decision, now) =>
        {
            await CancelAwaitingAsync(db, run, DeclinedText, planAgain: false, now, cancellationToken);
            decision.Details = JsonConvert.SerializeObject(new { run.Amount, fee = run.ReservedAmount - run.Amount, run.IsProof });
            return null;
        }, cancellationToken);

    private async Task<DecisionOutcome> AwaitingDecisionAsync(string storeId, string userId, string runId, DateTimeOffset seenUpdatedAt, string action,
        string? note, Func<ExchangePayDbContext, SettlementRunData, DecisionData, DateTimeOffset, Task<string?>> change, CancellationToken cancellationToken)
    {
        Require(storeId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var outcome = await DecideAsync(storeId, userId, action, note, async (db, decision, now) =>
        {
            var run = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockRun, runId).ToListAsync(cancellationToken)).SingleOrDefault();
            if (run is null || run.StoreId != storeId)
                return NotThisStoreText;
            if (run.UpdatedAt != seenUpdatedAt)
                return RunChangedText;
            if (run.Kind != SettlementRunKind.Forward || run.State != SettlementRunState.AwaitingApproval || run.FinishedAt is not null)
                return NotAwaitingApprovalText;
            decision.RunId = run.Id;
            decision.AccountId = run.AccountId;
            decision.PoolId = run.PoolId;
            decision.DestinationId = run.DestinationId;
            return await change(db, run, decision, now);
        }, cancellationToken);
        if (outcome.Written)
            signal.Raise();
        return outcome;
    }

    /// <summary>Ends a transfer that never started: its reservation returns, its proof is open again, its pool notes why.</summary>
    private static async Task CancelAwaitingAsync(ExchangePayDbContext db, SettlementRunData run, string reason, bool planAgain, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var pool = (await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, run.PoolId).AsNoTracking().ToListAsync(cancellationToken)).Single();
        var returned = Math.Min(run.ReservedAmount, pool.Reserved);
        if (returned > 0m)
            await db.Database.ExecuteSqlRawAsync(SettlementSql.ReturnReserved, [run.PoolId, returned], cancellationToken);
        run.ReservedAmount = 0m;
        run.State = SettlementRunState.Cancelled;
        run.Reason = reason;
        run.FinishedAt = now;
        run.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await SettlementForwarding.ClearProofAsync(db, run, cancellationToken);
        await db.SettlementPools.Where(p => p.Id == run.PoolId).ExecuteUpdateAsync(set => set
            .SetProperty(p => p.PlanAfter, planAgain ? now : null)
            .SetProperty(p => p.PlanNote, $"The last transfer ended cancelled: {reason}"), cancellationToken);
    }

    /// <summary>Whether a person may say how much a withdrawal took from the account: it has been taken, and not settled, for 24 hours.</summary>
    public static bool LeftOpen(SettlementStepData step, DateTimeOffset now) =>
        step is { Kind: SettlementStepKind.Withdraw, State: SettlementStepState.Accepted or SettlementStepState.Unknown, RequestedAt: { } at } &&
        now >= at + WithdrawalPendingFor;

    /// <summary>
    /// StepHappened for a withdrawal to the main account that has been taken for 24 hours and that the
    /// exchange lists in a state the plugin cannot read: the person types how much left the
    /// account, the fee included, from zero up to its amount plus the planned fee. Zero is
    /// StepFailedAtExchange, with its balance check; anything else ends the step <c>Done</c> with one
    /// <c>ForwardOut</c> of that figure, "figures given by {user}", and the rest of the reservation returns.
    /// </summary>
    public async Task<DecisionOutcome> WithdrawalLeftAsync(string storeId, string userId, string stepId, DateTimeOffset seenUpdatedAt, decimal left,
        bool balanceLowerSeen = false, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        if (left == 0m)
            return await StepFailedAtExchangeAsync(storeId, userId, stepId, seenUpdatedAt, balanceLowerSeen, note, cancellationToken);
        var read = await ReadStepAsync(storeId, stepId, seenUpdatedAt, LeftOpen, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var (step, run) = (read.Step!, read.Run!);
        var most = step.Amount + (step.PlannedFee ?? 0m);
        if (left < 0m || left > most)
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, LeftText, Digits.Plain(most)));
        var answer = new MoneyRequests.Answer
        {
            State = SettlementStepState.Done, Received = left, RawStatus = SettlementBooking.LeftByPersonStatus
        };
        var decision = NewDecision(storeId, userId, StepHappenedAction, note, step, run, new
        {
            by = "amountLeft", left, step.ExternalId, step.RawStatus, step.Fee, step.TxId
        });
        decision.DestinationId = run.DestinationId;
        return await DecideStepAsync(step, seenUpdatedAt, decision, answer, LeftOpen, null, givenBy: userId, cancellationToken);
    }

    // ---- Steps -------------------------------------------------------------------------------------

    /// <summary>Whether StepHappened is open for a step now.</summary>
    public static bool HappenedOpen(SettlementStepData step, DateTimeOffset now) =>
        step.RequestedAt is { } at &&
        ((step.State == SettlementStepState.Unknown && now >= at + MoneyRequests.UnknownNeedsPersonAfter) ||
         (step.State == SettlementStepState.Accepted && step.AbsentSeenAt is { } absent && now >= absent + NotListedFor) ||
         (step.State == SettlementStepState.Accepted && step.Kind == SettlementStepKind.Sell && now >= at + SaleOpenFor) ||
         (step.State == SettlementStepState.Accepted && step.Kind == SettlementStepKind.Withdraw && now >= at + WithdrawalPendingFor));

    /// <summary>Whether CloseOpenSale is open for a step now: a sale accepted for 30 minutes.</summary>
    public static bool CloseSaleOpen(SettlementStepData step, DateTimeOffset now) =>
        step is { Kind: SettlementStepKind.Sell, State: SettlementStepState.Accepted, RequestedAt: { } at } && now >= at + SaleOpenFor;

    /// <summary>Whether StepDidNotHappen is open for a step now.</summary>
    public static bool DidNotHappenOpen(SettlementStepData step, DateTimeOffset now) =>
        step is { State: SettlementStepState.Unknown, RequestedAt: { } at } && now >= at + MoneyRequests.UnknownNeedsPersonAfter;

    /// <summary>Whether StepFailedAtExchange is open for a step now.</summary>
    public static bool FailedAtExchangeOpen(SettlementStepData step, DateTimeOffset now) =>
        step is { State: SettlementStepState.Accepted, RequestedAt: { } at } &&
        ((step.AbsentSeenAt is { } absent && now >= absent + NotListedFor) ||
         (step.Kind == SettlementStepKind.Withdraw && now >= at + WithdrawalPendingFor));

    /// <summary>
    /// StepHappened: the person gives the exchange's own id of the request; the exchange is asked by that id,
    /// and its answer settles the step as <c>Accepted</c>, <c>Done</c> or <c>Failed</c>. Refused when the id
    /// belongs to another request of the same exchange account, or when what the exchange reports does not
    /// fit the step. When the exchange cannot answer by that id, <see cref="DecisionOutcome.NeedsWord"/> is set
    /// and <see cref="StepHappenedByWordAsync"/> takes the person's figures. A withdrawal the exchange lists
    /// under the id is also held against the step (<see cref="ListedWithdrawalCheck"/>): the withdrawal of
    /// another request of this server is refused, and any other difference sets
    /// <see cref="DecisionOutcome.NeedsDifferenceBox"/> until the person has seen it (<paramref name="differenceSeen"/>).
    /// </summary>
    public async Task<DecisionOutcome> StepHappenedAsync(string storeId, string userId, string stepId, DateTimeOffset seenUpdatedAt, string externalId,
        bool differenceSeen = false, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        if (DecisionText.WhyNotId(externalId, out externalId) is { } noId)
            return DecisionOutcome.No(noId);
        var read = await ReadStepAsync(storeId, stepId, seenUpdatedAt, HappenedOpen, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var (step, run, account) = (read.Step!, read.Run!, read.Account!);

        var asked = await AskByIdAsync(account, step, run, externalId, cancellationToken);
        if (asked.Error is not null)
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, AskFailedText, asked.Error));
        if (asked.Answer is not { State: not SettlementStepState.Unknown } answer)
            return new DecisionOutcome { Refusal = NeedsWordText, NeedsWord = true };
        if (answer.State == SettlementStepState.Accepted && step.State == SettlementStepState.Accepted)
            return DecisionOutcome.No(StillOpenText);
        if (Misfit(step, answer, asked.Amount) is { } misfit)
            return DecisionOutcome.No(misfit);

        answer = answer with { ExternalId = externalId, Error = null };
        var listed = step.Kind == SettlementStepKind.Withdraw ? asked.Listed : null;
        var difference = ListedWithdrawalCheck.Describe(listed, step.Asset, step.Address, step.Memo, step.ClientId);
        var decision = NewDecision(storeId, userId, StepHappenedAction, note, step, run, new
        {
            by = "id", externalId, state = answer.State.ToString(), answer.Sold, answer.Received, answer.Fee, answer.FeeAsset, answer.RawStatus, amount = asked.Amount,
            // What the exchange's entry says against the step and the person saw before deciding.
            differs = difference?.Kind.ToString(), differenceSeen = difference is not null && differenceSeen
        });
        var needsBox = false;
        var outcome = await DecideStepAsync(step, seenUpdatedAt, decision, answer, HappenedOpen, externalId, givenBy: null, cancellationToken,
            async (db, locked, lockedRun) =>
            {
                if (await ListedWithdrawalCheck.MadeByOtherAsync(db, lockedRun.StoreId, locked.ClientId, listed?.ClientId, null, lockedRun.Id,
                        cancellationToken) is { } other)
                    return other;
                if (difference is null || differenceSeen)
                    return null;
                needsBox = true;
                return difference.Text;
            });
        return needsBox ? outcome with { NeedsDifferenceBox = true } : outcome;
    }

    /// <summary>
    /// StepHappened on the person's word, when the exchange cannot answer a lookup by the id (asked again
    /// here): a transfer is <c>Done</c> for the step's amount; a sale takes what was sold, what it brought and
    /// its fee (sold at most the step's amount; what it brought above zero and at most twice its worth at the
    /// price read for the sale); a withdrawal is <c>Done</c> for its amount and planned fee.
    /// The entries carry "figures given by {user}".
    /// </summary>
    public async Task<DecisionOutcome> StepHappenedByWordAsync(string storeId, string userId, string stepId, DateTimeOffset seenUpdatedAt,
        string externalId, GivenFigures? figures = null, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        if (DecisionText.WhyNotId(externalId, out externalId) is { } noId)
            return DecisionOutcome.No(noId);
        var read = await ReadStepAsync(storeId, stepId, seenUpdatedAt, HappenedOpen, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var (step, run, account) = (read.Step!, read.Run!, read.Account!);
        var asked = await AskByIdAsync(account, step, run, externalId, cancellationToken);
        if (asked.Error is not null)
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, AskFailedText, asked.Error));
        if (asked.Answer is { State: not SettlementStepState.Unknown })
            return DecisionOutcome.No("The exchange can look this request up by that id. Use it.");

        MoneyRequests.Answer answer;
        switch (step.Kind)
        {
            case SettlementStepKind.Sell:
                figures ??= new GivenFigures();
                if (figures.Sold <= 0m || figures.Sold > step.Amount || figures.Received < 0m || figures.Fee < 0m ||
                    (figures.Fee > 0m && string.IsNullOrWhiteSpace(figures.FeeAsset)))
                    return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, FiguresText, Digits.Plain(step.Amount)));
                // The code is kept on the request and looked up among the store's pools. Without a fee it is
                // not kept, so it is not asked for either.
                string? feeAsset = null;
                if (figures.Fee > 0m && !DecisionText.TryAsset(figures.FeeAsset, out feeAsset))
                    return DecisionOutcome.No(DecisionText.FeeAssetText);
                // What a person gives is credited to the target pool as it stands. Nothing checks it against
                // the exchange, so a blank field or a slipped decimal point must not pass as a figure.
                if (figures.Received == 0m)
                    return DecisionOutcome.No(NothingReceivedText);
                if ((step.PriceBeforeSend ?? run.PlannedPrice) is > 0m and var price &&
                    figures.Received > figures.Sold * price * GivenProceedsFactor)
                    return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, ReceivedTooHighText,
                        Digits.Plain(figures.Received), run.TargetAsset, Digits.Plain(figures.Sold), run.Asset, Digits.Plain(price)));
                answer = new MoneyRequests.Answer
                {
                    State = SettlementStepState.Done, Sold = figures.Sold, Received = figures.Received,
                    Fee = figures.Fee > 0m ? figures.Fee : null, FeeAsset = figures.Fee > 0m ? feeAsset : null
                };
                break;
            case SettlementStepKind.Withdraw:
                answer = new MoneyRequests.Answer { State = SettlementStepState.Done, Received = step.Amount, Fee = step.PlannedFee };
                break;
            default:
                answer = new MoneyRequests.Answer { State = SettlementStepState.Done };
                break;
        }
        answer = answer with { ExternalId = externalId, RawStatus = "figures given by a person" };
        var decision = NewDecision(storeId, userId, StepHappenedAction, note, step, run, new
        {
            by = "word", externalId, answer.Sold, answer.Received, answer.Fee, answer.FeeAsset
        });
        return await DecideStepAsync(step, seenUpdatedAt, decision, answer, HappenedOpen, externalId, givenBy: userId, cancellationToken);
    }

    /// <summary>
    /// StepHappened without an id, for a sale <c>Accepted</c> for 30 minutes: it is closed with what the last
    /// lookup reported, <c>Done</c>, or <c>Failed</c> when nothing was sold. What it sells after this is not booked.
    /// </summary>
    public async Task<DecisionOutcome> CloseOpenSaleAsync(string storeId, string userId, string stepId, DateTimeOffset seenUpdatedAt,
        string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId);
        var read = await ReadStepAsync(storeId, stepId, seenUpdatedAt, CloseSaleOpen, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var (step, run) = (read.Step!, read.Run!);
        var answer = new MoneyRequests.Answer
        {
            State = step.Sold is > 0m ? SettlementStepState.Done : SettlementStepState.Failed,
            Error = ClosedByPersonText
        };
        var decision = NewDecision(storeId, userId, StepHappenedAction, note, step, run, new
        {
            by = "lastLookup", step.ExternalId, step.Sold, step.Received, step.Fee, step.FeeAsset, step.RawStatus
        });
        return await DecideStepAsync(step, seenUpdatedAt, decision, answer, CloseSaleOpen, null, givenBy: null, cancellationToken);
    }

    /// <summary>
    /// StepDidNotHappen: an <c>Unknown</c> step is <c>NotSent</c>, and the run goes on as for that. Refused while
    /// the balance of the wallet the step took from is lower than before it was sent, unless the person
    /// ticked the box that says they looked and the request is not there (<paramref name="balanceLowerSeen"/>).
    /// The step is still looked up as any step settled as not sent.
    /// </summary>
    public Task<DecisionOutcome> StepDidNotHappenAsync(string storeId, string userId, string stepId, DateTimeOffset seenUpdatedAt,
        bool balanceLowerSeen = false, string? note = null, CancellationToken cancellationToken = default) =>
        StepWentNowhereAsync(storeId, userId, stepId, seenUpdatedAt, balanceLowerSeen, note, StepDidNotHappenAction, DidNotHappenOpen,
            new MoneyRequests.Answer { State = SettlementStepState.NotSent, Error = NotSentByPersonText }, cancellationToken);

    /// <summary>StepFailedAtExchange: an <c>Accepted</c> step the exchange has not listed for an hour is <c>Failed</c>, with the same balance check.</summary>
    public Task<DecisionOutcome> StepFailedAtExchangeAsync(string storeId, string userId, string stepId, DateTimeOffset seenUpdatedAt,
        bool balanceLowerSeen = false, string? note = null, CancellationToken cancellationToken = default) =>
        StepWentNowhereAsync(storeId, userId, stepId, seenUpdatedAt, balanceLowerSeen, note, StepFailedAtExchangeAction, FailedAtExchangeOpen,
            new MoneyRequests.Answer { State = SettlementStepState.Failed, Error = FailedByPersonText }, cancellationToken);

    private async Task<DecisionOutcome> StepWentNowhereAsync(string storeId, string userId, string stepId, DateTimeOffset seenUpdatedAt,
        bool balanceLowerSeen, string? note, string action, Func<SettlementStepData, DateTimeOffset, bool> open, MoneyRequests.Answer answer,
        CancellationToken cancellationToken)
    {
        Require(storeId, userId);
        var read = await ReadStepAsync(storeId, stepId, seenUpdatedAt, open, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var (step, run, account) = (read.Step!, read.Run!, read.Account!);
        decimal balance;
        bool depositsReachWallet;
        try
        {
            var client = clients.GetClient(account);
            depositsReachWallet = MoneyRequests.DepositsReachWallet(client, step);
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            balance = await MoneyRequests.ReadBalanceAsync(client, step, linked.Token);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Step {StepId}: the balance could not be read for a person's decision.", step.Id);
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, BalanceUnreadText, ErrorText.Describe(e)));
        }
        var reading = await credited.JudgeForPersonAsync(run.AccountKey, step.Asset, step.BalanceBefore, step.BalanceBeforeAt, balance,
            depositsReachWallet, $"Step {step.Id}", cancellationToken);
        if (reading.Objects && !balanceLowerSeen)
            return BalanceRefusal(reading);
        var decision = NewDecision(storeId, userId, action, note, step, run, BalanceDetails(reading, balanceLowerSeen));
        return await DecideStepAsync(step, seenUpdatedAt, decision, answer, open, null, givenBy: null, cancellationToken);
    }

    /// <summary>
    /// What a person reads when the balance does not show that a request left nothing behind: the form
    /// comes back with the figures and takes the decision only with its box ticked.
    /// </summary>
    internal static DecisionOutcome BalanceRefusal(BalanceReading reading) => new()
    {
        Refusal = reading.Uncounted is { } why
            ? string.Format(CultureInfo.InvariantCulture, DepositsUncountedText, why)
            : reading is { Hidden: true, Before: { } before, Credited: { } since, Expected: { } expected }
                ? string.Format(CultureInfo.InvariantCulture, BalanceHiddenText, Digits.Plain(reading.Now), Digits.Plain(before),
                    Digits.Plain(since), Digits.Plain(expected))
                : string.Format(CultureInfo.InvariantCulture, BalanceLowerText, Digits.Plain(reading.Now),
                    reading.Before is { } known ? Digits.Plain(known) : "not read"),
        NeedsBalanceBox = true, BalanceBefore = reading.Before, BalanceNow = reading.Now, CreditedSince = reading.Credited,
        DepositsUncounted = reading.Uncounted is not null
    };

    /// <summary>What a decision that nothing left the account keeps of the balance it was taken against.</summary>
    internal static object BalanceDetails(BalanceReading reading, bool balanceLowerSeen) => new
    {
        balanceBefore = reading.Before, balanceNow = reading.Now, creditedSince = reading.Credited, depositsUncounted = reading.Uncounted,
        balanceLowerSeen = reading.Objects && balanceLowerSeen
    };

    private sealed record StepRead(string? Refusal, SettlementStepData? Step, SettlementRunData? Run, AccountData? Account);

    /// <summary>The step, its run and its account, when the step is the store's, unchanged and the decision is open for it.</summary>
    private async Task<StepRead> ReadStepAsync(string storeId, string stepId, DateTimeOffset seenUpdatedAt, Func<SettlementStepData, DateTimeOffset, bool> open,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var step = await db.SettlementSteps.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stepId, cancellationToken);
        var run = step is null ? null : await db.SettlementRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == step.RunId, cancellationToken);
        if (step is null || run is null || run.StoreId != storeId)
            return new StepRead(NotThisStoreText, null, null, null);
        if (run.FinishedAt is not null)
            return new StepRead(MoneyRequests.RunEndedDecisionText, null, null, null);
        if (step.UpdatedAt != seenUpdatedAt)
            return new StepRead(MoneyRequests.StepChangedText, null, null, null);
        if (!open(step, await db.NowAsync(cancellationToken)))
            return new StepRead(NotOpenForStepText, null, null, null);
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == run.AccountId, cancellationToken);
        if (account is null)
            return new StepRead(AccountGoneText, null, null, null);
        return new StepRead(null, step, run, account);
    }

    private sealed record Asked(MoneyRequests.Answer? Answer, decimal? Amount, string? Error, WithdrawalStatus? Listed = null);

    /// <summary>
    /// Asks the exchange about a step by the id a person gave. No answer and no error: the exchange cannot
    /// answer by that id (it has no such lookup, lists nothing, or its adapter says that it cannot tell).
    /// An exchange that did not answer at all is an error, and nothing is taken on a person's word then.
    /// </summary>
    private async Task<Asked> AskByIdAsync(AccountData account, SettlementStepData step, SettlementRunData run, string externalId,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = clients.GetClient(account);
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            switch (step.Kind)
            {
                case SettlementStepKind.Sell:
                    var market = new SpotMarket
                    {
                        Symbol = step.Market ?? throw new InvalidOperationException("A sale step has no market."),
                        Base = step.Asset,
                        Quote = run.TargetAsset ?? throw new InvalidOperationException("A sale run has no target asset.")
                    };
                    return await client.GetOrderAsync(market, externalId, step.ClientId, linked.Token) is { } order
                        ? new Asked(MoneyRequests.FromOrder(order, unknownIsAccepted: true), null, null)
                        : new Asked(null, null, null);
                case SettlementStepKind.Withdraw:
                    return await client.GetWithdrawalAsync(externalId, step.ClientId, step.Asset, linked.Token) is { } withdrawal
                        ? new Asked(MoneyRequests.FromWithdrawalStatus(withdrawal), withdrawal.Amount, null, withdrawal)
                        : new Asked(null, null, null);
                default:
                    return await client.GetTransferAsync(externalId, step.ClientId, step.Asset, linked.Token) is { } transfer
                        ? new Asked(MoneyRequests.FromTransfer(transfer, unknownIsAccepted: true), null, null)
                        : new Asked(null, null, null);
            }
        }
        catch (NotSupportedException)
        {
            return new Asked(null, null, null);
        }
        catch (ExchangeApiException e) when (e is { OutcomeUnknown: true, HttpStatus: null })
        {
            // The adapter read an answer and says that it cannot tell by this id. An answer that never
            // came (a server error, a body that could not be read) is not that: it carries its HTTP
            // status and falls through to the error below, so that the person asks again and is not
            // led to give figures for a request the exchange can look up a minute later.
            return new Asked(null, null, null);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Step {StepId}: the exchange could not be asked about the id a person gave.", step.Id);
            return new Asked(null, null, ErrorText.Describe(e));
        }
    }

    /// <summary>Why what the exchange reports does not fit the step, or null.</summary>
    private static string? Misfit(SettlementStepData step, MoneyRequests.Answer answer, decimal? amount)
    {
        if (step.Kind == SettlementStepKind.Sell && answer.Sold is { } sold && sold > step.Amount)
            return string.Format(CultureInfo.InvariantCulture, SaleDoesNotFitText, Digits.Plain(sold), step.Asset, Digits.Plain(step.Amount));
        if (step.Kind == SettlementStepKind.Withdraw && amount is { } reported)
        {
            var fee = step.PlannedFee ?? 0m;
            if (reported < step.Amount - fee || reported > step.Amount + fee)
                return string.Format(CultureInfo.InvariantCulture, WithdrawalDoesNotFitText, Digits.Plain(reported), step.Asset,
                    Digits.Plain(step.Amount), Digits.Plain(fee));
        }
        return null;
    }

    /// <summary>The kinds of request an id of the exchange is unique among, for one exchange account.</summary>
    private static SettlementStepKind[] SameKind(SettlementStepKind kind) => kind switch
    {
        SettlementStepKind.Sell => [SettlementStepKind.Sell],
        SettlementStepKind.Withdraw => [SettlementStepKind.Withdraw],
        _ => [SettlementStepKind.TransferToTrading, SettlementStepKind.TransferToFunding]
    };

    /// <summary>
    /// Why the id a person gave may not be this step's, or null: under a lock on the hold key, it must be no
    /// other request's of its kind at the same exchange account, among the steps and, for a withdrawal,
    /// among the payout withdrawals. "The same exchange account" is the hold key, as the lock says: an
    /// exchange that reports no account id gives two API keys of one account two account keys, and the id
    /// of a sale made with one key must not settle a step of the other. Another store's request is not named.
    /// </summary>
    internal static async Task<string?> IdTakenAsync(ExchangePayDbContext db, SettlementStepData locked, SettlementRunData run, string externalId,
        CancellationToken cancellationToken)
    {
        await NamedLocks.TakeAsync(db, IdLock(run.HoldKey), cancellationToken);
        var kinds = SameKind(locked.Kind);
        var other = await (
            from s in db.SettlementSteps.AsNoTracking()
            join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
            where r.HoldKey == run.HoldKey && s.Id != locked.Id && s.ExternalId == externalId && kinds.Contains(s.Kind)
            orderby r.StoreId == run.StoreId descending
            select new { r.Id, r.StoreId }).FirstOrDefaultAsync(cancellationToken);
        if (other is not null)
            return string.Format(CultureInfo.InvariantCulture, IdTakenText, other.StoreId == run.StoreId ? $"run {other.Id}" : OtherStoresRequestText);
        if (locked.Kind == SettlementStepKind.Withdraw &&
            await db.PayoutWithdrawals.AsNoTracking().Where(w => w.HoldKey == run.HoldKey && w.ExternalId == externalId)
                .OrderByDescending(w => w.StoreId == run.StoreId)
                .Select(w => new { w.PayoutId, w.StoreId }).FirstOrDefaultAsync(cancellationToken) is { } payout)
            return string.Format(CultureInfo.InvariantCulture, IdTakenText, payout.StoreId == run.StoreId ? $"payout {payout.PayoutId}" : OtherStoresRequestText);
        return null;
    }

    /// <param name="alsoCheck">A last reason to refuse an id, asked after the id was found to be no other request's.</param>
    private async Task<DecisionOutcome> DecideStepAsync(SettlementStepData step, DateTimeOffset seenUpdatedAt, DecisionData decision,
        MoneyRequests.Answer answer, Func<SettlementStepData, DateTimeOffset, bool> open, string? externalId, string? givenBy,
        CancellationToken cancellationToken, Func<ExchangePayDbContext, SettlementStepData, SettlementRunData, Task<string?>>? alsoCheck = null)
    {
        var refusal = await requests.DecideStepAsync(step.Id, seenUpdatedAt, decision, answer,
            async (db, locked, run, now) =>
            {
                if (!open(locked, now))
                    return NotOpenForStepText;
                if (externalId is null)
                    return null;
                if (await IdTakenAsync(db, locked, run, externalId, cancellationToken) is { } taken)
                    return taken;
                return alsoCheck is null ? null : await alsoCheck(db, locked, run);
            },
            (db, run, locked) => booking.BookAsync(db, run, locked, decision.Id, givenBy, CancellationToken.None),
            cancellationToken);
        if (refusal is not null)
            return DecisionOutcome.No(refusal);
        signal.Raise();
        return DecisionOutcome.Yes(decision.Id);
    }

    private static DecisionData NewDecision(string storeId, string userId, string action, string? note, SettlementStepData step, SettlementRunData run,
        object details) => new()
    {
        Id = AccountService.NewId(),
        StoreId = storeId,
        UserId = userId,
        Action = action,
        RunId = run.Id,
        StepId = step.Id,
        AccountId = run.AccountId,
        PoolId = run.PoolId,
        Note = DecisionText.Note(note),
        Details = JsonConvert.SerializeObject(details)
    };

    // ---- One transaction per decision ----------------------------------------------------------------

    private static void Require(string storeId, string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
    }

    private static async Task SaveDecisionAsync(ExchangePayDbContext db, DecisionData decision, CancellationToken cancellationToken)
    {
        if (db.Entry(decision).State == EntityState.Detached)
            db.Decisions.Add(decision);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Runs one decision in one transaction: <paramref name="change"/> writes what the decision stands for,
    /// or says why it may not be taken; the decision's row is written with it.
    /// </summary>
    private async Task<DecisionOutcome> DecideAsync(string storeId, string userId, string action, string? note,
        Func<ExchangePayDbContext, DecisionData, DateTimeOffset, Task<string?>> change, CancellationToken cancellationToken)
    {
        var decisionId = AccountService.NewId();
        var refusal = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            var now = await db.NowAsync(cancellationToken);
            var decision = new DecisionData
            {
                Id = decisionId, StoreId = storeId, UserId = userId, At = now, Action = action, Note = DecisionText.Note(note)
            };
            if (await change(db, decision, now) is { } no)
                return no;
            await SaveDecisionAsync(db, decision, cancellationToken);
            return null;
        }, cancellationToken);
        if (refusal is not null)
            return DecisionOutcome.No(refusal);
        logger.LogInformation("Store {StoreId}: {Action} by {UserId}", storeId, action, userId);
        return DecisionOutcome.Yes(decisionId);
    }
}
