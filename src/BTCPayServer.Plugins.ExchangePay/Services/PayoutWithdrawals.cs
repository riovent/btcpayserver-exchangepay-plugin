using System.Globalization;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Npgsql;
using Answer = BTCPayServer.Plugins.ExchangePay.Services.MoneyRequests.Answer;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What a person saw on the Send page and pressed Send for.</summary>
public sealed record PayoutSendRequest
{
    public required string StoreId { get; init; }
    public required string PayoutId { get; init; }
    public required string UserId { get; init; }
    public required string AccountId { get; init; }
    /// <summary>The payout's amount as the page showed it.</summary>
    public required decimal Amount { get; init; }
    /// <summary>The destination as the page showed it, in the form <see cref="PayoutDestination.ToString"/> gives.</summary>
    public required string Destination { get; init; }
    public required decimal Fee { get; init; }
    public required decimal Total { get; init; }
    /// <summary>The tick "I have looked at the withdrawal history of {exchange}".</summary>
    public bool LookedAtHistory { get; init; }
}

public enum PayoutStartOutcome
{
    /// <summary>The withdrawal is written and the payout is in progress; the worker sends it.</summary>
    Started,
    /// <summary>Nothing was written, or what was written is taken back. <see cref="PayoutStartResult.Refusal"/> says why.</summary>
    Refused,
    /// <summary>The payout or the plan is no longer what the person saw. Nothing was written; the new plan is returned.</summary>
    Changed,
    /// <summary>An earlier withdrawal of this payout was settled as not sent, and the tick is missing.</summary>
    HistoryNotLookedAt
}

public sealed record PayoutStartResult
{
    public required PayoutStartOutcome Outcome { get; init; }
    public string? RowId { get; init; }
    public string? Refusal { get; init; }
    public PayoutPlan? Plan { get; init; }
    /// <summary>For <see cref="PayoutStartOutcome.HistoryNotLookedAt"/>: the exchange whose history is to be looked at.</summary>
    public string? HistoryOf { get; init; }
}

/// <summary>
/// The rows the worker has something to do for, and for each of them the key of the exchange account it
/// is paid from: rows of one account are worked one after the other, accounts side by side.
/// </summary>
public sealed record PayoutWork(IReadOnlyList<string> Process, IReadOnlyList<string> Sync, IReadOnlyDictionary<string, string> HoldKeys);

/// <summary>
/// The withdrawal that pays a BTCPay payout. A person starts it on the Send
/// page; the worker sends it, once, and follows it to its end; BTCPay's payout is kept in step with the row,
/// the row always first. Nothing here sends a request a second time: a row whose request may have left is
/// only ever looked up.
/// </summary>
public sealed partial class PayoutWithdrawals(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    SettlementClock clock,
    TimeProvider time,
    MoneyRequests requests,
    SettlementBooking booking,
    PayoutPlanner planner,
    PayoutLateResults lateResults,
    IPayoutGateway gateway,
    SettlementSignal signal,
    CreditedSince credited,
    ILogger<PayoutWithdrawals> logger)
{
    /// <summary>How long the Send page has to mark the payout before the worker looks at a row it left <c>Created</c>.</summary>
    public static readonly TimeSpan CreatedGrace = TimeSpan.FromMinutes(1);
    /// <summary>How many rows one pass of the worker carries on.</summary>
    public const int Batch = 100;
    /// <summary>How many rows on their way one pass compares with BTCPay's payouts.</summary>
    public const int CompareBatch = Batch * 10;
    public const int MaxErrorLength = 500;

    public const string SendAction = "PayoutSend";

    // What SyncedState holds: the state last written to BTCPay's payout for the row, or what was seen there
    // when nothing could be written.
    public const string InProgressMark = "InProgress";
    public const string AwaitingPaymentMark = "AwaitingPayment";
    public const string CompletedMark = "Completed";
    public const string CancelledMark = "Cancelled";
    /// <summary>BTCPay no longer has the payout.</summary>
    public const string MissingMark = "Missing";
    /// <summary>The payout no longer carries this row's proof; nothing was written.</summary>
    public const string NotOursMark = "NotOurs";

    public const string PayoutGoneText = "BTCPay no longer has this payout.";
    public const string NotAwaitingPaymentText = "The payout is not awaiting payment in BTCPay.";
    public const string NotAPayoutOfThePluginText = "This payout is not paid through an exchange account.";
    public const string NoAmountText = "BTCPay has not priced this payout yet.";
    public const string BadDestinationText = "The payout's destination cannot be read: {0}";
    public const string AlreadyStartedText = "This payout already has a withdrawal.";
    public const string PoolChangedText = "The store's funds on this account changed while the payout was written. Look at the figures again.";
    public const string PayoutChangedText = "The payout changed in BTCPay before the withdrawal was sent.";
    public const string StalledText = "Sending took too long and the withdrawal was taken back. Nothing was sent; the payout can be sent again.";
    public const string NotMarkedYetText =
        "The payout could not be marked in BTCPay just now. The plugin looks again within a minute; it sends nothing unless the payout is in progress for this withdrawal.";
    public const string HistoryText = "An earlier withdrawal of this payout was settled as not sent. Look at the withdrawal history of {0} first.";
    public const string AccountGoneText = "The exchange account of this withdrawal no longer exists.";
    public const string WaitsForHoldText = "Waits: another request on this exchange account is not finished.";
    public const string NotInTimeText = "The request was not sent in time and is queued again.";
    public const string AbsentText = "{0} did not list this withdrawal at {1} and at {2}. ";
    public const string BalanceNotLowerText = "The balance is not lower than before the request.";
    public const string BalanceLowerText = "The balance is lower than before the request.";
    public const string BalanceHiddenText =
        "The balance is not lower than before the request, but what was credited to the account since then may hide what left it.";
    public const string EarlierNotLookedUpText =
        "An earlier withdrawal of this payout could not be looked up at its exchange. Nothing was sent; the payout can be sent again.";
    public const string EarlierTurnedUpText =
        "An earlier withdrawal of this payout turned up at its exchange. Nothing was sent for this one.";

    private const string Schema = ExchangePayConstants.DatabaseSchema;

    /// <summary>One payout is worked on by one transaction at a time.</summary>
    internal static string PayoutLock(string payoutId) => "payout|" + payoutId;

    internal const string LockRow =
        $"SELECT * FROM \"{Schema}\".\"PayoutWithdrawals\" WHERE \"Id\" = {{0}} FOR UPDATE";

    private const string LockRowInState =
        $"SELECT * FROM \"{Schema}\".\"PayoutWithdrawals\" WHERE \"Id\" = {{0}} AND \"State\" = {{1}} FOR UPDATE";

    private const string LockLeasedRow =
        $"SELECT * FROM \"{Schema}\".\"PayoutWithdrawals\" WHERE \"Id\" = {{0}} AND \"State\" = {{1}} AND \"LeaseOwner\" = {{2}} FOR UPDATE";

    private const string TakeLease =
        $"UPDATE \"{Schema}\".\"PayoutWithdrawals\" SET \"LeaseOwner\" = {{1}}, \"LeaseUntil\" = now() + {{2}} " +
        "WHERE \"Id\" = {0} AND (\"LeaseOwner\" IS NULL OR \"LeaseUntil\" < now() OR \"LeaseOwner\" = {1}) RETURNING now() AS \"Value\"";

    private const string RenewLease =
        $"UPDATE \"{Schema}\".\"PayoutWithdrawals\" SET \"LeaseUntil\" = now() + {{2}} " +
        "WHERE \"Id\" = {0} AND \"LeaseOwner\" = {1} RETURNING now() AS \"Value\"";

    /// <summary>The last check before a payout withdrawal's request leaves, with the database's clock.</summary>
    private const string MayStillSend =
        $"SELECT EXISTS (SELECT 1 FROM \"{Schema}\".\"PayoutWithdrawals\" w " +
        "WHERE w.\"Id\" = {0} AND w.\"State\" = 'Sending' AND w.\"LeaseOwner\" = {1} AND w.\"LeaseUntil\" > now() " +
        "AND now() - w.\"RequestedAt\" < {2}) AS \"Value\"";

    private const string MarkKeyRefused =
        $"UPDATE \"{Schema}\".\"Accounts\" SET \"MoneyKeyRefusedAt\" = now() WHERE \"Id\" = {{0}}";

    private string Owner => requests.LeaseOwner;

    /// <summary>
    /// A row that could still move money, or that the exchange has taken and not ended. A row that turned up
    /// after a person had settled it has its time of ending written and is on its way all the same.
    /// </summary>
    internal static readonly System.Linq.Expressions.Expression<Func<PayoutWithdrawalData, bool>> OnItsWay = w =>
        w.FinishedAt == null ||
        w.State == PayoutWithdrawalState.Sending || w.State == PayoutWithdrawalState.Accepted || w.State == PayoutWithdrawalState.Unknown ||
        (w.State == PayoutWithdrawalState.Duplicate && w.NextLookupAt != null);

    // ---- The Send page -------------------------------------------------------------------------

    /// <summary>
    /// Writes the withdrawal of a payout and marks the payout in progress. The row is written
    /// first, <c>Created</c>, with what it reserves and the person's decision, under the payout's lock; only
    /// then is BTCPay's payout marked, and the row becomes <c>Queued</c>. The worker sends it.
    /// </summary>
    public Task<PayoutStartResult> StartAsync(PayoutSendRequest request, CancellationToken cancellationToken = default) =>
        StartAsync(request, reads: null, cancellationToken);

    /// <summary>
    /// The same, for one of several payouts of one press: what the press has read at the exchanges so far
    /// is used, and added to, so that an account is not asked again for every payout it pays.
    /// </summary>
    public async Task<PayoutStartResult> StartAsync(PayoutSendRequest request, PayoutReads? reads, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var view = await gateway.GetAsync(request.StoreId, request.PayoutId, cancellationToken);
        if (WhyNotPayable(view, out var asset, out var destination) is { } notPayable)
            return Refused(notPayable);
        var amount = view!.Amount!.Value;

        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var earlier = await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => w.PayoutId == request.PayoutId && w.State == PayoutWithdrawalState.NotSent)
                .OrderByDescending(w => w.CreatedAt).Select(w => w.AccountId).FirstOrDefaultAsync(cancellationToken);
            if (earlier is not null && !request.LookedAtHistory)
            {
                var exchange = await db.Accounts.AsNoTracking().Where(a => a.Id == earlier).Select(a => a.Exchange).FirstOrDefaultAsync(cancellationToken);
                var name = exchange is null ? "the exchange" : PayoutPlanner.ExchangeName(exchange);
                return new PayoutStartResult
                {
                    Outcome = PayoutStartOutcome.HistoryNotLookedAt,
                    HistoryOf = name,
                    Refusal = string.Format(CultureInfo.InvariantCulture, HistoryText, name)
                };
            }
        }

        var planned = await planner.PlanAsync(request.StoreId, request.AccountId, asset!, destination!, amount, own: null, refresh: true, reads, cancellationToken);
        if (planned.Plan is not { } plan)
            return Refused(planned.Refusal!);
        if (request.Amount != amount || request.Destination != destination!.ToString() || request.Fee != plan.Fee || request.Total != plan.Total)
            return new PayoutStartResult { Outcome = PayoutStartOutcome.Changed, Plan = plan };

        var clientId = await requests.NewClientIdAsync(cancellationToken);
        var rowId = AccountService.NewId();
        string? refusal;
        try
        {
            refusal = await SettlementSql.TransactAsync(dbFactory, async db =>
            {
                await NamedLocks.TakeAsync(db, PayoutLock(request.PayoutId), cancellationToken);
                var current = await gateway.GetAsync(request.StoreId, request.PayoutId, cancellationToken);
                if (current is null)
                    return PayoutGoneText;
                if (current.State != PayoutState.AwaitingPayment)
                    return NotAwaitingPaymentText;
                if (current.Amount != view.Amount || current.Destination != view.Destination || current.PayoutMethodId != view.PayoutMethodId)
                    return PayoutChangedText;
                if (await db.PayoutWithdrawals.AnyAsync(w => w.PayoutId == request.PayoutId &&
                        w.State != PayoutWithdrawalState.Refused && w.State != PayoutWithdrawalState.Failed &&
                        w.State != PayoutWithdrawalState.NotSent && w.State != PayoutWithdrawalState.TakenBack &&
                        w.State != PayoutWithdrawalState.Duplicate, cancellationToken))
                    return AlreadyStartedText;
                if (plan.PoolId is { } poolId && plan.PoolAmount > 0m &&
                    await db.Database.ExecuteSqlRawAsync(SettlementSql.Reserve, [poolId, plan.PoolAmount], cancellationToken) != 1)
                    return PoolChangedText;

                var now = await db.NowAsync(cancellationToken);
                var decision = new DecisionData
                {
                    Id = AccountService.NewId(),
                    StoreId = request.StoreId,
                    UserId = request.UserId,
                    At = now,
                    Action = SendAction,
                    PayoutWithdrawalId = rowId,
                    AccountId = plan.AccountId,
                    PoolId = plan.PoolAmount > 0m ? plan.PoolId : null,
                    Details = JsonConvert.SerializeObject(new
                    {
                        payoutId = request.PayoutId,
                        asset = plan.Asset,
                        amount = plan.PayoutAmount,
                        destination = request.Destination,
                        fee = plan.Fee,
                        feeMode = plan.FeeMode.ToString(),
                        total = plan.Total,
                        requestAmount = plan.RequestAmount,
                        fromPool = plan.PoolAmount,
                        lookedAtHistory = request.LookedAtHistory
                    })
                };
                db.Decisions.Add(decision);
                db.PayoutWithdrawals.Add(new PayoutWithdrawalData
                {
                    Id = rowId,
                    PayoutId = request.PayoutId,
                    StoreId = request.StoreId,
                    AccountId = plan.AccountId,
                    AccountKey = plan.AccountKey,
                    HoldKey = plan.HoldKey,
                    Asset = plan.Asset,
                    NetworkId = plan.NetworkId,
                    Chain = plan.Chain,
                    Address = plan.Address,
                    Memo = plan.Memo,
                    PayoutAmount = plan.PayoutAmount,
                    RequestAmount = plan.RequestAmount,
                    ConfirmedFee = plan.Fee,
                    FeeMode = plan.FeeMode,
                    ClientId = clientId,
                    PoolId = plan.PoolAmount > 0m ? plan.PoolId : null,
                    PoolAmount = plan.PoolAmount > 0m && plan.PoolId is not null ? plan.PoolAmount : 0m,
                    State = PayoutWithdrawalState.Created,
                    DecisionId = decision.Id,
                    StartedBy = request.UserId,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                await db.SaveChangesAsync(cancellationToken);
                return null;
            }, cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
                                          {
                                              SqlState: PostgresErrorCodes.UniqueViolation,
                                              ConstraintName: ExchangePayDbContext.OpenPayoutIndex
                                          })
        {
            refusal = AlreadyStartedText;
        }
        if (refusal is not null)
            return Refused(refusal);
        logger.LogInformation(
            "Payout {PayoutId} of store {StoreId}: withdrawal {RowId} written by {UserId}: {Amount} {Asset} on {Network} to {Address} from account {AccountId}, fee {Fee} ({FeeMode}), {PoolAmount} from the store's pool, client id {ClientId}.",
            request.PayoutId, request.StoreId, rowId, request.UserId, plan.PayoutAmount, plan.Asset, plan.NetworkId, Short(plan.Address),
            plan.AccountId, plan.Fee, plan.FeeMode, plan.PoolAmount, clientId);

        // Step 2: the payout is marked, under the lock again. The worker may have taken the row back when
        // this page stalled for more than a minute; then nothing is marked.
        Marked marked;
        string? takenBackFor = null;
        try
        {
            marked = await SettlementSql.TransactAsync(dbFactory, async db =>
            {
                await NamedLocks.TakeAsync(db, PayoutLock(request.PayoutId), CancellationToken.None);
                var row = await LockAsync(db, rowId, PayoutWithdrawalState.Created, leased: false);
                if (row is null)
                {
                    takenBackFor = await db.PayoutWithdrawals.AsNoTracking()
                        .Where(w => w.Id == rowId && w.State == PayoutWithdrawalState.TakenBack).Select(w => w.Error).FirstOrDefaultAsync(CancellationToken.None);
                    return Marked.Stalled;
                }
                var result = await gateway.MarkAsync(request.PayoutId, PayoutState.InProgress, PayoutProof.ToJson(rowId, null), CancellationToken.None);
                var now = await db.NowAsync(CancellationToken.None);
                if (result == PayoutMarkResult.Ok)
                {
                    row.State = PayoutWithdrawalState.Queued;
                    row.SyncedState = InProgressMark;
                    row.NextLookupAt = now;
                    row.UpdatedAt = now;
                    await db.SaveChangesAsync(CancellationToken.None);
                    return Marked.Queued;
                }
                // The payout was cancelled or paid in the meantime.
                row.SyncedState = NotOursMark;
                await EndAsync(db, row, PayoutWithdrawalState.TakenBack, PayoutChangedText, now);
                return Marked.Refused;
            }, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Payout {PayoutId}: withdrawal {RowId} is written, and the payout could not be marked in BTCPay. The worker looks at both within a minute.",
                request.PayoutId, rowId);
            return Refused(NotMarkedYetText);
        }
        switch (marked)
        {
            case Marked.Stalled:
                logger.LogWarning("Payout {PayoutId}: withdrawal {RowId} was taken back before the payout was marked. Nothing was sent.", request.PayoutId, rowId);
                return Refused(takenBackFor ?? StalledText);
            case Marked.Refused:
                logger.LogWarning("Payout {PayoutId}: BTCPay did not take the mark; withdrawal {RowId} is taken back. Nothing was sent.", request.PayoutId, rowId);
                return Refused(PayoutChangedText);
        }
        signal.Raise();
        return new PayoutStartResult { Outcome = PayoutStartOutcome.Started, RowId = rowId, Plan = plan };
    }

    private enum Marked { Queued, Stalled, Refused }

    private static PayoutStartResult Refused(string why) => new() { Outcome = PayoutStartOutcome.Refused, Refusal = why };

    /// <summary>Why a payout cannot be paid through the plugin at all, or null with its asset and destination.</summary>
    public static string? WhyNotPayable(PayoutView? view, out string? asset, out PayoutDestination? destination)
    {
        asset = null;
        destination = null;
        if (view is null)
            return PayoutGoneText;
        if (PayoutNetworks.AssetOf(view.PayoutMethodId) is not { } code)
            return NotAPayoutOfThePluginText;
        if (view.State != PayoutState.AwaitingPayment)
            return NotAwaitingPaymentText;
        if (view.Amount is not > 0m)
            return NoAmountText;
        if (!PayoutDestination.TryParse(view.Destination, out destination, out var error))
            return string.Format(CultureInfo.InvariantCulture, BadDestinationText, error);
        asset = code;
        return null;
    }

    // ---- The worker ----------------------------------------------------------------------------

    /// <summary>
    /// What the worker has to do in this pass: rows to carry on, and rows whose payout in BTCPay is not in
    /// the state the row asks for.
    /// <para>
    /// A pass carries on at most <see cref="Batch"/> rows, the ones that have been due longest first. A row
    /// that cannot move is left out, so that it takes no place from one that can: a queued row that
    /// already says it waits for its exchange account's hold, for as long as somebody else has that hold,
    /// and a row to look up at an exchange account whose exchange asked for fewer requests, until that
    /// wait is over. However many rows wait behind one exchange account, the rows of every other one are
    /// reached.
    /// </para>
    /// <para>
    /// Rows on their way are compared with BTCPay <see cref="CompareBatch"/> at a time, oldest first; a
    /// pass carries on where the one before stopped and starts over after the last row.
    /// </para>
    /// </summary>
    public Task<PayoutWork> FindWorkAsync(CancellationToken cancellationToken = default) => FindWorkAsync([], cancellationToken);

    /// <summary>
    /// The same, without the rows of the exchange accounts named by <paramref name="exceptHoldKeys"/>: the
    /// accounts that are still at work on what an earlier pass found. Their rows would only take the places
    /// of rows that can be worked.
    /// </summary>
    public async Task<PayoutWork> FindWorkAsync(IReadOnlyCollection<string> exceptHoldKeys, CancellationToken cancellationToken)
    {
        var except = exceptHoldKeys.Count > 0;
        List<string> process;
        List<string> sync;
        List<PayoutWithdrawalData> open;
        var holdKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var owner = Owner;
        var after = compareAfter;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            var grace = now - CreatedGrace;
            process = (await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => (w.LeaseOwner == owner || w.LeaseOwner == null || w.LeaseUntil < now) &&
                            (!except || !exceptHoldKeys.Contains(w.HoldKey)) &&
                            ((w.State == PayoutWithdrawalState.Created && w.CreatedAt <= grace) ||
                             (w.State == PayoutWithdrawalState.Queued && (w.NextLookupAt == null || w.NextLookupAt <= now) &&
                              !(w.Error == WaitsForHoldText && db.ExchangeAccountLimits.Any(l =>
                                  l.HoldKey == w.HoldKey && l.HeldBy != null && l.HeldBy != AccountLimits.PayoutHolderPrefix + w.Id))) ||
                             w.State == PayoutWithdrawalState.Sending ||
                             ((w.State == PayoutWithdrawalState.Accepted || w.State == PayoutWithdrawalState.Unknown ||
                               w.State == PayoutWithdrawalState.Duplicate) && w.NextLookupAt <= now &&
                              !db.ExchangeAccountLimits.Any(l => l.HoldKey == w.HoldKey && l.RateLimitedUntil > now))))
                .OrderBy(w => w.NextLookupAt ?? w.CreatedAt).ThenBy(w => w.CreatedAt).ThenBy(w => w.Id)
                .Select(w => new { w.Id, w.HoldKey }).Take(Batch).ToListAsync(cancellationToken))
                .Select(w => Noted(w.Id, w.HoldKey)).ToList();
            sync = (await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => (w.State == PayoutWithdrawalState.Completed || w.State == PayoutWithdrawalState.Failed ||
                             w.State == PayoutWithdrawalState.Refused || w.State == PayoutWithdrawalState.NotSent ||
                             w.State == PayoutWithdrawalState.TakenBack) &&
                            (w.SyncedState == null || w.SyncedState == InProgressMark) &&
                            (!except || !exceptHoldKeys.Contains(w.HoldKey)))
                .OrderBy(w => w.UpdatedAt).Select(w => new { w.Id, w.HoldKey }).Take(Batch).ToListAsync(cancellationToken))
                .Select(w => Noted(w.Id, w.HoldKey)).ToList();
            var onTheirWay = db.PayoutWithdrawals.AsNoTracking()
                .Where(w => w.State == PayoutWithdrawalState.Queued || w.State == PayoutWithdrawalState.Sending ||
                            w.State == PayoutWithdrawalState.Accepted || w.State == PayoutWithdrawalState.Unknown);
            if (after is not null)
                onTheirWay = onTheirWay.Where(w => w.CreatedAt > after.CreatedAt || (w.CreatedAt == after.CreatedAt && string.Compare(w.Id, after.Id) > 0));
            open = await onTheirWay.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Take(CompareBatch).ToListAsync(cancellationToken);
        }
        // A full list has rows behind it: the next pass goes on after its last one. A list that is not
        // full was the end, and the next pass starts over.
        compareAfter = open.Count == CompareBatch ? new CompareCursor(open[^1].CreatedAt, open[^1].Id) : null;
        if (open.Count > 0)
        {
            var views = (await gateway.GetManyAsync(open.Select(w => w.PayoutId).Distinct().ToList(), cancellationToken))
                .ToDictionary(v => v.Id, StringComparer.Ordinal);
            // The rows on their way of an account that is left out wait with the rest of its work.
            sync.AddRange(open.Where(w => !(except && exceptHoldKeys.Contains(w.HoldKey)) &&
                                          NeedsSync(w, views.GetValueOrDefault(w.PayoutId) is { } v && v.StoreId == w.StoreId ? v : null))
                .Select(w => Noted(w.Id, w.HoldKey)));
        }
        return new PayoutWork(process, sync, holdKeys);

        string Noted(string id, string holdKey)
        {
            holdKeys[id] = holdKey;
            return id;
        }
    }

    /// <summary>The last row on its way that was compared with BTCPay, when there are more behind it.</summary>
    private sealed record CompareCursor(DateTimeOffset CreatedAt, string Id);

    // Kept by this process alone: every process compares all rows, each in its own passes.
    private volatile CompareCursor? compareAfter;

    /// <summary>True when BTCPay's payout is not what a row on its way asks for, and the difference was not noted yet.</summary>
    internal static bool NeedsSync(PayoutWithdrawalData row, PayoutView? view)
    {
        if (view is null)
            return row.SyncedState != MissingMark;
        return view.State switch
        {
            PayoutState.InProgress when PayoutProof.RowIdOf(view.Proof) == row.Id =>
                row.SyncedState != InProgressMark || ProofTxId(view) != TxIdOf(row),
            PayoutState.Completed => row.State == PayoutWithdrawalState.Queued || row.SyncedState != CompletedMark,
            PayoutState.Cancelled => row.State == PayoutWithdrawalState.Queued || row.SyncedState != CancelledMark,
            _ => true
        };
    }

    private static string? ProofTxId(PayoutView view) => view.Proof?.Value<string>("txId") is { Length: > 0 } txId ? txId : null;
    private static string? TxIdOf(PayoutWithdrawalData row) => string.IsNullOrWhiteSpace(row.TxId) ? null : row.TxId;

    /// <summary>Carries one row on by its state.</summary>
    public async Task ProcessAsync(string rowId, CancellationToken cancellationToken = default)
    {
        var row = await ReadAsync(rowId, cancellationToken);
        if (row is null)
            return;
        if (row.State == PayoutWithdrawalState.Created)
        {
            await RecoverCreatedAsync(row, cancellationToken);
            return;
        }
        if (row.State is not (PayoutWithdrawalState.Queued or PayoutWithdrawalState.Sending or PayoutWithdrawalState.Accepted
            or PayoutWithdrawalState.Unknown or PayoutWithdrawalState.Duplicate))
            return;
        if (!await TakeAsync(rowId, cancellationToken))
            return;
        row = await ReadAsync(rowId, cancellationToken);
        if (row is null || row.LeaseOwner != Owner)
            return;
        if (row.State == PayoutWithdrawalState.Queued)
            await SendAsync(row, cancellationToken);
        else
            await FollowAsync(row, cancellationToken);
    }

    /// <summary>Takes a row's lease, when nobody holds it or its holder's lease ran out. True when this process has it.</summary>
    public async Task<bool> TakeAsync(string rowId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>(TakeLease, rowId, Owner, MoneyRequests.LeaseDuration).ToListAsync(cancellationToken);
        if (now.Count == 0)
            return false;
        clock.Agrees(now[0]);
        return true;
    }

    /// <summary>
    /// A row the Send page left <c>Created</c> for more than a minute: when BTCPay's payout is in progress
    /// with this row's proof, the page got as far as marking it and the row is queued; otherwise the row is
    /// taken back.
    /// </summary>
    private async Task RecoverCreatedAsync(PayoutWithdrawalData row, CancellationToken cancellationToken)
    {
        var queued = await SettlementSql.TransactAsync<bool?>(dbFactory, async db =>
        {
            await NamedLocks.TakeAsync(db, PayoutLock(row.PayoutId), cancellationToken);
            var locked = await LockAsync(db, row.Id, PayoutWithdrawalState.Created, leased: false);
            if (locked is null)
                return null;
            var now = await db.NowAsync(cancellationToken);
            if (locked.CreatedAt > now - CreatedGrace)
                return null;
            var view = await gateway.GetAsync(locked.StoreId, locked.PayoutId, cancellationToken);
            if (view is { State: PayoutState.InProgress } && PayoutProof.RowIdOf(view.Proof) == locked.Id)
            {
                locked.State = PayoutWithdrawalState.Queued;
                locked.SyncedState = InProgressMark;
                locked.NextLookupAt = now;
                locked.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            locked.SyncedState = NotOursMark;
            await EndAsync(db, locked, PayoutWithdrawalState.TakenBack, StalledText, now);
            return false;
        }, cancellationToken);
        if (queued == true)
            logger.LogWarning("Payout {PayoutId}: withdrawal {RowId} was left unqueued by the Send page; BTCPay has the payout in progress for it, so it is queued.",
                row.PayoutId, row.Id);
        else if (queued == false)
            logger.LogWarning("Payout {PayoutId}: withdrawal {RowId} was left unfinished by the Send page for more than a minute. It is taken back; nothing was sent.",
                row.PayoutId, row.Id);
    }

    // ---- Sending -------------------------------------------------------------------------------

    /// <summary>
    /// A <c>Queued</c> row: the hold, the reads, the move to <c>Sending</c> with everything that must still
    /// hold, the last check, the call and the storing of its answer.
    /// </summary>
    private async Task SendAsync(PayoutWithdrawalData row, CancellationToken cancellationToken)
    {
        AccountData? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.AccountId, cancellationToken);
        if (account is null)
        {
            await TakeBackAsync(row, AccountGoneText);
            return;
        }

        var held = await SettlementSql.TransactAsync<bool?>(dbFactory, async db =>
        {
            if (await LockAsync(db, row.Id, PayoutWithdrawalState.Queued, leased: true) is null)
                return null;
            return await AccountLimits.TakeHoldAsync(db, row.HoldKey, AccountLimits.PayoutHolder(row.Id), cancellationToken);
        }, cancellationToken);
        if (held is null)
            return;
        if (held == false)
        {
            // The row keeps the time it has been due since, and with it its place among the rows that wait:
            // it is left out of the passes until the hold is free, and then it is taken in its turn.
            await WaitAsync(row, WaitsForHoldText, until: row.NextLookupAt, atOnce: true);
            return;
        }

        IWithdrawals client;
        try
        {
            client = clients.GetClient(account);
        }
        catch (AccountUnavailableException e)
        {
            await WaitAsync(row, e.Message);
            return;
        }
        // A client that does not withdraw through the exchange's API throws before any request leaves, and
        // what a call throws is never read as a refusal. Here it is certain that nothing left: the row is
        // taken back, and no person has to settle an outcome that is not in doubt.
        if (!client.SupportsWithdrawal)
        {
            await TakeBackAsync(row, SettlementForwarding.CannotWithdrawText);
            return;
        }

        // Reads, none of which moves anything. A read that throws takes nothing back.
        DateTimeOffset readNow;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            readNow = await db.NowAsync(cancellationToken);
            if (await AccountLimits.RateLimitedUntilAsync(db, row.HoldKey, cancellationToken) is { } limitedUntil)
            {
                await WaitAsync(row, "The exchange asked for fewer requests.", until: limitedUntil);
                return;
            }
        }
        if (!clock.Agrees(readNow))
        {
            await WaitAsync(row, "The clocks of this server and of the database differ.");
            return;
        }

        var late = await requests.LookUpLateAsync(row.HoldKey, booking, beforeSend: true, cancellationToken);
        if (late.Found)
        {
            await TakeBackAsync(row, MoneyRequests.LateResultText);
            return;
        }
        if (late.Failed)
        {
            await WaitAsync(row, "An earlier request of this exchange account could not be looked up.");
            return;
        }
        // Earlier withdrawals of this same payout that a person settled, on whatever account.
        var earlier = await lateResults.LookUpForPayoutAsync(row.PayoutId, row.Id, cancellationToken);
        if (earlier.Found)
        {
            await TakeBackAsync(row, EarlierTurnedUpText);
            return;
        }
        if (earlier.Threw)
        {
            await TakeBackAsync(row, EarlierNotLookedUpText);
            return;
        }
        if (earlier.Waits)
        {
            await WaitAsync(row, "An earlier withdrawal of this payout waits for its turn to be looked up.");
            return;
        }

        var destination = new PayoutDestination(row.NetworkId, row.Address, row.Memo);
        // What was credited to the account before this time is in the balance the plan reads.
        DateTimeOffset balanceAt;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            balanceAt = await db.NowAsync(cancellationToken);
        var planned = await planner.PlanAsync(row.StoreId, row.AccountId, row.Asset, destination, row.PayoutAmount, own: row, refresh: true, cancellationToken);
        if (planned.ReadFailed)
        {
            await WaitAsync(row, planned.Refusal!);
            return;
        }
        if (planned.Plan is not { } plan)
        {
            // The balance is lower than the ledger says: the ledger is wrong for every store on the account.
            Func<ExchangePayDbContext, Task>? pause = !planned.BalanceBelowLedger ? null : db =>
                db.Database.ExecuteSqlRawAsync(SettlementSql.AddPause,
                [
                    AccountService.NewId(), SettlementPauseData.AccountScope(row.AccountKey), nameof(SettlementPauseReason.BalanceLowerThanLedger),
                    JsonConvert.SerializeObject(new
                    {
                        asset = row.Asset, balance = planned.Balance, claimed = planned.Claimed, exchange = account.Exchange, payoutWithdrawalId = row.Id
                    })
                ], CancellationToken.None);
            await TakeBackAsync(row, planned.Refusal!, pause);
            return;
        }

        // The move to Sending, with everything that must still hold.
        var started = time.GetTimestamp();
        var moved = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            await NamedLocks.TakeAsync(db, PayoutLock(row.PayoutId), cancellationToken);
            var renewed = await db.Database.SqlQueryRaw<DateTimeOffset>(RenewLease, row.Id, Owner, MoneyRequests.LeaseDuration).ToListAsync(cancellationToken);
            if (renewed.Count == 0)
                return (Move.LeaseLost, (PayoutWithdrawalData?)null, (string?)null);
            if (!clock.Agrees(renewed[0]))
                return (Move.Wait, null, "The clocks of this server and of the database differ.");
            if (await AccountLimits.HolderAsync(db, row.HoldKey, cancellationToken) != AccountLimits.PayoutHolder(row.Id))
                return (Move.Wait, null, WaitsForHoldText);
            var view = await gateway.GetAsync(row.StoreId, row.PayoutId, cancellationToken);
            var locked = await LockAsync(db, row.Id, PayoutWithdrawalState.Queued, leased: true);
            if (locked is null)
                return (Move.Again, null, null);
            var notAllowed = view is { State: PayoutState.InProgress } && PayoutProof.RowIdOf(view.Proof) == locked.Id
                ? await WhyNotAllowedAsync(db, locked, cancellationToken)
                : PayoutChangedText;
            if (notAllowed is not null)
            {
                await EndAsync(db, locked, PayoutWithdrawalState.TakenBack, notAllowed, renewed[0]);
                return (Move.TakenBack, locked, notAllowed);
            }
            locked.State = PayoutWithdrawalState.Sending;
            locked.RequestedAt = renewed[0];
            locked.LookupUntil = renewed[0] + MoneyRequests.LookupSpan;
            locked.BalanceBefore = plan.Balance;
            locked.BalanceBeforeAt = balanceAt;
            locked.NextLookupAt = null;
            locked.Error = null;
            locked.UpdatedAt = renewed[0];
            await db.SaveChangesAsync(cancellationToken);
            return (Move.Sending, locked, null);
        }, cancellationToken);
        switch (moved)
        {
            case (Move.LeaseLost or Move.Again, _, _):
                return;
            case (Move.Wait, _, var why):
                await WaitAsync(row, why!);
                return;
            case (Move.TakenBack, _, var notAllowed):
                logger.LogWarning("Payout {PayoutId}: withdrawal {RowId} was not sent and is taken back: {Reason}", row.PayoutId, row.Id, notAllowed);
                await TrySyncAsync(row.Id);
                return;
        }
        row = moved.Item2!;

        // The last check, with both clocks, right before the call.
        bool mayStillSend;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            mayStillSend = await db.Database.SqlQueryRaw<bool>(MayStillSend, row.Id, Owner, MoneyRequests.SendWindow).SingleAsync(cancellationToken)
                           && time.GetElapsedTime(started) < MoneyRequests.SendWindow;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Withdrawal {RowId}: the check before sending failed. The request is not sent.", row.Id);
            mayStillSend = false;
        }
        if (!mayStillSend)
        {
            await BackToQueuedAsync(row);
            return;
        }

        // The request is written to the log before it leaves, and its outcome before it is stored.
        logger.LogInformation(
            "Withdrawal {RowId} of payout {PayoutId}: asking {Exchange} to withdraw {Amount} {Asset} on {Chain} to {Address}, client id {ClientId}.",
            row.Id, row.PayoutId, account.Exchange, row.RequestAmount, row.Asset, row.Chain, Short(row.Address), row.ClientId);
        using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        Answer answer;
        try
        {
            answer = MoneyRequests.FromWithdrawal(await client.WithdrawAsync(new WithdrawalRequest
            {
                Asset = row.Asset,
                Chain = row.Chain,
                Address = row.Address,
                Memo = row.Memo,
                Amount = row.RequestAmount,
                ClientId = row.ClientId
            }, linked.Token));
        }
        catch (Exception e)
        {
            answer = MoneyRequests.FromException(e);
        }

        if (answer.State == SettlementStepState.Unknown)
            logger.LogWarning(answer.Exception, "Withdrawal {RowId} of payout {PayoutId} (client id {ClientId}): the outcome is unknown. It is looked up by its client id and never sent again.",
                row.Id, row.PayoutId, row.ClientId);
        else
            logger.LogInformation("Withdrawal {RowId} of payout {PayoutId} (client id {ClientId}): {Exchange} answered {State}, its id {ExternalId}, status {RawStatus}. {Error}",
                row.Id, row.PayoutId, row.ClientId, account.Exchange, answer.State, answer.ExternalId, answer.RawStatus, answer.Error);
        await StoreAnswerAsync(row, answer, started);
    }

    private enum Move { Sending, LeaseLost, Wait, Again, TakenBack }

    /// <summary>
    /// Why the row may not be sent now, or null: the account's switches and its key, and a pause. Holds the
    /// account's row until the transaction ends, so a change of it waits for the row to be <c>Sending</c>.
    /// </summary>
    private static async Task<string?> WhyNotAllowedAsync(ExchangePayDbContext db, PayoutWithdrawalData row, CancellationToken cancellationToken)
    {
        var account = (await db.Accounts.FromSqlRaw(SettlementSql.ShareAccount, row.AccountId).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
        if (account is null)
            return AccountGoneText;
        if (PayoutPlanner.WhyNotPaying(account) is { } notPaying)
            return notPaying;
        var storeScope = SettlementPauseData.StoreScope(row.StoreId);
        var accountScope = SettlementPauseData.AccountScope(row.AccountKey);
        if (await db.SettlementPauses.AnyAsync(p => p.LiftedAt == null && (p.Scope == storeScope || p.Scope == accountScope), cancellationToken))
            return SettlementPlanner.PausedText;
        return null;
    }

    /// <summary>The row goes back to <c>Queued</c>: the request was not sent.</summary>
    private async Task BackToQueuedAsync(PayoutWithdrawalData row)
    {
        var back = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            var locked = await LockAsync(db, row.Id, PayoutWithdrawalState.Sending, leased: true);
            if (locked is null)
                return false;
            var now = await db.NowAsync(CancellationToken.None);
            locked.State = PayoutWithdrawalState.Queued;
            locked.RequestedAt = null;
            locked.LookupUntil = null;
            locked.BalanceBefore = null;
            locked.BalanceBeforeAt = null;
            locked.NextLookupAt = now;
            locked.Error = NotInTimeText;
            locked.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }, CancellationToken.None);
        if (back)
            logger.LogWarning("Withdrawal {RowId}: more than {Seconds} seconds passed between the decision to send and the call. The request was not sent.",
                row.Id, MoneyRequests.SendWindow.TotalSeconds);
        else
            logger.LogWarning("Withdrawal {RowId}: not sent, and the row is no longer this process's.", row.Id);
    }

    /// <summary>
    /// Stores the answer to the request. When the database refuses the result, the row is written as
    /// <c>Unknown</c> instead, so a lookup by its client id finds the result again; when that fails too,
    /// both are tried again for as long as the lease can still be this process's.
    /// </summary>
    private async Task StoreAnswerAsync(PayoutWithdrawalData row, Answer answer, long started)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await WriteAnswerAsync(row, answer, [PayoutWithdrawalState.Sending], leased: true);
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Withdrawal {RowId} (client id {ClientId}): the answer could not be stored: {State}, the exchange's id {ExternalId}.",
                    row.Id, row.ClientId, answer.State, answer.ExternalId);
            }
            if (answer.State != SettlementStepState.Unknown)
            {
                try
                {
                    await WriteAnswerAsync(row,
                        Answer.Unknown(MoneyRequests.AnswerNotStoredText) with { ExternalId = answer.ExternalId, RawStatus = answer.RawStatus },
                        [PayoutWithdrawalState.Sending], leased: true);
                    return;
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Withdrawal {RowId}: not even the unknown outcome could be stored.", row.Id);
                }
            }
            if (time.GetElapsedTime(started) >= MoneyRequests.LeaseDuration)
            {
                logger.LogError("Withdrawal {RowId}: the answer was not stored. The row stays Sending and is looked up by the next process that takes it.", row.Id);
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(1 + attempt, 5)), time);
        }
    }

    // ---- Lookups and polls ---------------------------------------------------------------------

    /// <summary>
    /// A row whose request may have left: found in <c>Sending</c> it becomes <c>Unknown</c> and is never
    /// sent; <c>Unknown</c> it is looked up by its client id; <c>Accepted</c> it is polled by the exchange's
    /// id. Two lookups that do not find an <c>Unknown</c> row leave it <c>Unknown</c>: only a person says
    /// that a payout was not sent.
    /// </summary>
    private async Task FollowAsync(PayoutWithdrawalData row, CancellationToken cancellationToken)
    {
        if (row.State == PayoutWithdrawalState.Sending)
        {
            var taken = await WriteAnswerAsync(row, Answer.Unknown(MoneyRequests.TakenOverText), [PayoutWithdrawalState.Sending], leased: true);
            if (taken is not { State: PayoutWithdrawalState.Unknown })
                return;
            row = taken;
        }
        if (row.State is not (PayoutWithdrawalState.Unknown or PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Duplicate))
            return;

        DateTimeOffset now;
        AccountData? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            now = await db.NowAsync(cancellationToken);
            if (row.NextLookupAt is null || row.NextLookupAt > now)
                return;
            if (row.State == PayoutWithdrawalState.Unknown && now > row.LookupUntil)
            {
                await ScheduleAsync(row, null, countLookup: false);
                return;
            }
            if (await AccountLimits.RateLimitedUntilAsync(db, row.HoldKey, cancellationToken) is not null)
                return;
            account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.AccountId, cancellationToken);
            if (account is null)
            {
                await ScheduleAsync(row, now + MoneyRequests.RetryAfter, countLookup: false);
                return;
            }
            if (row.ExternalId is null && await AccountLimits.TakeWithdrawalLookupAsync(db, row.HoldKey, cancellationToken) is { } notBefore)
            {
                await ScheduleAsync(row, notBefore, countLookup: false);
                return;
            }
        }

        IWithdrawals client;
        try
        {
            client = clients.GetClient(account);
        }
        catch (AccountUnavailableException)
        {
            await ScheduleAsync(row, now + MoneyRequests.RetryAfter, countLookup: false);
            return;
        }

        // The time the evidence of absence goes by is the database's, read right before the lookup.
        DateTimeOffset before;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            before = await db.NowAsync(cancellationToken);
        var clocksAgree = clock.Agrees(before);
        var next = NextLookup(row, before);

        Answer? found;
        try
        {
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            found = await client.GetWithdrawalAsync(row.ExternalId, row.ClientId, row.Asset, linked.Token) is { } status
                ? MoneyRequests.FromWithdrawalStatus(status)
                : null;
            await AccountBackoff.NoteAnsweredAsync(dbFactory, logger, row.HoldKey);
        }
        catch (Exception e)
        {
            // A lookup that throws settles nothing, whatever it throws.
            await AccountBackoff.NoteFailureAsync(dbFactory, logger, row.HoldKey, e);
            logger.LogWarning(e, "Withdrawal {RowId} (client id {ClientId}): the lookup failed. It settles nothing.", row.Id, row.ClientId);
            await ScheduleAsync(row, next, countLookup: true);
            return;
        }

        if (row.State == PayoutWithdrawalState.Duplicate)
        {
            // A duplicate keeps its state to its end; what the exchange reports is written on it.
            if (found is { State: SettlementStepState.Done or SettlementStepState.Failed })
                await EndDuplicateAsync(row, found);
            else
                await ScheduleAsync(row, next, countLookup: true, externalId: found?.ExternalId, rawStatus: found?.RawStatus, txId: found?.TxId, fee: found?.Fee);
            return;
        }

        if (found is { State: var state } && state != SettlementStepState.Unknown &&
            !(state == SettlementStepState.Accepted && row.State == PayoutWithdrawalState.Accepted))
        {
            logger.LogInformation("Withdrawal {RowId} of payout {PayoutId} (client id {ClientId}): the lookup found it: {State}, the exchange's id {ExternalId}, status {RawStatus}, transaction {TxId}.",
                row.Id, row.PayoutId, row.ClientId, state, found.ExternalId, found.RawStatus, found.TxId);
            await WriteAnswerAsync(row, found, [row.State], leased: true);
            return;
        }
        if (found is not null)
        {
            // Listed, and not ended (or in a state nobody can read): the row keeps its state. Asked by its
            // own id, an exchange answers "not listed" for a withdrawal its list does not show, never nothing:
            // for a withdrawal it had taken that is the same as finding nothing, and the time it was first
            // not listed is kept.
            var unlisted = row.State == PayoutWithdrawalState.Accepted &&
                           found is { State: SettlementStepState.Unknown, RawStatus: ExchangeLookup.NotListed };
            var newTxId = !string.IsNullOrWhiteSpace(found.TxId) && found.TxId != row.TxId;
            await ScheduleAsync(row, next, countLookup: true, absentSeenAt: unlisted ? row.AbsentSeenAt ?? before : null,
                clearAbsence: row.State == PayoutWithdrawalState.Accepted && !unlisted,
                externalId: found.ExternalId, rawStatus: found.RawStatus, txId: found.TxId, fee: found.Fee);
            if (newTxId)
                await TrySyncAsync(row.Id);
            return;
        }

        // Not found.
        if (row.State == PayoutWithdrawalState.Accepted)
        {
            // The exchange gave it an id: that is never "not sent".
            await ScheduleAsync(row, next, countLookup: true, absentSeenAt: row.AbsentSeenAt ?? before);
            return;
        }
        await AbsentAsync(row, client, account, before, clocksAgree, next, cancellationToken);
    }

    /// <summary>
    /// The exchange reports the end of a duplicate: completed, the recipient was paid twice, and what left is
    /// booked against a pool that no longer holds it; failed, nothing left for it. Either is told on the row.
    /// </summary>
    private async Task EndDuplicateAsync(PayoutWithdrawalData row, Answer answer)
    {
        var ended = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            var locked = await LockAsync(db, row.Id, PayoutWithdrawalState.Duplicate, leased: true);
            if (locked is null)
                return false;
            var now = await db.NowAsync(CancellationToken.None);
            await PayoutLateResults.EndDuplicateAsync(db, locked, answer, now);
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }, CancellationToken.None);
        if (!ended)
            return;
        if (answer.State == SettlementStepState.Done)
            logger.LogError("Payout {PayoutId}: withdrawal {RowId} (client id {ClientId}), a duplicate, completed at the exchange. The recipient was paid twice.",
                row.PayoutId, row.Id, row.ClientId);
        else
            logger.LogWarning("Payout {PayoutId}: withdrawal {RowId} (client id {ClientId}), a duplicate, failed at the exchange. Nothing left the account for it.",
                row.PayoutId, row.Id, row.ClientId);
    }

    /// <summary>
    /// A lookup did not find an <c>Unknown</c> row. The answers are kept as evidence for the person who
    /// decides: the times of two lookups that count, five minutes apart, and what the balance says. The row
    /// stays <c>Unknown</c> and keeps its hold.
    /// </summary>
    private async Task AbsentAsync(PayoutWithdrawalData row, IWithdrawals client, AccountData account, DateTimeOffset before, bool clocksAgree,
        DateTimeOffset? next, CancellationToken cancellationToken)
    {
        var counts = clocksAgree &&
                     !HasAbsenceEvidence(row) &&
                     row.ExternalId is null &&
                     row.RequestedAt is { } requestedAt &&
                     before >= requestedAt + ExchangeLookup.AbsenceWait &&
                     before <= row.LookupUntil &&
                     (account.KeyChangedAt is null || requestedAt >= account.KeyChangedAt);
        if (!counts)
        {
            await ScheduleAsync(row, next, countLookup: true);
            return;
        }
        if (row.AbsentSeenAt is not { } firstNull)
        {
            await ScheduleAsync(row, next, countLookup: true, absentSeenAt: before);
            return;
        }
        if (before < firstNull + MoneyRequests.SecondAbsenceAfter)
        {
            await ScheduleAsync(row, next, countLookup: true);
            return;
        }

        decimal balance;
        try
        {
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            IReadOnlyCollection<string> assets = [row.Asset];
            balance = (await client.GetBalancesAsync(assets, linked.Token))
                .Where(b => string.Equals(b.Asset, row.Asset, StringComparison.OrdinalIgnoreCase)).Sum(b => b.Available);
            await AccountBackoff.NoteAnsweredAsync(dbFactory, logger, row.HoldKey);
        }
        catch (Exception e)
        {
            await AccountBackoff.NoteFailureAsync(dbFactory, logger, row.HoldKey, e);
            logger.LogWarning(e, "Withdrawal {RowId}: the balance could not be read after the second lookup that did not find it.", row.Id);
            await ScheduleAsync(row, next, countLookup: true);
            return;
        }
        // What arrived since the request can hide what left: the balance is held against both.
        BalanceReading reading;
        try
        {
            reading = await credited.JudgeAsync(row.AccountKey, row.Asset, row.BalanceBefore, row.BalanceBeforeAt, balance, depositsReachWallet: true,
                cancellationToken);
        }
        catch (Exception e)
        {
            await AccountBackoff.NoteFailureAsync(dbFactory, logger, row.HoldKey, e);
            logger.LogWarning(e, "Withdrawal {RowId}: the deposits credited since the request could not be read after the second lookup that did not find it.", row.Id);
            await ScheduleAsync(row, next, countLookup: true);
            return;
        }
        var evidence = string.Format(CultureInfo.InvariantCulture, AbsentText, PayoutPlanner.ExchangeName(account.Exchange), At(firstNull), At(before)) +
                       (reading.Lower ? BalanceLowerText : reading.Objects ? BalanceHiddenText : BalanceNotLowerText);
        logger.LogWarning("Withdrawal {RowId} of payout {PayoutId} (client id {ClientId}): two lookups did not find it; {Asset} is {Balance} now and was {Before} before the request, and {Credited} was credited since. It stays unknown until a person decides.",
            row.Id, row.PayoutId, row.ClientId, row.Asset, balance, row.BalanceBefore, reading.Credited);
        await ScheduleAsync(row, next, countLookup: true, error: evidence);
    }

    /// <summary>What the evidence of two lookups that did not find a row ends with: what the balance said.</summary>
    private static readonly string[] BalanceEvidence = [BalanceNotLowerText, BalanceLowerText, BalanceHiddenText];

    /// <summary>True once the answers of two lookups that did not find the row are written on it.</summary>
    public static bool HasAbsenceEvidence(PayoutWithdrawalData row) =>
        row.State == PayoutWithdrawalState.Unknown && row.Error is { } error &&
        BalanceEvidence.Any(text => error.EndsWith(text, StringComparison.Ordinal));

    private static string At(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>When to look at the row again, by the rules of a withdrawal step.</summary>
    private static DateTimeOffset? NextLookup(PayoutWithdrawalData row, DateTimeOffset now) =>
        MoneyRequests.NextLookup(new SettlementStepData
        {
            Kind = SettlementStepKind.Withdraw,
            State = row.State == PayoutWithdrawalState.Unknown ? SettlementStepState.Unknown : SettlementStepState.Accepted,
            RequestedAt = row.RequestedAt,
            LookupUntil = row.LookupUntil
        }, now, row.LookupCount + 1);

    // ---- BTCPay's payout -----------------------------------------------------------------------

    /// <summary>
    /// Brings BTCPay's payout in step with the row, under the payout's lock: read, then mark,
    /// then note on the row what was written. A row that is still queued is taken back when the payout is no
    /// longer in progress for it. What cannot be repaired is noted on the row, where the pages find it.
    /// </summary>
    public async Task SyncAsync(string rowId, CancellationToken cancellationToken = default)
    {
        string? payoutId;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            payoutId = await db.PayoutWithdrawals.AsNoTracking().Where(w => w.Id == rowId).Select(w => w.PayoutId).FirstOrDefaultAsync(cancellationToken);
        if (payoutId is null)
            return;
        await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            await NamedLocks.TakeAsync(db, PayoutLock(payoutId), cancellationToken);
            var row = (await db.PayoutWithdrawals.FromSqlRaw(LockRow, rowId).ToListAsync(cancellationToken)).SingleOrDefault();
            if (row is null || row.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Duplicate)
                return false;
            var view = await gateway.GetAsync(row.StoreId, row.PayoutId, cancellationToken);
            var inProgressForRow = view is { State: PayoutState.InProgress } && PayoutProof.RowIdOf(view.Proof) == row.Id;
            var before = row.SyncedState;

            if (row.State == PayoutWithdrawalState.Queued && !inProgressForRow)
            {
                await EndAsync(db, row, PayoutWithdrawalState.TakenBack, PayoutChangedText, await db.NowAsync(cancellationToken));
                logger.LogWarning("Payout {PayoutId}: BTCPay no longer has it in progress for withdrawal {RowId}, which was not sent yet. The withdrawal is taken back.",
                    row.PayoutId, row.Id);
            }

            switch (row.State)
            {
                case PayoutWithdrawalState.Queued:
                    row.SyncedState = InProgressMark;
                    break;
                case PayoutWithdrawalState.Sending or PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown:
                    if (view is null)
                        row.SyncedState = MissingMark;
                    else if (view.State == PayoutState.Completed)
                        row.SyncedState = CompletedMark;
                    else if (view.State == PayoutState.Cancelled)
                        row.SyncedState = CancelledMark;
                    else if (inProgressForRow && ProofTxId(view) == TxIdOf(row))
                        row.SyncedState = InProgressMark;
                    else if (view.State is PayoutState.AwaitingPayment or PayoutState.InProgress &&
                             await gateway.MarkAsync(row.PayoutId, PayoutState.InProgress, PayoutProof.ToJson(row.Id, row.TxId), cancellationToken) == PayoutMarkResult.Ok)
                    {
                        row.SyncedState = InProgressMark;
                        if (!inProgressForRow)
                            logger.LogWarning("Payout {PayoutId} was {State} in BTCPay while withdrawal {RowId} is {RowState}. It is in progress for the withdrawal again.",
                                row.PayoutId, view.State, row.Id, row.State);
                    }
                    break;
                case PayoutWithdrawalState.Completed:
                    if (view is null)
                        row.SyncedState = MissingMark;
                    else if (view.State == PayoutState.Completed)
                        row.SyncedState = CompletedMark;
                    else if (view.State == PayoutState.Cancelled)
                        row.SyncedState = CancelledMark;
                    else if (view.State is PayoutState.AwaitingPayment or PayoutState.InProgress &&
                             await gateway.MarkAsync(row.PayoutId, PayoutState.Completed, PayoutProof.ToJson(row.Id, row.TxId), cancellationToken) == PayoutMarkResult.Ok)
                        row.SyncedState = CompletedMark;
                    break;
                default:
                    // Ended, and nothing left the account. The payout is set back only while it still
                    // carries this row's proof: another row may be paying it by now.
                    if (inProgressForRow)
                    {
                        if (await gateway.MarkAsync(row.PayoutId, PayoutState.AwaitingPayment, null, cancellationToken) == PayoutMarkResult.Ok)
                            row.SyncedState = AwaitingPaymentMark;
                    }
                    else if (view is null)
                        row.SyncedState = MissingMark;
                    else if (row.State == PayoutWithdrawalState.Failed && view.State == PayoutState.Completed)
                        row.SyncedState = CompletedMark;
                    else
                        row.SyncedState = NotOursMark;
                    break;
            }

            if (row.SyncedState != before)
            {
                // A difference that is new is shown again, whatever was noted before it.
                if ((row.SyncedState == CancelledMark && row.State is not PayoutWithdrawalState.Queued) ||
                    (row.SyncedState == CompletedMark && row.State == PayoutWithdrawalState.Failed))
                    row.NotedAt = null;
                if (row.SyncedState == CancelledMark && row.State is not PayoutWithdrawalState.Queued)
                    logger.LogError("Payout {PayoutId} is cancelled in BTCPay, and withdrawal {RowId} for it is {RowState}.", row.PayoutId, row.Id, row.State);
                else if (row.SyncedState == CompletedMark && row.State == PayoutWithdrawalState.Failed)
                    logger.LogError("Payout {PayoutId} is completed in BTCPay, and withdrawal {RowId} for it failed.", row.PayoutId, row.Id);
                else
                    logger.LogInformation("Payout {PayoutId}: withdrawal {RowId} is {RowState}; BTCPay's payout: {Synced}.", row.PayoutId, row.Id, row.State, row.SyncedState);
            }
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>The same, after a change of this process's own; a failure is left to the worker's next pass.</summary>
    private async Task TrySyncAsync(string rowId)
    {
        try
        {
            await SyncAsync(rowId, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Withdrawal {RowId}: BTCPay's payout could not be brought in step. It is tried again at the next pass.", rowId);
        }
    }

    // ---- Writing -------------------------------------------------------------------------------

    /// <summary>
    /// Writes an answer, of the call or of a lookup, into a row that is in one of the given states, in one
    /// transaction with the entries, the reservation, the hold and the marks it leads to. Null when the row
    /// changed meanwhile.
    /// </summary>
    private async Task<PayoutWithdrawalData?> WriteAnswerAsync(PayoutWithdrawalData row, Answer answer, PayoutWithdrawalState[] fromStates, bool leased)
    {
        var written = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            PayoutWithdrawalData? locked = null;
            foreach (var from in fromStates)
                locked ??= await LockAsync(db, row.Id, from, leased);
            if (locked is null)
                return null;
            var now = await db.NowAsync(CancellationToken.None);
            var oldState = locked.State;
            var newState = answer.State switch
            {
                SettlementStepState.Accepted => PayoutWithdrawalState.Accepted,
                SettlementStepState.Done => PayoutWithdrawalState.Completed,
                SettlementStepState.Failed => PayoutWithdrawalState.Failed,
                SettlementStepState.Refused => PayoutWithdrawalState.Refused,
                _ => PayoutWithdrawalState.Unknown
            };
            KeepFigures(locked, answer);
            if (newState != PayoutWithdrawalState.Unknown)
                locked.AnsweredAt ??= now;
            if (oldState != PayoutWithdrawalState.Sending)
                locked.LastLookupAt = now;
            if (newState != oldState)
            {
                locked.LookupCount = 0;
                locked.AbsentSeenAt = null;
            }
            switch (newState)
            {
                case PayoutWithdrawalState.Unknown:
                    locked.State = newState;
                    locked.Error = Cut(answer.Error);
                    locked.NextLookupAt = now;
                    locked.UpdatedAt = now;
                    break;
                case PayoutWithdrawalState.Accepted:
                    locked.State = newState;
                    locked.Error = Cut(answer.Error);
                    locked.NextLookupAt = now + MoneyRequests.FirstPoll(SettlementStepKind.Withdraw);
                    locked.UpdatedAt = now;
                    // Tracking a withdrawal the exchange took needs no hold.
                    await AccountLimits.ReleaseHoldAsync(db, locked.HoldKey, AccountLimits.PayoutHolder(locked.Id), CancellationToken.None);
                    break;
                case PayoutWithdrawalState.Completed:
                    locked.State = newState;
                    locked.Error = Cut(answer.Error);
                    locked.NextLookupAt = null;
                    locked.UpdatedAt = now;
                    await BookCompletedAsync(db, locked, now, decisionId: null, note: "");
                    await AccountLimits.ReleaseHoldAsync(db, locked.HoldKey, AccountLimits.PayoutHolder(locked.Id), CancellationToken.None);
                    break;
                default:
                    // The exchange's own word that nothing left: the row is not looked for again.
                    locked.LookupUntil = null;
                    await EndAsync(db, locked, newState, answer.Error, now);
                    break;
            }
            await db.SaveChangesAsync(CancellationToken.None);

            if (answer.KeyRefused)
                await db.Database.ExecuteSqlRawAsync(MarkKeyRefused, [locked.AccountId], CancellationToken.None);
            if (answer.RateLimited)
                await AccountLimits.NoteRateLimitedAsync(db, locked.HoldKey, CancellationToken.None);
            else if (answer.State is not SettlementStepState.Unknown)
                await AccountLimits.NoteAnsweredAsync(db, locked.HoldKey, CancellationToken.None);
            return locked;
        }, CancellationToken.None);
        if (written is null)
        {
            logger.LogWarning("Withdrawal {RowId}: the answer {State} was not written, because the row changed meanwhile.", row.Id, answer.State);
            return null;
        }
        // What BTCPay's payout said before the row ended stays on the row; the two are told together.
        if (written.State == PayoutWithdrawalState.Failed && written.SyncedState == CompletedMark)
            logger.LogError("Payout {PayoutId} is completed in BTCPay, and withdrawal {RowId} for it failed.", written.PayoutId, written.Id);
        else if (written.State == PayoutWithdrawalState.Completed && written.SyncedState == CancelledMark)
            logger.LogError("Payout {PayoutId} is cancelled in BTCPay, and withdrawal {RowId} for it is completed: the money left the account.",
                written.PayoutId, written.Id);
        if (written.State is not PayoutWithdrawalState.Unknown)
            await TrySyncAsync(written.Id);
        return written;
    }

    /// <summary>
    /// What an answer of the exchange says of a withdrawal is kept on its row: the exchange's id, its word
    /// for the state, the fee, the amount it lists for a completed withdrawal and the transaction. What an
    /// answer does not say stays as it was.
    /// </summary>
    internal static void KeepFigures(PayoutWithdrawalData row, Answer answer)
    {
        row.ExternalId = answer.ExternalId ?? row.ExternalId;
        row.RawStatus = answer.RawStatus ?? row.RawStatus;
        row.Fee = answer.Fee ?? row.Fee;
        row.ReportedAmount = answer.Received ?? row.ReportedAmount;
        row.TxId = answer.TxId ?? row.TxId;
    }

    /// <summary>
    /// Books a completed withdrawal: what left the account comes out of the row's part of the
    /// pool, and what the pool gave beyond that goes back to it. A withdrawal that completes after its
    /// reservation was given back takes the amount from the pool, which owes what it no longer has. Where
    /// more left the account than the row was confirmed with (a fee on top above the confirmed one), the
    /// pool pays that difference as far as it has it, and the entry says what it did not have.
    /// </summary>
    internal static async Task BookCompletedAsync(ExchangePayDbContext db, PayoutWithdrawalData row, DateTimeOffset now, string? decisionId, string note,
        decimal? left = null)
    {
        var held = row.FinishedAt is null;
        row.FinishedAt ??= now;
        if (row.PoolId is not { } poolId || row.PoolAmount <= 0m)
            return;
        if (await db.SettlementEntries.AnyAsync(e => e.PayoutWithdrawalId == row.Id && e.Kind == SettlementEntryKind.PayoutOut, CancellationToken.None))
            return;
        await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, poolId).AsNoTracking().ToListAsync(CancellationToken.None);
        // Where a person gave the amount that left the account, that figure stands for it.
        var took = left ?? Left(row);
        var booked = Math.Min(row.PoolAmount, took);
        if (held)
        {
            await db.Database.ExecuteSqlRawAsync(SettlementSql.TakeReserved, [poolId, row.PoolAmount], CancellationToken.None);
            if (row.PoolAmount > booked)
                await db.Database.ExecuteSqlRawAsync(SettlementLedger.Credit, [poolId, row.PoolAmount - booked], CancellationToken.None);
        }
        else
            await db.Database.ExecuteSqlRawAsync(SettlementLedger.Debit, [poolId, booked], CancellationToken.None);
        // The row holds no more in the pool than it was confirmed with. What left beyond that is taken
        // from what the pool has now, and never becomes a debt of the pool.
        if (took - Confirmed(row) is > 0m and var above)
        {
            var more = await SettlementSql.TakeAsFarAsAvailableAsync(db, poolId, above, CancellationToken.None);
            booked += more;
            if (more < above)
            {
                var missing = $"{Digits.Plain(above)} {row.Asset} more than confirmed left the account, {Digits.Plain(more)} of that booked";
                note = note.Length == 0 ? missing : $"{note}; {missing}";
            }
        }
        await db.Database.ExecuteSqlRawAsync(SettlementSql.AddPayoutEntry,
            [poolId, nameof(SettlementEntryKind.PayoutOut), -booked, row.Id, note, decisionId!], CancellationToken.None);
    }

    /// <summary>
    /// What a completed withdrawal took from the account: with the fee on top, the amount and the fee the
    /// exchange reports (the confirmed one when it reports none); with the fee out of the amount, the amount
    /// that was requested, whatever part of it the exchange calls its fee.
    /// </summary>
    internal static decimal Left(PayoutWithdrawalData row) =>
        row.FeeMode == PayoutFeeMode.OnTop ? row.PayoutAmount + (row.Fee ?? row.ConfirmedFee) : row.RequestAmount;

    /// <summary>
    /// Ends a row from which nothing left the account, inside the caller's transaction: its reservation goes
    /// back to the pool and its hold is freed, both in the same transaction that writes when it ended.
    /// </summary>
    internal static async Task EndAsync(ExchangePayDbContext db, PayoutWithdrawalData row, PayoutWithdrawalState state, string? why, DateTimeOffset now)
    {
        row.State = state;
        row.Error = Cut(why);
        row.NextLookupAt = null;
        row.UpdatedAt = now;
        if (row.FinishedAt is null)
        {
            row.FinishedAt = now;
            if (row.PoolId is { } poolId && row.PoolAmount > 0m)
            {
                await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, poolId).AsNoTracking().ToListAsync(CancellationToken.None);
                await db.Database.ExecuteSqlRawAsync(SettlementSql.ReturnReserved, [poolId, row.PoolAmount], CancellationToken.None);
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);
        await AccountLimits.ReleaseHoldAsync(db, row.HoldKey, AccountLimits.PayoutHolder(row.Id), CancellationToken.None);
    }

    /// <summary>A <c>Queued</c> row is not sent: it is taken back, and the payout awaits payment again.</summary>
    private async Task TakeBackAsync(PayoutWithdrawalData row, string why, Func<ExchangePayDbContext, Task>? alsoWrite = null)
    {
        var taken = await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            var locked = await LockAsync(db, row.Id, PayoutWithdrawalState.Queued, leased: true);
            if (locked is null)
                return false;
            await EndAsync(db, locked, PayoutWithdrawalState.TakenBack, why, await db.NowAsync(CancellationToken.None));
            if (alsoWrite is not null)
                await alsoWrite(db);
            return true;
        }, CancellationToken.None);
        if (!taken)
            return;
        logger.LogWarning("Payout {PayoutId}: withdrawal {RowId} was not sent and is taken back: {Reason}", row.PayoutId, row.Id, why);
        await TrySyncAsync(row.Id);
    }

    /// <summary>The row stays <c>Queued</c> and is tried again later.</summary>
    private async Task WaitAsync(PayoutWithdrawalData row, string why, DateTimeOffset? until = null, bool atOnce = false)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var now = await db.NowAsync(CancellationToken.None);
        var next = until ?? (atOnce ? now : now + MoneyRequests.RetryAfter);
        var owner = Owner;
        var note = Cut(why);
        await db.PayoutWithdrawals
            .Where(w => w.Id == row.Id && w.State == PayoutWithdrawalState.Queued && w.LeaseOwner == owner)
            .ExecuteUpdateAsync(set => set.SetProperty(w => w.NextLookupAt, next).SetProperty(w => w.Error, note), CancellationToken.None);
        if (row.Error != note)
            logger.LogInformation("Withdrawal {RowId} of payout {PayoutId} waits: {Reason}", row.Id, row.PayoutId, why);
    }

    /// <summary>Sets when the row is looked at next, and what the last lookup left, guarded by the row's state and the lease.</summary>
    private async Task ScheduleAsync(PayoutWithdrawalData row, DateTimeOffset? next, bool countLookup, DateTimeOffset? absentSeenAt = null,
        bool clearAbsence = false, string? error = null, string? externalId = null, string? rawStatus = null, string? txId = null, decimal? fee = null)
    {
        await SettlementSql.TransactAsync(dbFactory, async db =>
        {
            var locked = await LockAsync(db, row.Id, row.State, leased: true);
            if (locked is null)
                return false;
            var now = await db.NowAsync(CancellationToken.None);
            locked.NextLookupAt = next;
            if (countLookup)
            {
                locked.LookupCount++;
                locked.LastLookupAt = now;
            }
            if (absentSeenAt is not null)
                locked.AbsentSeenAt = absentSeenAt;
            else if (clearAbsence)
                locked.AbsentSeenAt = null;
            var changed = false;
            if (error is not null && locked.Error != error)
            {
                locked.Error = Cut(error);
                changed = true;
            }
            if (externalId is not null && locked.ExternalId != externalId)
            {
                locked.ExternalId = externalId;
                changed = true;
            }
            if (rawStatus is not null && locked.RawStatus != rawStatus)
            {
                locked.RawStatus = rawStatus;
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(txId) && locked.TxId != txId)
            {
                locked.TxId = txId;
                changed = true;
            }
            // The fee an exchange names for a withdrawal that is on its way is the most a person can know of
            // it should the exchange never report its end.
            if (fee is not null && locked.Fee != fee)
            {
                locked.Fee = fee;
                changed = true;
            }
            // A page's form is made for what a person saw; a lookup that found nothing new does not change that.
            if (changed)
                locked.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }, CancellationToken.None);
    }

    private async Task<PayoutWithdrawalData?> LockAsync(ExchangePayDbContext db, string rowId, PayoutWithdrawalState state, bool leased) =>
        (await (leased
            ? db.PayoutWithdrawals.FromSqlRaw(LockLeasedRow, rowId, state.ToString(), Owner)
            : db.PayoutWithdrawals.FromSqlRaw(LockRowInState, rowId, state.ToString())).ToListAsync(CancellationToken.None)).FirstOrDefault();

    private async Task<PayoutWithdrawalData?> ReadAsync(string rowId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.PayoutWithdrawals.AsNoTracking().FirstOrDefaultAsync(w => w.Id == rowId, cancellationToken);
    }

    /// <summary>An address as the log shows it.</summary>
    internal static string Short(string address) => AddressText.Short(address);

    internal static string? Cut(string? text) => text is { Length: > MaxErrorLength } ? text[..MaxErrorLength] : text;
}
