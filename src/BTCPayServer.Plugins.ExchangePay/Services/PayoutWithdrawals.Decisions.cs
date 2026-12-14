using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Answer = BTCPayServer.Plugins.ExchangePay.Services.MoneyRequests.Answer;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// A person's decisions about the withdrawal of a payout. Every
/// decision is one transaction under the payout's lock: a row in ExchangePayDecisions and the change it
/// stands for, guarded by the state the decision is open for and by the <c>UpdatedAt</c> the person's form
/// was made for. No decision sends anything. Who may decide is the page's business; here each decision
/// checks only that the withdrawal belongs to the store it is taken for.
/// </summary>
public sealed partial class PayoutWithdrawals
{
    public const string HappenedAction = "PayoutHappened";
    public const string DidNotHappenAction = "PayoutDidNotHappen";
    public const string FailedAtExchangeAction = "PayoutFailedAtExchange";
    public const string TakeBackAction = "PayoutTakeBack";
    public const string NotedAction = "PayoutNoted";

    public const string RowChangedText = "The withdrawal changed after this page was opened. Look at it again.";
    public const string NotOpenText = "This decision is not open for this withdrawal now.";
    public const string AlreadySentText = "This withdrawal has already been sent.";
    public const string TakenBackByPersonText = "A person took this withdrawal back before it was sent.";
    public const string NotSentByPersonText = "A person settled this withdrawal as not sent.";
    public const string FailedByPersonText = "A person settled this withdrawal as failed at the exchange.";
    public const string ReportedFailedText = "The exchange reports this withdrawal as failed.";
    public const string UseIdText = "The exchange can look this withdrawal up by that id. Use it.";
    public const string NothingToNoteText = "There is nothing to note for this withdrawal.";
    public const string GivenByPersonStatus = "figures given by a person";
    /// <summary>What the form of <c>PayoutDidNotHappen</c> says; {0} is the exchange.</summary>
    public const string DidNotHappenWarningText =
        "If the withdrawal did happen and you send this payout again, the recipient is paid twice. Look at the withdrawal history of {0} first.";
    /// <summary>{0} the exchange, {1} what left the account, {2} the amount, {3} the asset.</summary>
    public const string PartSentText =
        "{0} sent only a part of this payout: {1} of {2} {3}. The payout is closed so that it cannot be sent again in full. " +
        "What the recipient is still owed is yours to send.";
    public const string CompletedButFailedText = "BTCPay says completed; the withdrawal failed.";
    /// <summary>{0} the exchange account.</summary>
    public const string PaidButCancelledText = "Paid from {0}, cancelled in BTCPay.";
    /// <summary>{0} the fee the exchange reports, {1} the confirmed fee, {2} the asset.</summary>
    public const string FeeDifferenceText =
        "The exchange took a fee of {0} {2} out of the amount, not the {1} {2} that were confirmed. The recipient received that much less or more.";

    // ---- What is open for a row --------------------------------------------------------------------

    /// <summary>Whether <c>PayoutTakeBack</c> is open: the row was not sent yet.</summary>
    public static bool TakeBackOpen(PayoutWithdrawalData row) =>
        row.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued;

    /// <summary>Whether <c>PayoutHappened</c> is open for a row now.</summary>
    public static bool HappenedOpen(PayoutWithdrawalData row, DateTimeOffset now) =>
        row.RequestedAt is { } at &&
        ((row.State == PayoutWithdrawalState.Unknown && now >= at + MoneyRequests.UnknownNeedsPersonAfter) ||
         (row.State == PayoutWithdrawalState.Accepted && row.AbsentSeenAt is { } absent && now >= absent + SettlementDecisions.NotListedFor) ||
         (row.State == PayoutWithdrawalState.Accepted && now >= at + SettlementDecisions.WithdrawalPendingFor));

    /// <summary>Whether <c>PayoutDidNotHappen</c> is open for a row now.</summary>
    public static bool DidNotHappenOpen(PayoutWithdrawalData row, DateTimeOffset now) =>
        row is { State: PayoutWithdrawalState.Unknown, RequestedAt: { } at } && now >= at + MoneyRequests.UnknownNeedsPersonAfter;

    /// <summary>Whether <c>PayoutFailedAtExchange</c> is open for a row now.</summary>
    public static bool FailedAtExchangeOpen(PayoutWithdrawalData row, DateTimeOffset now) =>
        row is { State: PayoutWithdrawalState.Accepted, RequestedAt: { } at } &&
        ((row.AbsentSeenAt is { } absent && now >= absent + SettlementDecisions.NotListedFor) || now >= at + SettlementDecisions.WithdrawalPendingFor);

    /// <summary>Whether a person may say how much left the account: the request is 24 hours old and not settled.</summary>
    public static bool LeftOpen(PayoutWithdrawalData row, DateTimeOffset now) =>
        row is { State: PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown, RequestedAt: { } at } &&
        now >= at + SettlementDecisions.WithdrawalPendingFor;

    /// <summary>The most that can have left the account for a row, the fee included.</summary>
    public static decimal MostLeft(PayoutWithdrawalData row) =>
        row.FeeMode == PayoutFeeMode.OnTop ? row.PayoutAmount + row.ConfirmedFee : row.RequestAmount;

    /// <summary>
    /// Why a row waits for a person's decision, or null: its outcome has been
    /// unknown for five minutes, the exchange has not listed it for an hour, or it is still pending after a day.
    /// </summary>
    public static string? NeedsDecision(PayoutWithdrawalData row, DateTimeOffset now)
    {
        if (row.RequestedAt is not { } at)
            return null;
        return row.State switch
        {
            PayoutWithdrawalState.Unknown when row.LookupUntil is { } until && now > until => MoneyRequests.LookupsEndedText,
            PayoutWithdrawalState.Unknown when now >= at + MoneyRequests.UnknownNeedsPersonAfter => MoneyRequests.UnknownNeedsPersonText,
            PayoutWithdrawalState.Accepted when row.AbsentSeenAt is { } absent && now >= absent + SettlementDecisions.NotListedFor =>
                MoneyRequests.WithdrawalNotListedText,
            PayoutWithdrawalState.Accepted when now >= at + SettlementDecisions.WithdrawalPendingFor => MoneyRequests.WithdrawalPendingText,
            _ => null
        };
    }

    /// <summary>
    /// A difference nothing can repair, which a person has to see, or null: BTCPay's payout
    /// is final in a state the withdrawal contradicts, the fee that came out of the amount differs from the
    /// confirmed one, only a part was sent, or the row is a duplicate. It is told whether or not it was noted.
    /// </summary>
    /// <param name="account">The name of the paying exchange account, for the sentence that names it.</param>
    public static string? Difference(PayoutWithdrawalData row, string account)
    {
        if (row.State == PayoutWithdrawalState.Duplicate)
            return row.Error ?? PayoutLateResults.DuplicatePendingText;
        if (row.State == PayoutWithdrawalState.Failed && row.SyncedState == CompletedMark)
            return CompletedButFailedText;
        if (row.SyncedState == CancelledMark &&
            row.State is PayoutWithdrawalState.Sending or PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown or PayoutWithdrawalState.Completed)
            return string.Format(CultureInfo.InvariantCulture, PaidButCancelledText, account);
        if (row.State != PayoutWithdrawalState.Completed)
            return null;
        if (PartSent(row))
            return row.Error;
        if (row is { FeeMode: PayoutFeeMode.FromAmount, Fee: { } fee } && fee != row.ConfirmedFee)
            return string.Format(CultureInfo.InvariantCulture, FeeDifferenceText, SettlementPlanner.Plain(fee), SettlementPlanner.Plain(row.ConfirmedFee), row.Asset);
        return null;
    }

    /// <summary>True for a completed row of which a person said that only a part left the account.</summary>
    public static bool PartSent(PayoutWithdrawalData row) =>
        row is { State: PayoutWithdrawalState.Completed, RawStatus: SettlementBooking.LeftByPersonStatus, Error: not null };

    /// <summary>
    /// Whether <c>PayoutNoted</c> is open: there is a difference, nobody noted it yet, and it will not change
    /// any more by itself. A duplicate can be noted once the exchange has reported its end; a withdrawal on
    /// its way under a cancelled payout once it has ended.
    /// </summary>
    public static bool NoteOpen(PayoutWithdrawalData row) =>
        row.NotedAt is null && Difference(row, "") is not null &&
        row.State switch
        {
            PayoutWithdrawalState.Duplicate => PayoutLateResults.DuplicateEnded(row),
            PayoutWithdrawalState.Sending or PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown => false,
            _ => true
        };

    /// <summary>Whether a row belongs under "needs you": it waits for a decision, or shows a difference nobody noted.</summary>
    public static bool NeedsPerson(PayoutWithdrawalData row, DateTimeOffset now) =>
        NeedsDecision(row, now) is not null || (row.NotedAt is null && Difference(row, "") is not null);

    // ---- The decisions -----------------------------------------------------------------------------

    /// <summary>
    /// PayoutTakeBack: a row that was not sent yet is <c>TakenBack</c>, its reservation goes
    /// back and BTCPay's payout awaits payment again. When the worker was faster nothing changes and the
    /// refusal is <see cref="AlreadySentText"/>.
    /// </summary>
    public Task<DecisionOutcome> TakeBackByPersonAsync(string storeId, string userId, string rowId, string? note = null,
        CancellationToken cancellationToken = default) =>
        DecideAsync(storeId, userId, rowId, seenUpdatedAt: null, TakeBackAction, note, new { },
            (row, _) => TakeBackOpen(row) ? null : row.State == PayoutWithdrawalState.TakenBack ? NotOpenText : AlreadySentText,
            async (db, row, _, now) =>
            {
                await EndAsync(db, row, PayoutWithdrawalState.TakenBack, TakenBackByPersonText, now);
                return null;
            }, cancellationToken);

    /// <summary>
    /// PayoutHappened: the person gives the exchange's own id of the withdrawal; the exchange is asked by
    /// that id, and its answer makes the row <c>Accepted</c>, <c>Completed</c> or <c>Failed</c>. Refused when
    /// the id belongs to another withdrawal of the same exchange account, or when the amount the exchange
    /// reports does not fit the row. When the exchange cannot answer by that id,
    /// <see cref="DecisionOutcome.NeedsWord"/> is set and <see cref="HappenedByWordAsync"/> takes the person's word.
    /// </summary>
    public async Task<DecisionOutcome> HappenedAsync(string storeId, string userId, string rowId, DateTimeOffset seenUpdatedAt, string externalId,
        string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId, rowId);
        externalId = externalId?.Trim() ?? "";
        if (externalId.Length == 0)
            return DecisionOutcome.No(SettlementDecisions.NoIdText);
        var read = await ReadForDecisionAsync(storeId, rowId, seenUpdatedAt, HappenedOpen, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var row = read.Row!;
        var asked = await AskByIdAsync(read.Account, row, externalId, cancellationToken);
        if (asked.Error is not null)
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.AskFailedText, asked.Error));
        if (asked.Answer is not { State: not SettlementStepState.Unknown } answer)
            return new DecisionOutcome { Refusal = SettlementDecisions.NeedsWordText, NeedsWord = true };
        if (answer.State == SettlementStepState.Accepted && row.State == PayoutWithdrawalState.Accepted)
            return DecisionOutcome.No(SettlementDecisions.StillOpenText);
        if (asked.Amount is { } reported && (reported < row.RequestAmount - row.ConfirmedFee || reported > row.RequestAmount + row.ConfirmedFee))
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.WithdrawalDoesNotFitText,
                SettlementPlanner.Plain(reported), row.Asset, SettlementPlanner.Plain(row.RequestAmount), SettlementPlanner.Plain(row.ConfirmedFee)));

        return await DecideAsync(storeId, userId, rowId, seenUpdatedAt, HappenedAction, note, new
            {
                by = "id", externalId, state = answer.State.ToString(), answer.Fee, answer.RawStatus, answer.TxId, amount = asked.Amount
            },
            (locked, now) => HappenedOpen(locked, now) ? null : NotOpenText,
            async (db, locked, decision, now) =>
            {
                if (await IdTakenAsync(db, locked, externalId, cancellationToken) is { } taken)
                    return taken;
                locked.ExternalId = externalId;
                locked.RawStatus = answer.RawStatus ?? locked.RawStatus;
                locked.Fee = answer.Fee ?? locked.Fee;
                locked.TxId = answer.TxId ?? locked.TxId;
                locked.AnsweredAt ??= now;
                locked.LookupCount = 0;
                locked.AbsentSeenAt = null;
                switch (answer.State)
                {
                    case SettlementStepState.Done:
                        await CompleteAsync(db, locked, now, decision.Id, note: "", left: null);
                        break;
                    case SettlementStepState.Failed:
                        // The exchange's own word: the row is not looked for again.
                        locked.LookupUntil = null;
                        await EndAsync(db, locked, PayoutWithdrawalState.Failed, ReportedFailedText, now);
                        break;
                    default:
                        locked.State = PayoutWithdrawalState.Accepted;
                        locked.Error = null;
                        locked.NextLookupAt = now + MoneyRequests.FirstPoll(SettlementStepKind.Withdraw);
                        await AccountLimits.ReleaseHoldAsync(db, locked.HoldKey, AccountLimits.PayoutHolder(locked.Id), CancellationToken.None);
                        break;
                }
                return null;
            }, cancellationToken);
    }

    /// <summary>
    /// PayoutHappened on the person's word, when the exchange cannot answer a lookup by the id (asked again
    /// here): the row is <c>Completed</c> for its amount and the confirmed fee, and its entry carries
    /// "figures given by {user}".
    /// </summary>
    public async Task<DecisionOutcome> HappenedByWordAsync(string storeId, string userId, string rowId, DateTimeOffset seenUpdatedAt, string externalId,
        string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId, rowId);
        externalId = externalId?.Trim() ?? "";
        if (externalId.Length == 0)
            return DecisionOutcome.No(SettlementDecisions.NoIdText);
        var read = await ReadForDecisionAsync(storeId, rowId, seenUpdatedAt, HappenedOpen, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var asked = await AskByIdAsync(read.Account, read.Row!, externalId, cancellationToken);
        if (asked.Error is not null)
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.AskFailedText, asked.Error));
        if (asked.Answer is { State: not SettlementStepState.Unknown })
            return DecisionOutcome.No(UseIdText);

        return await DecideAsync(storeId, userId, rowId, seenUpdatedAt, HappenedAction, note, new { by = "word", externalId },
            (locked, now) => HappenedOpen(locked, now) ? null : NotOpenText,
            async (db, locked, decision, now) =>
            {
                if (await IdTakenAsync(db, locked, externalId, cancellationToken) is { } taken)
                    return taken;
                locked.ExternalId = externalId;
                locked.RawStatus = GivenByPersonStatus;
                locked.AnsweredAt ??= now;
                await CompleteAsync(db, locked, now, decision.Id, SettlementBooking.Note(userId, ""), left: null);
                return null;
            }, cancellationToken);
    }

    /// <summary>
    /// The form for a request that is 24 hours old and that the exchange lists in a state the
    /// plugin cannot read: the person says how much left the account, the fee included. Nothing is
    /// <see cref="DidNotHappenAsync"/> or <see cref="FailedAtExchangeAsync"/>, with the balance check. Anything
    /// else makes the row <c>Completed</c> with that figure booked; a part is never put back to awaiting
    /// payment, and stays under "needs you" until it is noted.
    /// </summary>
    public async Task<DecisionOutcome> LeftAsync(string storeId, string userId, string rowId, DateTimeOffset seenUpdatedAt, decimal left,
        bool balanceLowerSeen = false, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId, rowId);
        var read = await ReadForDecisionAsync(storeId, rowId, seenUpdatedAt, LeftOpen, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var row = read.Row!;
        if (left == 0m)
            return row.State == PayoutWithdrawalState.Unknown
                ? await DidNotHappenAsync(storeId, userId, rowId, seenUpdatedAt, balanceLowerSeen, note, cancellationToken)
                : await FailedAtExchangeAsync(storeId, userId, rowId, seenUpdatedAt, balanceLowerSeen, note, cancellationToken);
        var most = MostLeft(row);
        if (left < 0m || left > most)
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.LeftText, SettlementPlanner.Plain(most)));
        // With the fee on top, anything from the payout's amount up is the whole payout and a lower fee.
        var whole = row.FeeMode == PayoutFeeMode.OnTop ? row.PayoutAmount : row.RequestAmount;
        var part = left < whole;
        var exchange = read.Account is null ? "The exchange" : PayoutPlanner.ExchangeName(read.Account.Exchange);

        return await DecideAsync(storeId, userId, rowId, seenUpdatedAt, HappenedAction, note, new
            {
                by = "amountLeft", left, part, row.ExternalId, row.RawStatus, row.Fee, row.TxId
            },
            (locked, now) => LeftOpen(locked, now) ? null : NotOpenText,
            async (db, locked, decision, now) =>
            {
                locked.RawStatus = SettlementBooking.LeftByPersonStatus;
                locked.AnsweredAt ??= now;
                await CompleteAsync(db, locked, now, decision.Id, SettlementBooking.Note(userId, "the amount that left the account, the fee included"), left);
                locked.Error = part
                    ? string.Format(CultureInfo.InvariantCulture, PartSentText, exchange, SettlementPlanner.Plain(left), SettlementPlanner.Plain(whole), locked.Asset)
                    : null;
                return null;
            }, cancellationToken);
    }

    /// <summary>
    /// PayoutDidNotHappen: an <c>Unknown</c> row is <c>NotSent</c>, and BTCPay's payout awaits payment again.
    /// Refused while the balance is lower than before the request, unless the person ticked the box that
    /// says they looked (<paramref name="balanceLowerSeen"/>). The row is still looked up: before every
    /// request of its exchange account, before a later withdrawal of the same payout, and one last time
    /// shortly before its lookups end.
    /// </summary>
    public Task<DecisionOutcome> DidNotHappenAsync(string storeId, string userId, string rowId, DateTimeOffset seenUpdatedAt,
        bool balanceLowerSeen = false, string? note = null, CancellationToken cancellationToken = default) =>
        WentNowhereAsync(storeId, userId, rowId, seenUpdatedAt, balanceLowerSeen, note, DidNotHappenAction, DidNotHappenOpen,
            async (db, locked, now) =>
            {
                await EndAsync(db, locked, PayoutWithdrawalState.NotSent, NotSentByPersonText, now);
                locked.NextLookupAt = locked.LookupUntil is { } until && until - MoneyRequests.LastLateLookupBefore > now
                    ? until - MoneyRequests.LastLateLookupBefore
                    : null;
            }, cancellationToken);

    /// <summary>
    /// PayoutFailedAtExchange: an <c>Accepted</c> row the exchange has not listed for an hour, or still shows
    /// pending after a day, is <c>Failed</c>, with the same balance check. It is polled by its id for
    /// <see cref="PayoutLateResults.FailedLookupSpan"/> and looked up before a later withdrawal of the same payout.
    /// </summary>
    public Task<DecisionOutcome> FailedAtExchangeAsync(string storeId, string userId, string rowId, DateTimeOffset seenUpdatedAt,
        bool balanceLowerSeen = false, string? note = null, CancellationToken cancellationToken = default) =>
        WentNowhereAsync(storeId, userId, rowId, seenUpdatedAt, balanceLowerSeen, note, FailedAtExchangeAction, FailedAtExchangeOpen,
            async (db, locked, now) =>
            {
                await EndAsync(db, locked, PayoutWithdrawalState.Failed, FailedByPersonText, now);
                locked.LookupUntil = now + PayoutLateResults.FailedLookupSpan;
                locked.NextLookupAt = now + PayoutLateResults.FailedLookupEvery;
            }, cancellationToken);

    /// <summary>PayoutNoted: a person has seen a difference nothing can repair. It changes no state and no amount.</summary>
    public async Task<DecisionOutcome> NotedAsync(string storeId, string userId, string rowId, string? note = null, CancellationToken cancellationToken = default)
    {
        Require(storeId, userId, rowId);
        var decision = NewDecision(storeId, userId, NotedAction, note, rowId);
        var refusal = await SettlementSql.TransactAsync<string?>(dbFactory, async db =>
        {
            var row = (await db.PayoutWithdrawals.FromSqlRaw(LockRow, rowId).ToListAsync(CancellationToken.None)).SingleOrDefault();
            if (row is null || row.StoreId != storeId)
                return SettlementDecisions.NotThisStoreText;
            if (!NoteOpen(row))
                return NothingToNoteText;
            var now = await db.NowAsync(CancellationToken.None);
            decision.At = now;
            decision.AccountId = row.AccountId;
            decision.Details = JsonConvert.SerializeObject(new
            {
                payoutId = row.PayoutId, state = row.State.ToString(), btcpay = row.SyncedState, row.Fee, confirmedFee = row.ConfirmedFee, what = Difference(row, row.AccountId)
            });
            db.Decisions.Add(decision);
            row.NotedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            return null;
        }, cancellationToken);
        if (refusal is not null)
            return DecisionOutcome.No(refusal);
        logger.LogInformation("Withdrawal {RowId}: noted by {UserId}.", rowId, userId);
        return DecisionOutcome.Yes(decision.Id);
    }

    // ---- How a decision is written -----------------------------------------------------------------

    private async Task<DecisionOutcome> WentNowhereAsync(string storeId, string userId, string rowId, DateTimeOffset seenUpdatedAt, bool balanceLowerSeen,
        string? note, string action, Func<PayoutWithdrawalData, DateTimeOffset, bool> open,
        Func<ExchangePayDbContext, PayoutWithdrawalData, DateTimeOffset, Task> end, CancellationToken cancellationToken)
    {
        Require(storeId, userId, rowId);
        var read = await ReadForDecisionAsync(storeId, rowId, seenUpdatedAt, open, cancellationToken);
        if (read.Refusal is not null)
            return DecisionOutcome.No(read.Refusal);
        var row = read.Row!;
        if (read.Account is null)
            return DecisionOutcome.No(AccountGoneText);
        decimal balance;
        try
        {
            var client = clients.GetClient(read.Account);
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            IReadOnlyCollection<string> assets = [row.Asset];
            balance = (await client.GetBalancesAsync(assets, linked.Token))
                .Where(b => string.Equals(b.Asset, row.Asset, StringComparison.OrdinalIgnoreCase)).Sum(b => b.Available);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Withdrawal {RowId}: the balance could not be read for a person's decision.", row.Id);
            return DecisionOutcome.No(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.BalanceUnreadText, ErrorText.Describe(e)));
        }
        var lower = row.BalanceBefore is not { } before || balance < before;
        if (lower && !balanceLowerSeen)
            return new DecisionOutcome
            {
                Refusal = string.Format(CultureInfo.InvariantCulture, SettlementDecisions.BalanceLowerText, SettlementPlanner.Plain(balance),
                    row.BalanceBefore is { } b ? SettlementPlanner.Plain(b) : "not read"),
                NeedsBalanceBox = true, BalanceBefore = row.BalanceBefore, BalanceNow = balance
            };
        return await DecideAsync(storeId, userId, rowId, seenUpdatedAt, action, note, new
            {
                balanceBefore = row.BalanceBefore, balanceNow = balance, balanceLowerSeen = lower && balanceLowerSeen
            },
            (locked, now) => open(locked, now) ? null : NotOpenText,
            async (db, locked, _, now) =>
            {
                locked.LookupCount = 0;
                locked.AbsentSeenAt = null;
                await end(db, locked, now);
                return null;
            }, cancellationToken);
    }

    /// <summary>The row becomes <c>Completed</c> inside a decision's transaction: booked, and its hold freed.</summary>
    private static async Task CompleteAsync(ExchangePayDbContext db, PayoutWithdrawalData row, DateTimeOffset now, string decisionId, string note, decimal? left)
    {
        row.State = PayoutWithdrawalState.Completed;
        row.Error = null;
        row.NextLookupAt = null;
        row.LookupUntil = null;
        await BookCompletedAsync(db, row, now, decisionId, note, left);
        await AccountLimits.ReleaseHoldAsync(db, row.HoldKey, AccountLimits.PayoutHolder(row.Id), CancellationToken.None);
    }

    /// <summary>
    /// Why the id a person gave may not be this row's, or null: under a lock on the hold key, it must be no
    /// other withdrawal's of the same exchange account, among the steps and among the payout withdrawals.
    /// </summary>
    private static async Task<string?> IdTakenAsync(ExchangePayDbContext db, PayoutWithdrawalData row, string externalId, CancellationToken cancellationToken)
    {
        // "The same exchange account" is the hold key, as the lock says: an exchange that reports no account
        // id gives two API keys of one account two account keys. Another store's request is not named.
        await db.Database.ExecuteSqlRawAsync(SettlementDecisions.IdLock, [row.HoldKey], cancellationToken);
        var otherRun = await (
            from s in db.SettlementSteps.AsNoTracking()
            join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
            where r.HoldKey == row.HoldKey && s.ExternalId == externalId && s.Kind == SettlementStepKind.Withdraw
            orderby r.StoreId == row.StoreId descending
            select new { r.Id, r.StoreId }).FirstOrDefaultAsync(cancellationToken);
        if (otherRun is not null)
            return string.Format(CultureInfo.InvariantCulture, SettlementDecisions.IdTakenText,
                otherRun.StoreId == row.StoreId ? $"run {otherRun.Id}" : SettlementDecisions.OtherStoresRequestText);
        var otherPayout = await db.PayoutWithdrawals.AsNoTracking()
            .Where(w => w.HoldKey == row.HoldKey && w.Id != row.Id && w.ExternalId == externalId)
            .OrderByDescending(w => w.StoreId == row.StoreId)
            .Select(w => new { w.PayoutId, w.StoreId }).FirstOrDefaultAsync(cancellationToken);
        return otherPayout is null ? null : string.Format(CultureInfo.InvariantCulture, SettlementDecisions.IdTakenText,
            otherPayout.StoreId == row.StoreId ? $"payout {otherPayout.PayoutId}" : SettlementDecisions.OtherStoresRequestText);
    }

    private sealed record DecisionRead(string? Refusal, PayoutWithdrawalData? Row, AccountData? Account);

    /// <summary>The row and its account, when the row is the store's, unchanged since the form was made, and the decision is open for it.</summary>
    private async Task<DecisionRead> ReadForDecisionAsync(string storeId, string rowId, DateTimeOffset seenUpdatedAt,
        Func<PayoutWithdrawalData, DateTimeOffset, bool> open, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.PayoutWithdrawals.AsNoTracking().FirstOrDefaultAsync(w => w.Id == rowId, cancellationToken);
        if (row is null || row.StoreId != storeId)
            return new DecisionRead(SettlementDecisions.NotThisStoreText, null, null);
        if (row.UpdatedAt != seenUpdatedAt)
            return new DecisionRead(RowChangedText, null, null);
        if (!open(row, await db.NowAsync(cancellationToken)))
            return new DecisionRead(NotOpenText, null, null);
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.AccountId, cancellationToken);
        return new DecisionRead(null, row, account);
    }

    private sealed record Asked(Answer? Answer, decimal? Amount, string? Error);

    /// <summary>Asks the exchange about a withdrawal by the id a person gave. No answer and no error: the exchange cannot answer by that id.</summary>
    private async Task<Asked> AskByIdAsync(AccountData? account, PayoutWithdrawalData row, string externalId, CancellationToken cancellationToken)
    {
        if (account is null)
            return new Asked(null, null, AccountGoneText);
        try
        {
            var client = clients.GetClient(account);
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            return await client.GetWithdrawalAsync(externalId, row.ClientId, row.Asset, linked.Token) is { } withdrawal
                ? new Asked(MoneyRequests.FromWithdrawalStatus(withdrawal), withdrawal.Amount, null)
                : new Asked(null, null, null);
        }
        catch (NotSupportedException)
        {
            return new Asked(null, null, null);
        }
        catch (ExchangeApiException e) when (e is { OutcomeUnknown: true, HttpStatus: null })
        {
            // The adapter read an answer and cannot tell by this id. An error of the server or a time-out
            // (an HTTP status) is no answer at all: it is asked again, and no person's word is taken on it.
            return new Asked(null, null, null);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Withdrawal {RowId}: the exchange could not be asked about the id a person gave.", row.Id);
            return new Asked(null, null, ErrorText.Describe(e));
        }
    }

    /// <summary>
    /// One decision in one transaction, under the payout's lock and with the row locked: the guard says why
    /// it may not be taken, the change writes what it stands for (and may still refuse, before it writes
    /// anything), and the decision's row is written with it. BTCPay's payout is brought in step afterwards.
    /// </summary>
    /// <param name="seenUpdatedAt">The row's <c>UpdatedAt</c> the form was made for; null where the row's state alone guards the decision.</param>
    private async Task<DecisionOutcome> DecideAsync(string storeId, string userId, string rowId, DateTimeOffset? seenUpdatedAt, string action, string? note,
        object details, Func<PayoutWithdrawalData, DateTimeOffset, string?> guard,
        Func<ExchangePayDbContext, PayoutWithdrawalData, DecisionData, DateTimeOffset, Task<string?>> change, CancellationToken cancellationToken)
    {
        Require(storeId, userId, rowId);
        string? payoutId;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            payoutId = await db.PayoutWithdrawals.AsNoTracking().Where(w => w.Id == rowId && w.StoreId == storeId).Select(w => w.PayoutId)
                .FirstOrDefaultAsync(cancellationToken);
        if (payoutId is null)
            return DecisionOutcome.No(SettlementDecisions.NotThisStoreText);

        var decision = NewDecision(storeId, userId, action, note, rowId);
        decision.Details = JsonConvert.SerializeObject(details);
        PayoutWithdrawalState? newState = null;
        var refusal = await SettlementSql.TransactAsync<string?>(dbFactory, async db =>
        {
            await db.Database.ExecuteSqlRawAsync(PayoutLock, [payoutId], CancellationToken.None);
            var row = (await db.PayoutWithdrawals.FromSqlRaw(LockRow, rowId).ToListAsync(CancellationToken.None)).SingleOrDefault();
            if (row is null || row.StoreId != storeId)
                return SettlementDecisions.NotThisStoreText;
            if (seenUpdatedAt is { } seen && row.UpdatedAt != seen)
                return RowChangedText;
            var now = await db.NowAsync(CancellationToken.None);
            if (guard(row, now) is { } no)
                return no;
            decision.At = now;
            decision.AccountId = row.AccountId;
            decision.PoolId = row.PoolAmount > 0m ? row.PoolId : null;
            db.Decisions.Add(decision);
            if (await change(db, row, decision, now) is { } refused)
            {
                // Nothing was written for it: the change refuses before it writes.
                db.ChangeTracker.Clear();
                return refused;
            }
            row.DecisionId = decision.Id;
            row.NotedAt = null;
            row.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            newState = row.State;
            return null;
        }, cancellationToken);
        if (refusal is not null)
            return DecisionOutcome.No(refusal);
        logger.LogInformation("Withdrawal {RowId} of payout {PayoutId}: {Action} by {UserId}; the withdrawal is {State} now.",
            rowId, payoutId, action, userId, newState);
        await TrySyncAsync(rowId);
        signal.Raise();
        return DecisionOutcome.Yes(decision.Id);
    }

    private static DecisionData NewDecision(string storeId, string userId, string action, string? note, string rowId) => new()
    {
        Id = AccountService.NewId(),
        StoreId = storeId,
        UserId = userId,
        Action = action,
        PayoutWithdrawalId = rowId,
        Note = note?.Trim() ?? ""
    };

    private static void Require(string storeId, string userId, string rowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rowId);
    }
}
