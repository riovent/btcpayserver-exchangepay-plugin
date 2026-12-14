using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Answer = BTCPayServer.Plugins.ExchangePay.Services.MoneyRequests.Answer;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What the lookups of a payout's earlier withdrawals came to, before a new one is sent.</summary>
/// <param name="Found">One of them turned up at its exchange; it is settled, and nothing may be sent.</param>
/// <param name="Threw">One of them could not be looked up; nothing may be sent.</param>
/// <param name="Waits">One of them has to wait for its turn to be looked up; the send is tried again later.</param>
public readonly record struct PayoutLateLookups(bool Found, bool Threw, bool Waits);

/// <summary>
/// The late results of payout withdrawals: a withdrawal a person settled as
/// not sent, or as failed at the exchange, is looked up again, and one that turns up is settled under its
/// payout's lock. It stands below both the engine of the steps and the engine of the payout withdrawals,
/// because either looks these rows up before it sends anything.
/// </summary>
/// <remarks>
/// A row is still looked for while it is <c>NotSent</c> or <c>Failed</c> and its <c>LookupUntil</c> has not
/// passed. A withdrawal the exchange itself reported as refused or failed has no <c>LookupUntil</c>.
/// </remarks>
public sealed class PayoutLateResults(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    TimeProvider time,
    SettlementSignal signal,
    ILogger<PayoutLateResults> logger)
{
    /// <summary>A withdrawal a person settled as failed at the exchange is polled by its id for this long.</summary>
    public static readonly TimeSpan FailedLookupSpan = TimeSpan.FromDays(14);
    /// <summary>How often such a withdrawal is polled.</summary>
    public static readonly TimeSpan FailedLookupEvery = TimeSpan.FromHours(1);
    /// <summary>Before a send, a lookup of an earlier withdrawal of the same payout made in this time stands.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(1);

    public const string DuplicatePendingText =
        "This withdrawal was settled as not sent and turned up at the exchange after another withdrawal of the same payout had been sent. It has not ended yet.";
    public const string DuplicateCompletedText =
        "This withdrawal was settled as not sent, turned up at the exchange after another withdrawal of the same payout had been sent, and completed. " +
        "The recipient was paid twice, and nothing the plugin can do changes that.";
    public const string DuplicateFailedText =
        "This withdrawal was settled as not sent and turned up at the exchange after another withdrawal of the same payout had been sent. " +
        "It failed at the exchange: nothing left the account for it.";
    public const string TurnedUpText = "This withdrawal was settled by a person and turned up at the exchange later.";
    public const string TurnedUpFailedText =
        "This withdrawal was settled as not sent and turned up at the exchange later. It failed there: nothing left the account for it.";
    public const string OtherTurnedUpText =
        "An earlier withdrawal of this payout turned up at its exchange. This one was not sent and is taken back.";
    /// <summary>The note of the entry of a withdrawal that completed after it had been settled.</summary>
    public const string LateNote = "turned up at the exchange after it was settled";

    private enum Looked { NotFound, Found, Threw, Waits }

    /// <summary>
    /// Looks up the payout withdrawals of a hold key that a person settled and that are still looked for.
    /// Before a send (<paramref name="beforeSend"/>) every one settled as not sent and not looked up in the
    /// last <see cref="MoneyRequests.LateLookupSpacing"/>; otherwise those whose lookup is due.
    /// </summary>
    public async Task<MoneyRequests.LateLookups> LookUpAsync(string holdKey, bool beforeSend, CancellationToken cancellationToken = default)
    {
        List<PayoutWithdrawalData> rows;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            var lastBefore = now - MoneyRequests.LateLookupSpacing;
            var query = db.PayoutWithdrawals.AsNoTracking().Where(w => w.HoldKey == holdKey && w.LookupUntil > now);
            query = beforeSend
                ? query.Where(w => w.State == PayoutWithdrawalState.NotSent && (w.LastLookupAt == null || w.LastLookupAt <= lastBefore))
                : query.Where(w => (w.State == PayoutWithdrawalState.NotSent || w.State == PayoutWithdrawalState.Failed) && w.NextLookupAt <= now);
            rows = await query.OrderBy(w => w.CreatedAt).ToListAsync(cancellationToken);
        }

        bool found = false, failed = false;
        foreach (var row in rows)
            switch (await LookUpRowAsync(row, scheduled: !beforeSend, cancellationToken))
            {
                case Looked.Found:
                    found = true;
                    break;
                case Looked.Threw or Looked.Waits:
                    failed = true;
                    break;
            }
        return new MoneyRequests.LateLookups(found, failed);
    }

    /// <summary>
    /// Before a withdrawal of a payout is sent: every earlier withdrawal of the same payout that is still
    /// looked for is looked up once more, on its own exchange account.
    /// </summary>
    public async Task<PayoutLateLookups> LookUpForPayoutAsync(string payoutId, string exceptRowId, CancellationToken cancellationToken = default)
    {
        List<PayoutWithdrawalData> rows;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            var fresh = now - FreshFor;
            rows = await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => w.PayoutId == payoutId && w.Id != exceptRowId && w.LookupUntil > now &&
                            (w.State == PayoutWithdrawalState.NotSent || w.State == PayoutWithdrawalState.Failed) &&
                            (w.LastLookupAt == null || w.LastLookupAt <= fresh))
                .OrderBy(w => w.CreatedAt).ToListAsync(cancellationToken);
        }

        bool found = false, threw = false, waits = false;
        foreach (var row in rows)
            switch (await LookUpRowAsync(row, scheduled: false, cancellationToken))
            {
                case Looked.Found:
                    found = true;
                    break;
                case Looked.Threw:
                    threw = true;
                    break;
                case Looked.Waits:
                    waits = true;
                    break;
            }
        return new PayoutLateLookups(found, threw, waits);
    }

    private async Task<Looked> LookUpRowAsync(PayoutWithdrawalData row, bool scheduled, CancellationToken cancellationToken)
    {
        Answer? answer;
        try
        {
            AccountData? account;
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                if (await AccountLimits.RateLimitedUntilAsync(db, row.HoldKey, cancellationToken) is not null)
                    return Looked.Waits;
                account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.AccountId, cancellationToken);
                if (account is not null && row.ExternalId is null &&
                    await AccountLimits.TakeWithdrawalLookupAsync(db, row.HoldKey, cancellationToken) is not null)
                    return Looked.Waits;
            }
            if (account is null)
                throw new AccountUnavailableException("The exchange account of this withdrawal no longer exists.");
            var client = clients.GetClient(account);
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            answer = await client.GetWithdrawalAsync(row.ExternalId, row.ClientId, row.Asset, linked.Token) is { } status
                ? MoneyRequests.FromWithdrawalStatus(status)
                : null;
            await NoteAsync(row.HoldKey, null);
        }
        catch (Exception e)
        {
            await NoteAsync(row.HoldKey, e);
            logger.LogWarning(e, "Withdrawal {RowId} of payout {PayoutId} (client id {ClientId}), settled by a person as {State}: the lookup failed.",
                row.Id, row.PayoutId, row.ClientId, row.State);
            return Looked.Threw;
        }

        if (row.State == PayoutWithdrawalState.NotSent)
        {
            if (answer is null)
            {
                await NotFoundAsync(row, scheduled, next: null);
                return Looked.NotFound;
            }
            // A request the exchange lists exists, whatever state it is listed in.
            if (answer.State == SettlementStepState.Unknown)
                answer = answer with { State = SettlementStepState.Accepted };
            return await SettleAsync(row, answer) ? Looked.Found : Looked.NotFound;
        }

        // Settled as failed at the exchange: only a completed withdrawal changes that.
        if (answer is { State: SettlementStepState.Done })
            return await SettleAsync(row, answer) ? Looked.Found : Looked.NotFound;
        if (answer is { State: SettlementStepState.Failed })
        {
            // The exchange says the same: there is nothing left to look for.
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            var now = await db.NowAsync(CancellationToken.None);
            var externalId = answer.ExternalId;
            var rawStatus = answer.RawStatus;
            await db.PayoutWithdrawals.Where(w => w.Id == row.Id && w.State == PayoutWithdrawalState.Failed)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(w => w.LastLookupAt, now)
                    .SetProperty(w => w.LookupCount, w => w.LookupCount + 1)
                    .SetProperty(w => w.ExternalId, w => externalId ?? w.ExternalId)
                    .SetProperty(w => w.RawStatus, w => rawStatus ?? w.RawStatus)
                    .SetProperty(w => w.LookupUntil, (DateTimeOffset?)null)
                    .SetProperty(w => w.NextLookupAt, (DateTimeOffset?)null), CancellationToken.None);
            return Looked.NotFound;
        }
        await NotFoundAsync(row, scheduled, next: FailedLookupEvery);
        return Looked.NotFound;
    }

    /// <summary>
    /// Notes a lookup that settled nothing. A page's form is made for what a person saw, and such a lookup
    /// does not change that: <c>UpdatedAt</c> stays.
    /// </summary>
    private async Task NotFoundAsync(PayoutWithdrawalData row, bool scheduled, TimeSpan? next)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var now = await db.NowAsync(CancellationToken.None);
        var state = row.State;
        var query = db.PayoutWithdrawals.Where(w => w.Id == row.Id && w.State == state);
        if (!scheduled)
        {
            await query.ExecuteUpdateAsync(set => set
                .SetProperty(w => w.LastLookupAt, now)
                .SetProperty(w => w.LookupCount, w => w.LookupCount + 1), CancellationToken.None);
            return;
        }
        var nextAt = next is { } gap && row.LookupUntil is { } until && now + gap < until ? now + gap : (DateTimeOffset?)null;
        await query.ExecuteUpdateAsync(set => set
            .SetProperty(w => w.LastLookupAt, now)
            .SetProperty(w => w.LookupCount, w => w.LookupCount + 1)
            .SetProperty(w => w.NextLookupAt, nextAt), CancellationToken.None);
    }

    /// <summary>
    /// A withdrawal a person had settled turned up, in one transaction under the
    /// payout's lock. No other withdrawal of the payout that could have sent: it takes the state the exchange
    /// reports, after a withdrawal of the payout that was not sent yet is taken back. Another one was sent:
    /// it becomes a <c>Duplicate</c>. Either way the exchange account is paused.
    /// </summary>
    private async Task<bool> SettleAsync(PayoutWithdrawalData row, Answer answer)
    {
        var settled = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            await db.Database.ExecuteSqlRawAsync(PayoutWithdrawals.PayoutLock, [row.PayoutId], CancellationToken.None);
            var locked = (await db.PayoutWithdrawals.FromSqlRaw(PayoutWithdrawals.LockRow, row.Id).ToListAsync(CancellationToken.None)).SingleOrDefault();
            var now = await db.NowAsync(CancellationToken.None);
            if (locked is null || locked.State != row.State || locked.LookupUntil is not { } until || until <= now)
                return null;
            var others = await db.PayoutWithdrawals
                .FromSqlRaw($"SELECT * FROM \"{ExchangePayConstants.DatabaseSchema}\".\"PayoutWithdrawals\" WHERE \"PayoutId\" = {{0}} AND \"Id\" <> {{1}} ORDER BY \"Id\" FOR UPDATE",
                    locked.PayoutId, locked.Id)
                .ToListAsync(CancellationToken.None);
            var sent = others.Any(o => o.State is PayoutWithdrawalState.Sending or PayoutWithdrawalState.Accepted
                or PayoutWithdrawalState.Unknown or PayoutWithdrawalState.Completed);
            var was = locked.State;

            locked.ExternalId = answer.ExternalId ?? locked.ExternalId;
            locked.RawStatus = answer.RawStatus ?? locked.RawStatus;
            locked.Fee = answer.Fee ?? locked.Fee;
            locked.TxId = answer.TxId ?? locked.TxId;
            locked.AnsweredAt ??= now;
            locked.LastLookupAt = now;
            locked.LookupCount = 0;
            locked.AbsentSeenAt = null;
            locked.NotedAt = null;
            locked.UpdatedAt = now;

            if (sent)
            {
                locked.State = PayoutWithdrawalState.Duplicate;
                locked.LookupUntil = null;
                switch (answer.State)
                {
                    case SettlementStepState.Done:
                        locked.Error = DuplicateCompletedText;
                        locked.NextLookupAt = null;
                        await PayoutWithdrawals.BookCompletedAsync(db, locked, now, decisionId: null, note: LateNote);
                        break;
                    case SettlementStepState.Failed:
                        locked.Error = DuplicateFailedText;
                        locked.NextLookupAt = null;
                        break;
                    default:
                        locked.Error = DuplicatePendingText;
                        locked.NextLookupAt = now + MoneyRequests.FirstPoll(SettlementStepKind.Withdraw);
                        break;
                }
            }
            else
            {
                // The index against paying twice allows one row of a payout that could move money: the one
                // that was not sent yet makes room first.
                foreach (var other in others.Where(o => o.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued))
                    await PayoutWithdrawals.EndAsync(db, other, PayoutWithdrawalState.TakenBack, OtherTurnedUpText, now);
                locked.LookupUntil = null;
                // BTCPay's payout is brought in step with this row again by the next sync.
                locked.SyncedState = null;
                switch (answer.State)
                {
                    case SettlementStepState.Done:
                        locked.State = PayoutWithdrawalState.Completed;
                        locked.Error = TurnedUpText;
                        locked.NextLookupAt = null;
                        await PayoutWithdrawals.BookCompletedAsync(db, locked, now, decisionId: null, note: LateNote);
                        break;
                    case SettlementStepState.Failed:
                        locked.State = PayoutWithdrawalState.Failed;
                        locked.Error = TurnedUpFailedText;
                        locked.NextLookupAt = null;
                        break;
                    default:
                        locked.State = PayoutWithdrawalState.Accepted;
                        locked.Error = TurnedUpText;
                        locked.NextLookupAt = now + MoneyRequests.FirstPoll(SettlementStepKind.Withdraw);
                        break;
                }
            }
            await db.SaveChangesAsync(CancellationToken.None);

            await db.Database.ExecuteSqlRawAsync(SettlementSql.AddPause,
            [
                AccountService.NewId(), SettlementPauseData.AccountScope(locked.AccountKey), nameof(SettlementPauseReason.LateResult),
                JsonConvert.SerializeObject(new
                {
                    payoutId = locked.PayoutId, payoutWithdrawalId = locked.Id, clientId = locked.ClientId,
                    was = was.ToString(), state = locked.State.ToString(), reported = answer.State.ToString(), externalId = locked.ExternalId
                })
            ], CancellationToken.None);
            return locked;
        }, CancellationToken.None);
        if (settled is null)
            return false;

        logger.LogError("Withdrawal {RowId} of payout {PayoutId} (client id {ClientId}) was settled by a person as {Was}, and the exchange lists it now: {Reported}, its id {ExternalId}. It is {State} now, and the exchange account is paused.",
            settled.Id, settled.PayoutId, settled.ClientId, row.State, answer.State, settled.ExternalId, settled.State);
        if (settled.State == PayoutWithdrawalState.Duplicate && answer.State == SettlementStepState.Done)
            logger.LogError("Payout {PayoutId}: two withdrawals for it completed. The recipient was paid twice.", settled.PayoutId);
        signal.Raise();
        return true;
    }

    /// <summary>
    /// The exchange reports the end of a duplicate, inside the caller's transaction, with the row locked:
    /// completed, what left is booked against a pool that no longer holds it; failed, nothing left.
    /// </summary>
    internal static async Task EndDuplicateAsync(ExchangePayDbContext db, PayoutWithdrawalData row, Answer answer, DateTimeOffset now)
    {
        row.ExternalId = answer.ExternalId ?? row.ExternalId;
        row.RawStatus = answer.RawStatus ?? row.RawStatus;
        row.Fee = answer.Fee ?? row.Fee;
        row.TxId = answer.TxId ?? row.TxId;
        row.LastLookupAt = now;
        row.LookupCount++;
        row.NextLookupAt = null;
        row.NotedAt = null;
        row.UpdatedAt = now;
        if (answer.State == SettlementStepState.Done)
        {
            row.Error = DuplicateCompletedText;
            await PayoutWithdrawals.BookCompletedAsync(db, row, now, decisionId: null, note: LateNote);
        }
        else
            row.Error = DuplicateFailedText;
    }

    /// <summary>True for a duplicate the exchange has reported the end of.</summary>
    public static bool DuplicateEnded(PayoutWithdrawalData row) =>
        row.State == PayoutWithdrawalState.Duplicate && row.Error is DuplicateCompletedText or DuplicateFailedText;

    private async Task NoteAsync(string holdKey, Exception? exception)
    {
        if (exception is not null && exception is not ExchangeApiException { IsRateLimited: true })
            return;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            if (exception is null)
                await AccountLimits.NoteAnsweredAsync(db, holdKey, CancellationToken.None);
            else
                await AccountLimits.NoteRateLimitedAsync(db, holdKey, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The back-off of {HoldKey} could not be written.", holdKey);
        }
    }
}
