using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payments;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Which deposits of a store to list.</summary>
public sealed record DepositFilter
{
    public string? AccountId { get; init; }
    /// <summary>
    /// Only deposits on this exchange account, through whichever of the store's account rows they were
    /// first read. A page names an account by this, because it shows a deposit's account by it.
    /// </summary>
    public string? AccountKey { get; init; }
    public string? Asset { get; init; }
    public string? InvoiceId { get; init; }
    /// <summary>
    /// Only the deposits this text names: the deposits of the invoice with exactly this id, and the deposit
    /// with exactly this id at the exchange on one of the store's accounts. Exact because each of the two
    /// is then one look into an index, however many deposits there are; a part of an id is not searched for.
    /// </summary>
    public string? Search { get; init; }
    public AttributionKind? Attribution { get; init; }
    /// <summary>True: only deposits that belong to an invoice. False: only deposits nobody owns.</summary>
    public bool? Owned { get; init; }
    public DepositState? State { get; init; }
    /// <summary>True: only deposits a person set aside. False: only the others.</summary>
    public bool? SetAside { get; init; }
    /// <summary>Only deposits that wait for this (<see cref="DepositOutlook.NeedOf"/>).</summary>
    public DepositNeed? Need { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 50;
}

/// <param name="Ok">True when the deposit belongs to the invoice now.</param>
/// <param name="Deposit">The deposit as it stands after the decision. Null when nothing was credited.</param>
public sealed record AssignResult(bool Ok, string? Error, DepositData? Deposit)
{
    /// <summary>
    /// True when the deposit belongs to the invoice and its payment is not on record: writing it failed
    /// with an error, so that it is not known whether the invoice has it, or it is on the invoice and
    /// could not be noted on the deposit. The deposit stays with the invoice, and the payment is made up
    /// for like every other payment that was never written.
    /// </summary>
    public bool PaymentOwed => Ok && Deposit is { PaymentId: null };

    public static AssignResult Failed(string error) => new(false, error, null);
}

/// <summary>What became of an attempt to write the payment of a deposit that has an owner and no payment.</summary>
public enum PaymentWriteOutcome
{
    /// <summary>The payment is on the invoice now, and the deposit knows it.</summary>
    Written,
    /// <summary>
    /// The invoice had the payment already and only the deposit's note of it was missing. The note is
    /// written, with the status the payment has; the payment itself was not touched.
    /// </summary>
    Found,
    /// <summary>The deposit already had its payment on record: nothing was left to do.</summary>
    AlreadyWritten,
    /// <summary>No such deposit, or the store may not see it.</summary>
    NotFound,
    /// <summary>No invoice owns the deposit, so it has no payment to write.</summary>
    NoOwner,
    /// <summary>
    /// The exchange had not finished the deposit when it was last read. Its payment is written by a read
    /// that returns it, with what the exchange says at that moment, never from what is stored.
    /// </summary>
    NotFinal,
    /// <summary>The invoice or its payment method is gone; nothing was written.</summary>
    InvoiceUnavailable,
    /// <summary>A payment with the deposit's id exists on another invoice; nothing was written.</summary>
    Conflict,
    /// <summary>
    /// The invoice has the payment, written now or found there, and that could not be noted on the
    /// deposit, which still shows none. Trying again finds the payment and writes the note.
    /// </summary>
    NotNoted,
    /// <summary>Writing failed with an error. Whether anything was written is not known; trying again is safe.</summary>
    Failed
}

/// <param name="Deposit">The deposit as it stands after the attempt. Null when it was not found.</param>
public sealed record PaymentWriteResult(PaymentWriteOutcome Outcome, DepositData? Deposit)
{
    /// <summary>True when the deposit has its payment on record now.</summary>
    public bool Ok => Outcome is PaymentWriteOutcome.Written or PaymentWriteOutcome.Found or PaymentWriteOutcome.AlreadyWritten;
}

/// <summary>A deposit that belongs to an invoice, is final at the exchange and has no payment on record.</summary>
internal sealed record OwedDeposit(string Id, string AccountKey, DateTimeOffset FirstSeen);

/// <summary>What one read of an account's history changed.</summary>
public sealed record ProcessSummary(int Records, int NewDeposits, int Attributed, int PaymentsAdded, int PaymentsUpdated)
{
    public static ProcessSummary Empty { get; } = new(0, 0, 0, 0, 0);
}

/// <summary>
/// The deposits read from exchange accounts: stores them, decides whose they are, turns them into BTCPay
/// payments and follows their status. Also what the store's pages need: lists and manual assignment.
/// </summary>
public sealed class DepositService(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    IPaymentRecorder recorder,
    IInvoiceLookup invoices,
    ExchangePayAssets assets,
    TimeProvider time,
    ILogger<DepositService> logger,
    SettlementLedger ledger)
{
    public const int MaxPageSize = 200;
    /// <summary>
    /// The largest page of a list of deposits (<see cref="ListAsync"/>). A caller may ask for one deposit
    /// more than its page holds: that one tells it that another page follows, without counting the list.
    /// </summary>
    public const int MaxListPageSize = 500;
    private const int MaxTextLength = 512;

    // Whatever decides about a deposit or writes its payment runs one at a time per exchange account. A
    // write from what is stored (a person's decision, a payment that is made up for) then never works on
    // a row that a read of the account is changing at that moment, and never overtakes what that read
    // has just learnt from the exchange.
    private readonly KeyedLock _accountLocks = new();

    // ---- Reading -----------------------------------------------------------------------------

    /// <summary>
    /// Stores what an account's history returned and acts on it. Called with one read per account at a time.
    /// </summary>
    /// <param name="account">The account row the history was read through.</param>
    /// <param name="assets">The assets that were asked for. Records of other assets are ignored.</param>
    /// <param name="seenAt">When the read began. A deposit first returned by this read counts as seen then.</param>
    internal async Task<ProcessSummary> ProcessAsync(AccountData account, IReadOnlyCollection<string> assets,
        IReadOnlyList<DepositRecord> records, DateTimeOffset seenAt, CancellationToken cancellationToken = default)
    {
        // A main account never receives customer payments. What arrives there is the merchant's own money,
        // most of all the transfers this plugin sends to it, and none of it may ever be credited to an
        // invoice. So nothing of a main account's history is stored at all.
        if (account.Role == AccountRole.Main)
            return ProcessSummary.Empty;

        var wanted = new HashSet<string>(assets.Select(a => a.ToUpperInvariant()), StringComparer.Ordinal);
        var usable = records
            .Where(r => !string.IsNullOrWhiteSpace(r.DepositId) && !string.IsNullOrWhiteSpace(r.Asset) &&
                        wanted.Contains(r.Asset.ToUpperInvariant()))
            .GroupBy(r => r.DepositId, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(r => r.Timestamp).ThenBy(r => r.DepositId, StringComparer.Ordinal)
            .ToArray();
        if (usable.Length == 0)
            return ProcessSummary.Empty;

        seenAt = seenAt.ToUniversalTime();
        var accountKey = account.AccountKey;
        using var accountLock = await _accountLocks.AcquireAsync(accountKey, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = usable.Select(r => r.DepositId).ToArray();
        var existing = await db.Deposits
            .Where(d => d.AccountKey == accountKey && ids.Contains(d.DepositId))
            .ToDictionaryAsync(d => d.DepositId, StringComparer.Ordinal, cancellationToken);

        var touched = new List<Touched>(usable.Length);
        var added = 0;
        foreach (var record in usable)
        {
            if (existing.TryGetValue(record.DepositId, out var row))
            {
                touched.Add(new Touched(row, false, Apply(row, record, seenAt)));
            }
            else
            {
                row = new DepositData
                {
                    Id = AccountService.NewId(),
                    AccountId = account.Id,
                    AccountKey = accountKey,
                    DepositId = record.DepositId,
                    Asset = record.Asset.ToUpperInvariant(),
                    FirstSeen = seenAt
                };
                Apply(row, record, seenAt);
                db.Deposits.Add(row);
                touched.Add(new Touched(row, true, Change.None));
                added++;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        await TakeOverDecisionsAsync(db, touched, cancellationToken);

        var accounts = await db.Accounts.AsNoTracking().Where(a => a.AccountKey == accountKey)
            .ToDictionaryAsync(a => a.Id, StringComparer.Ordinal, cancellationToken);
        accounts[account.Id] = account;

        int attributed = 0, paymentsAdded = 0, paymentsUpdated = 0;

        // Deposits that already belong to an invoice keep it; only their status is followed.
        foreach (var item in touched.Where(t => t.Row.HasOwner))
        {
            switch (await FollowAsync(db, item.Row, item.Change, accounts, cancellationToken))
            {
                case PaymentRecordOutcome.Added: paymentsAdded++; break;
                case PaymentRecordOutcome.Updated: paymentsUpdated++; break;
            }
        }

        // A deposit a person set aside is not a payment: the rules do not look at it again.
        var unowned = touched.Where(t => !t.Row.HasOwner && t.Row.SetAsideAt is null).Select(t => t.Row).ToArray();
        if (unowned.Length > 0)
        {
            var reservations = await LoadReservationsAsync(db, accountKey, unowned, cancellationToken);
            var facts = reservations.Values.Select(r => r.ToFacts()).ToArray();
            var ownWithdrawals = await OwnWithdrawalTxIdsAsync(db, unowned, cancellationToken);
            foreach (var row in unowned)
            {
                // A deposit with the transaction id of a withdrawal this plugin sent is the merchant's own
                // money arriving, not a customer's payment. It is stored, the rules never credit it, and it
                // waits for a person like every other deposit nobody owns.
                if (row.TxId is { } txId && ownWithdrawals.Contains(txId))
                {
                    if (row.Attribution != AttributionKind.Unmatched || row.Reason != OwnWithdrawalReason)
                    {
                        await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == null).ExecuteUpdateAsync(s => s
                            .SetProperty(d => d.Attribution, AttributionKind.Unmatched)
                            .SetProperty(d => d.Reason, OwnWithdrawalReason), cancellationToken);
                        logger.LogInformation("Deposit {DepositId} on {AccountKey} was not credited to any invoice: {Reason}",
                            row.DepositId, accountKey, OwnWithdrawalReason);
                    }
                    continue;
                }
                var attribution = DepositAttributor.Attribute(ToFacts(row), facts);
                if (attribution.ReservationId is { } reservationId && reservations.TryGetValue(reservationId, out var reservation))
                {
                    if (!await TakeOwnershipAsync(db, row, reservation.StoreId, reservation.InvoiceId, reservation.PaymentMethodId,
                            reservation.Id, attribution.Kind, attribution.Reason, false, cancellationToken))
                        continue;
                    attributed++;
                    logger.LogInformation("Deposit {DepositId} on {AccountKey} belongs to invoice {InvoiceId} ({Kind})",
                        row.DepositId, accountKey, reservation.InvoiceId, attribution.Kind);
                    if (await RecordAsync(db, row, reservation, accounts, true, cancellationToken) == PaymentRecordOutcome.Added)
                        paymentsAdded++;
                }
                else if (row.Attribution != attribution.Kind || row.Reason != attribution.Reason)
                {
                    var kind = attribution.Kind;
                    var reason = attribution.Reason;
                    await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == null).ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.Attribution, kind)
                        .SetProperty(d => d.Reason, reason), cancellationToken);
                    if (row.Attribution is null)
                        logger.LogInformation("Deposit {DepositId} on {AccountKey} was not credited to any invoice: {Reason}",
                            row.DepositId, accountKey, reason);
                }
            }
        }
        return new ProcessSummary(usable.Length, added, attributed, paymentsAdded, paymentsUpdated);
    }

    /// <summary>The reason a deposit carries when it has the transaction id of a withdrawal this plugin sent.</summary>
    public const string OwnWithdrawalReason = "This is a withdrawal this plugin sent.";

    /// <summary>
    /// Which transaction ids of these deposits are those of withdrawals this plugin sent, from any account
    /// in any store of this server: transfers to a main account and payouts. Compared without regard to
    /// case, because two exchanges do not always write the same id the same way.
    /// </summary>
    private static async Task<HashSet<string>> OwnWithdrawalTxIdsAsync(ExchangePayDbContext db, IReadOnlyCollection<DepositData> rows,
        CancellationToken cancellationToken)
    {
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var txIds = rows.Where(r => !string.IsNullOrWhiteSpace(r.TxId)).Select(r => r.TxId!.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal).ToArray();
        if (txIds.Length == 0)
            return own;
        own.UnionWith(await db.SettlementSteps.AsNoTracking()
            .Where(s => s.Kind == SettlementStepKind.Withdraw && s.TxId != null && txIds.Contains(s.TxId.ToLower()))
            .Select(s => s.TxId!)
            .ToListAsync(cancellationToken));
        own.UnionWith(await db.PayoutWithdrawals.AsNoTracking()
            .Where(w => w.TxId != null && txIds.Contains(w.TxId.ToLower()))
            .Select(w => w.TxId!)
            .ToListAsync(cancellationToken));
        return own;
    }

    /// <summary>
    /// Crediting a deposit by hand takes no turn at the account, so on another server process it can fall
    /// between this read loading the deposit and saving what the exchange says now. The owner is then on
    /// the stored row and not on the copy this read works with, and the copy is read again. Such a deposit
    /// had its payment written from what was stored before this read: its payment is brought in line with
    /// what the exchange has just said, whatever this read changed on the row.
    /// </summary>
    private static async Task TakeOverDecisionsAsync(ExchangePayDbContext db, List<Touched> touched, CancellationToken cancellationToken)
    {
        var ids = touched.Where(t => !t.IsNew && !t.Row.HasOwner).Select(t => t.Row.Id).ToArray();
        if (ids.Length == 0)
            return;
        var owned = await db.Deposits.AsNoTracking().Where(d => ids.Contains(d.Id) && d.InvoiceId != null)
            .Select(d => d.Id).ToListAsync(cancellationToken);
        if (owned.Count == 0)
            return;
        for (var i = 0; i < touched.Count; i++)
        {
            var item = touched[i];
            if (item.Row.HasOwner || !owned.Contains(item.Row.Id, StringComparer.Ordinal))
                continue;
            await db.Entry(item.Row).ReloadAsync(cancellationToken);
            if (item.Row.HasOwner)
                touched[i] = item with { Change = Change.State | Change.Amount | Change.Info };
        }
    }

    [Flags]
    private enum Change
    {
        None = 0,
        State = 1,
        Amount = 2,
        Info = 4
    }

    private sealed record Touched(DepositData Row, bool IsNew, Change Change);

    private static Change Apply(DepositData row, DepositRecord record, DateTimeOffset seenAt)
    {
        var change = Change.None;
        if (row.State != record.State)
            change |= Change.State;
        if (row.Amount != record.Amount)
            change |= Change.Amount;
        var rawStatus = Cut(record.RawStatus) ?? "";
        var txId = Cut(record.TxId);
        if (!string.Equals(row.RawStatus, rawStatus, StringComparison.Ordinal) ||
            (txId is not null && !string.Equals(row.TxId, txId, StringComparison.Ordinal)))
            change |= Change.Info;

        row.State = record.State;
        row.Amount = record.Amount;
        row.RawStatus = rawStatus;
        row.Fee = record.Fee ?? row.Fee;
        row.IsInternal = record.IsInternal;
        // What the exchange told once is kept when a later answer leaves it out.
        row.TxId = txId ?? row.TxId;
        row.NetworkId = Cut(record.NetworkId) ?? row.NetworkId;
        row.Chain = Cut(record.Chain) ?? row.Chain;
        row.Address = Cut(record.Address) ?? row.Address;
        row.Memo = Cut(record.Memo) ?? row.Memo;
        row.Sender = Cut(record.From) ?? row.Sender;
        row.Timestamp = record.Timestamp.ToUniversalTime();
        row.LastSeen = seenAt;
        return change;
    }

    private static string? Cut(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = value.Trim();
        return value.Length <= MaxTextLength ? value : value[..MaxTextLength];
    }

    private static DepositFacts ToFacts(DepositData row) => new()
    {
        AccountKey = row.AccountKey,
        Asset = row.Asset,
        NetworkId = row.NetworkId,
        Amount = row.Amount,
        Timestamp = row.Timestamp,
        FirstSeen = row.FirstSeen
    };

    /// <summary>
    /// The reservations that can matter for the given deposits: every one that still holds its claim or
    /// gave it back recently enough. "Recently enough" reaches back to the oldest released reservation whose
    /// late window is still open, so that a newer reservation whose late window has closed is loaded too and
    /// an older invoice is not credited in its place.
    /// </summary>
    private static async Task<Dictionary<string, ReservationData>> LoadReservationsAsync(ExchangePayDbContext db, string accountKey,
        DepositData[] deposits, CancellationToken cancellationToken)
    {
        var assets = deposits.Select(d => d.Asset).Distinct(StringComparer.Ordinal).ToArray();
        var earliest = deposits.Min(d => DepositAttributor.Effective(ToFacts(d)));
        var ready = db.Reservations.AsNoTracking()
            .Where(r => r.AccountKey == accountKey && assets.Contains(r.Asset) && r.Address != null);
        var oldestOpenLateWindow = await ready
            .Where(r => r.ReleasedAt != null && r.LateUntil >= earliest)
            .MinAsync(r => r.ReleasedAt, cancellationToken);
        var cutoff = oldestOpenLateWindow is { } oldest && oldest < earliest ? oldest : earliest;
        return await ready
            .Where(r => r.ReleasedAt == null || r.ReleasedAt >= cutoff)
            .ToDictionaryAsync(r => r.Id, StringComparer.Ordinal, cancellationToken);
    }

    /// <summary>
    /// Makes an invoice the owner of a deposit, unless the deposit is no longer what the decision went by.
    /// The rules take a deposit that has no owner and that no person has set aside. A person takes one that
    /// has no owner and still has the state and the amount the person's request read: a decision by hand
    /// takes no turn at the account, so another server process can save, between that read and this write,
    /// that the exchange took the deposit back.
    /// </summary>
    private static async Task<bool> TakeOwnershipAsync(ExchangePayDbContext db, DepositData row, string storeId, string invoiceId,
        string paymentMethodId, string? reservationId, AttributionKind kind, string reason, bool manual, CancellationToken cancellationToken)
    {
        var free = db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == null);
        if (manual)
        {
            var state = row.State;
            var amount = row.Amount;
            free = free.Where(d => d.State == state && d.Amount == amount);
        }
        else
        {
            free = free.Where(d => d.SetAsideAt == null);
        }
        var updated = await free.ExecuteUpdateAsync(s => s
            .SetProperty(d => d.StoreId, storeId)
            .SetProperty(d => d.InvoiceId, invoiceId)
            .SetProperty(d => d.PaymentMethodId, paymentMethodId)
            .SetProperty(d => d.ReservationId, reservationId)
            .SetProperty(d => d.Attribution, kind)
            .SetProperty(d => d.Reason, reason)
            .SetProperty(d => d.AssignedManually, manual)
            .SetProperty(d => d.SetAsideAt, (DateTimeOffset?)null), cancellationToken);
        if (updated == 0)
            return false;
        row.SetAsideAt = null;
        row.StoreId = storeId;
        row.InvoiceId = invoiceId;
        row.PaymentMethodId = paymentMethodId;
        row.ReservationId = reservationId;
        row.Attribution = kind;
        row.Reason = reason;
        row.AssignedManually = manual;
        return true;
    }

    private DepositPayment ToPayment(DepositData row, ReservationData? reservation, IReadOnlyDictionary<string, AccountData> accounts)
    {
        accounts.TryGetValue(reservation?.AccountId ?? row.AccountId, out var account);
        account ??= accounts.GetValueOrDefault(row.AccountId);
        var networkId = row.NetworkId ?? reservation?.NetworkId;
        var now = time.GetUtcNow();
        return new DepositPayment
        {
            InvoiceId = row.InvoiceId!,
            PaymentMethodId = row.PaymentMethodId!,
            PaymentId = DepositPaymentMapping.PaymentId(row.AccountKey, row.DepositId),
            Asset = row.Asset,
            Amount = row.Amount,
            Status = DepositPaymentMapping.ToPaymentStatus(row.State),
            // An exchange clock that runs ahead must not put a payment in the future.
            ReceivedAt = row.Timestamp <= now ? row.Timestamp : row.FirstSeen,
            Destination = reservation?.Address ?? row.Address,
            AmountOffset = AmountOffset(row, reservation),
            Details = new ExchangePayPaymentDetails
            {
                Exchange = account?.Exchange ?? row.AccountKey.Split(':')[0],
                AccountId = account?.Id ?? row.AccountId,
                AccountLabel = account?.Label,
                NetworkId = networkId,
                NetworkName = networkId is null ? null : NetworkCatalog.DisplayName(networkId, row.Chain),
                DepositId = row.DepositId,
                TxId = row.TxId,
                Sender = row.Sender,
                IsInternal = row.IsInternal,
                State = row.State,
                RawStatus = row.RawStatus,
                Late = row.Attribution == AttributionKind.Late,
                AssignedManually = row.AssignedManually
            }
        };
    }

    /// <summary>
    /// In exact-amount mode the payer was asked for a few units more than the invoice costs, to tell the
    /// payment apart. Those units are not an overpayment. A deposit a person assigned counts in full.
    /// </summary>
    private decimal AmountOffset(DepositData row, ReservationData? reservation)
    {
        if (reservation is not { Mode: MatchMode.ExactAmount, AmountSlot: > 0 } || row.AssignedManually)
            return 0m;
        if (assets.Catalog.Find(row.Asset) is not { } asset)
            return 0m;
        var offset = reservation.AmountSlot * SlotAllocator.Unit(asset.ExactDecimals);
        return offset < row.Amount ? offset : 0m;
    }

    /// <summary>
    /// Writes the BTCPay payment of a deposit that has an owner and none on record. The payment's id is
    /// built from the account and the exchange's deposit id, so writing it again changes nothing, and it is
    /// written to the invoice that owns the deposit and to no other.
    /// </summary>
    /// <param name="fresh">
    /// True when <paramref name="row"/> is what the exchange has just said: a read is being processed. Only
    /// then may a payment that is found on the invoice be brought in line with the row. What is stored was
    /// true when it was read and may be out of date since (another server may have learnt more and written
    /// the payment by it), so a write from what is stored writes a payment that is missing, or notes the
    /// one that is there as it is, and never changes one.
    /// </param>
    /// <returns>
    /// What BTCPay Server answered. Null when writing failed with an error: whether anything was written is
    /// not known then, the deposit keeps its owner, and the next try finds out. After
    /// <see cref="PaymentRecordOutcome.Added"/> or <see cref="PaymentRecordOutcome.AlreadyRecorded"/> the
    /// row's <see cref="DepositData.PaymentId"/> says whether the payment could be noted on the deposit.
    /// </returns>
    private async Task<PaymentRecordOutcome?> RecordAsync(ExchangePayDbContext db, DepositData row, ReservationData? reservation,
        IReadOnlyDictionary<string, AccountData> accounts, bool fresh, CancellationToken cancellationToken)
    {
        var payment = ToPayment(row, reservation, accounts);
        PaymentRecordOutcome outcome;
        // The status the payment has on the invoice, which is what the deposit notes.
        RecordedPaymentStatus? actual = null;
        try
        {
            outcome = await recorder.AddAsync(payment, cancellationToken);
            if (outcome == PaymentRecordOutcome.Added)
                actual = payment.Status;
            else if (outcome == PaymentRecordOutcome.AlreadyRecorded)
            {
                if (fresh)
                    await recorder.UpdateAsync(payment, cancellationToken);
                actual = await recorder.FindAsync(payment, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The deposit keeps its owner. The payment is written by the next read that returns the
            // deposit, by the watcher's own tries for a deposit that is final, or by a person on its page.
            logger.LogError(ex, "Deposit {DepositId} of invoice {InvoiceId}: the payment could not be written", row.DepositId, row.InvoiceId);
            return null;
        }

        switch (outcome)
        {
            case PaymentRecordOutcome.Added:
            case PaymentRecordOutcome.AlreadyRecorded:
                if (actual is not { } status)
                {
                    // Found a moment ago, and gone now: the invoice was deleted in between.
                    logger.LogError("Deposit {DepositId} of invoice {InvoiceId}: the invoice had the payment, and has it no longer. Nothing was noted on the deposit.",
                        row.DepositId, row.InvoiceId);
                    return null;
                }
                try
                {
                    if (!await NoteAsync(db, row, payment.PaymentId, status, fresh))
                        return outcome;
                }
                catch (Exception ex)
                {
                    // The invoice has its payment; only the note of it on the deposit is missing. The next
                    // try finds the payment under its id and writes the note, and nothing twice.
                    logger.LogError(ex, "Deposit {DepositId} of invoice {InvoiceId}: the payment is on the invoice, but that could not be noted on the deposit. It is noted at the next try.",
                        row.DepositId, row.InvoiceId);
                    return outcome;
                }
                await SyncLedgerAsync(row);
                if (outcome == PaymentRecordOutcome.Added && row.State == DepositState.Held)
                    await WriteHeldLogAsync(row, payment.Details.Exchange, cancellationToken);
                break;
            case PaymentRecordOutcome.Conflict:
                logger.LogError("Deposit {DepositId} was matched to invoice {InvoiceId}, but a payment with its id exists on another invoice. Nothing was credited.",
                    row.DepositId, row.InvoiceId);
                break;
            default:
                logger.LogWarning("Deposit {DepositId} was matched to invoice {InvoiceId}, but the invoice can't take the payment (deleted, or the payment method was removed).",
                    row.DepositId, row.InvoiceId);
                break;
        }
        return outcome;
    }

    private const int NoteTries = 3;

    /// <summary>
    /// Notes on a deposit that its payment is on the invoice, and with which status. The note is written
    /// only where the row still is what the write went by: the same invoice's, and without a note that
    /// this one may not replace. What a read has just learnt may replace a note of the same payment; what
    /// is stored may not. When no row took the note, the row is read again: another server may have noted
    /// the payment meanwhile (its note is taken over), or the deposit is no longer the invoice's (nothing
    /// is noted, and an error says so). Not cancelled with the request that led here: the payment is on
    /// the invoice at this point, and the note belongs to it.
    /// </summary>
    /// <returns>True when the deposit has the payment on record now.</returns>
    private async Task<bool> NoteAsync(ExchangePayDbContext db, DepositData row, string paymentId, RecordedPaymentStatus actual, bool replace)
    {
        var status = actual.ToString();
        var invoiceId = row.InvoiceId;
        for (var attempt = 0; attempt < NoteTries; attempt++)
        {
            var noted = await db.Deposits
                .Where(d => d.Id == row.Id && d.InvoiceId == invoiceId && (d.PaymentId == null || (replace && d.PaymentId == paymentId)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.PaymentId, paymentId)
                    .SetProperty(d => d.PaymentStatus, status), CancellationToken.None);
            if (noted > 0)
            {
                row.PaymentId = paymentId;
                row.PaymentStatus = status;
                return true;
            }
            var current = await db.Deposits.AsNoTracking().Where(d => d.Id == row.Id)
                .Select(d => new { d.InvoiceId, d.PaymentId, d.PaymentStatus })
                .FirstOrDefaultAsync(CancellationToken.None);
            if (current is null || !string.Equals(current.InvoiceId, invoiceId, StringComparison.Ordinal))
            {
                logger.LogError("Deposit {DepositId}: its payment is on invoice {InvoiceId}, but the deposit no longer belongs to that invoice ({Now}). Nothing was noted on the deposit. Have a look at both before the deposit is credited anywhere.",
                    row.DepositId, invoiceId, current is null ? "it is gone" : current.InvoiceId is null ? "it has no invoice" : $"it belongs to invoice {current.InvoiceId}");
                return false;
            }
            if (string.Equals(current.PaymentId, paymentId, StringComparison.Ordinal))
            {
                // Noted meanwhile by another server, which knew the payment as it is or better.
                row.PaymentId = paymentId;
                row.PaymentStatus = current.PaymentStatus;
                return true;
            }
            if (current.PaymentId is not null)
            {
                logger.LogError("Deposit {DepositId} of invoice {InvoiceId}: the deposit has another payment on record ({Noted}) than the one on the invoice ({PaymentId}). Nothing was noted.",
                    row.DepositId, invoiceId, current.PaymentId, paymentId);
                return false;
            }
            // The row is what the write went by after all: it changed and changed back in between. Once more.
        }
        logger.LogError("Deposit {DepositId} of invoice {InvoiceId}: the payment is on the invoice, but the deposit kept changing while that was noted. It is noted at the next try.",
            row.DepositId, invoiceId);
        return false;
    }

    /// <summary>
    /// True when the payment status noted on a deposit is the one its state calls for. A payment BTCPay
    /// Server counts as settled stays settled while the exchange repeats an older, unfinished status.
    /// </summary>
    public static bool PaymentInLine(DepositState state, string? paymentStatus)
    {
        var wanted = DepositPaymentMapping.ToPaymentStatus(state);
        return paymentStatus == wanted.ToString() ||
               (wanted == RecordedPaymentStatus.Processing && paymentStatus == nameof(RecordedPaymentStatus.Settled));
    }

    /// <summary>
    /// The deposits of invoices whose payment can still change: the exchange has not finished the deposit,
    /// or it has and the payment on record is not the one the deposit's state calls for, because the
    /// payment could not be brought up to date when the exchange last changed what it says. That goes
    /// both ways: a payment that still waits or still counts for a deposit the exchange took back, and
    /// one that does not count for a deposit the exchange settled after all. A read of the account that
    /// returns the deposit brings the payment in line (<see cref="PaymentInLine"/>).
    /// </summary>
    /// <remarks>
    /// The index <see cref="ExchangePayDbContext.UnfinishedIndex"/> holds exactly these deposits, and its
    /// condition is this one written in SQL the way it is sent to the database. PostgreSQL uses the index
    /// only while the two say the same, so a change here is a change of the index as well, in the model,
    /// the migration and its snapshot; <c>QueryPlanTests</c> fails when it is forgotten.
    /// </remarks>
    internal static readonly System.Linq.Expressions.Expression<Func<DepositData, bool>> PaymentCanChange = d =>
        d.InvoiceId != null &&
        (d.State == DepositState.Pending || d.State == DepositState.Processing || d.State == DepositState.Held ||
         (d.PaymentId != null &&
          ((d.State == DepositState.Settled && d.PaymentStatus != nameof(RecordedPaymentStatus.Settled)) ||
           (d.State == DepositState.Failed && d.PaymentStatus != nameof(RecordedPaymentStatus.Unaccounted)))));

    /// <summary>Brings the payment of an owned deposit in line with what the exchange says now.</summary>
    private async Task<PaymentRecordOutcome?> FollowAsync(ExchangePayDbContext db, DepositData row, Change change,
        IReadOnlyDictionary<string, AccountData> accounts, CancellationToken cancellationToken)
    {
        ReservationData? reservation = row.ReservationId is null
            ? null
            : await db.Reservations.AsNoTracking().FirstOrDefaultAsync(r => r.Id == row.ReservationId, cancellationToken);
        if (row.PaymentId is null)
            return await RecordAsync(db, row, reservation, accounts, true, cancellationToken);

        if (change == Change.None && PaymentInLine(row.State, row.PaymentStatus))
            return null;
        var payment = ToPayment(row, reservation, accounts);
        PaymentRecordOutcome outcome;
        // The status the payment has after the update: BTCPay Server keeps a settled payment settled
        // when the exchange repeats an older status, so it is read, not assumed.
        RecordedPaymentStatus? actual = null;
        try
        {
            outcome = await recorder.UpdateAsync(payment, cancellationToken);
            if (outcome == PaymentRecordOutcome.Updated)
                actual = await recorder.FindAsync(payment, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Deposit {DepositId} of invoice {InvoiceId}: the payment could not be updated", row.DepositId, row.InvoiceId);
            return null;
        }
        if (outcome != PaymentRecordOutcome.Updated || actual is null)
        {
            logger.LogWarning("Deposit {DepositId} of invoice {InvoiceId} changed to {State}, but its payment could not be updated ({Outcome}).",
                row.DepositId, row.InvoiceId, row.State, outcome);
            return null;
        }
        var status = actual.Value.ToString();
        if (row.PaymentStatus != status)
        {
            logger.LogInformation("Deposit {DepositId} of invoice {InvoiceId} is now {State}: payment {PaymentStatus}",
                row.DepositId, row.InvoiceId, row.State, status);
            var invoiceId = row.InvoiceId;
            var paymentId = row.PaymentId;
            try
            {
                // Only on the row this update went by; not cancelled with the read, because the payment
                // has changed at this point and the note belongs to it.
                await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == invoiceId && d.PaymentId == paymentId)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.PaymentStatus, status), CancellationToken.None);
                row.PaymentStatus = status;
            }
            catch (Exception ex)
            {
                // The deposit then has a status on record that its state does not call for, which is what
                // the watcher looks for: the next read of the account notes it.
                logger.LogError(ex, "Deposit {DepositId} of invoice {InvoiceId}: the payment is {PaymentStatus} now, but that could not be noted on the deposit. It is noted at the next read.",
                    row.DepositId, row.InvoiceId, status);
                return outcome;
            }
        }
        await SyncLedgerAsync(row);
        if (change.HasFlag(Change.State) && row.State == DepositState.Held)
            await WriteHeldLogAsync(row, payment.Details.Exchange, cancellationToken);
        return outcome;
    }

    /// <summary>
    /// Brings the settlement ledger in line with an owned deposit whose payment was just written or
    /// changed. Every way a payment is written ends here: a read that credits a deposit or follows it, a
    /// payment that is made up for, and a deposit a person assigned. Not cancelled with the request that
    /// led here, because the payment has changed at this point. A failure changes nothing about the
    /// payment: the ledger's sweep finds the deposit within five minutes.
    /// </summary>
    private async Task SyncLedgerAsync(DepositData row)
    {
        try
        {
            await ledger.SyncDepositAsync(row.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Deposit {DepositId} of invoice {InvoiceId}: the settlement ledger could not be brought in line with it now. The ledger's sweep does it.",
                row.DepositId, row.InvoiceId);
        }
    }

    private async Task WriteHeldLogAsync(DepositData row, string? exchangeId, CancellationToken cancellationToken)
    {
        var exchange = ExchangeRegistry.Find(exchangeId)?.DisplayName ?? "the exchange";
        try
        {
            await recorder.WriteInvoiceLogAsync(row.InvoiceId!,
                $"{exchange} is holding deposit {row.DepositId} ({row.Amount} {row.Asset}) until the account owner acts. " +
                $"Sign in to {exchange} and complete what it asks for (for example a travel-rule form). The payment stays pending until then.",
                true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Invoice {InvoiceId}: the note about a held deposit could not be written", row.InvoiceId);
        }
    }

    // ---- Payments that were never written ----------------------------------------------------------

    /// <summary>
    /// True for a state the exchange will not change any more. Only then is a payment written from what
    /// is stored: for a deposit the exchange has not finished, what is stored may be out of date, and its
    /// payment is written by a read that returns it.
    /// </summary>
    public static bool IsFinal(DepositState state) => state is DepositState.Settled or DepositState.Failed;

    /// <summary>
    /// The deposits that belong to an invoice, are final at the exchange and have no payment on record,
    /// oldest first: a write to BTCPay Server failed or was interrupted (its database could not be
    /// reached, this server stopped between giving the deposit its owner and writing the payment, or
    /// the payment was written and could not be noted here). A deposit the exchange has not finished is
    /// not among them: the watcher reads its account until the exchange has finished it, and that read
    /// writes the payment. All of them are returned, on purpose without a limit: a caller that took the
    /// oldest few only would try the same few again every time while they cannot be written, and never
    /// reach the ones behind them. A row here is two ids and a time, and the rows are few: deposits
    /// first seen after <paramref name="firstSeenAfter"/> whose payment's write was lost.
    /// </summary>
    /// <param name="firstSeenAfter">Only deposits first seen after this time.</param>
    internal async Task<IReadOnlyList<OwedDeposit>> ListOwedAsync(DateTimeOffset firstSeenAfter, CancellationToken cancellationToken = default)
    {
        firstSeenAfter = firstSeenAfter.ToUniversalTime();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Deposits.AsNoTracking()
            .Where(d => d.InvoiceId != null && d.PaymentId == null && d.FirstSeen > firstSeenAfter &&
                        (d.State == DepositState.Settled || d.State == DepositState.Failed))
            .OrderBy(d => d.FirstSeen).ThenBy(d => d.Id)
            .Select(d => new { d.Id, d.AccountKey, d.FirstSeen })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new OwedDeposit(r.Id, r.AccountKey, r.FirstSeen)).ToArray();
    }

    /// <summary>
    /// Writes the payment of a deposit that belongs to an invoice of the store and has none on record,
    /// because a person asked for it on the deposit's page.
    /// </summary>
    /// <param name="depositId">The id of the deposit row, as returned by the lists.</param>
    public Task<PaymentWriteResult> WritePaymentAsync(string storeId, string depositId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(depositId);
        return WriteOwedAsync(storeId, depositId, cancellationToken);
    }

    /// <summary>The same for the watcher, which makes up for such payments by itself, whichever store they belong to.</summary>
    internal Task<PaymentWriteResult> WriteOwedPaymentAsync(string depositId, CancellationToken cancellationToken = default) =>
        WriteOwedAsync(null, depositId, cancellationToken);

    /// <summary>
    /// Writes the payment a deposit should have had since it got its owner. The deposit stays with the
    /// invoice that owns it whatever happens here, the payment has the id it would have had from the
    /// start (so a payment that was written and not noted is found, not written again), and a deposit
    /// the exchange rejected becomes what it would have become then: a payment that does not count.
    /// </summary>
    private async Task<PaymentWriteResult> WriteOwedAsync(string? storeId, string depositId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var visible = storeId is null ? db.Deposits.AsNoTracking() : Visible(db, storeId);
        var row = await visible.FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null)
            return new PaymentWriteResult(PaymentWriteOutcome.NotFound, null);
        // Read once more behind the lock: a read of the account may have written the payment meanwhile,
        // or learnt that the exchange changed its mind about the deposit.
        using var accountLock = await _accountLocks.AcquireAsync(row.AccountKey, cancellationToken);
        row = await visible.FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null)
            return new PaymentWriteResult(PaymentWriteOutcome.NotFound, null);
        if (!row.HasOwner)
            return new PaymentWriteResult(PaymentWriteOutcome.NoOwner, row);
        if (row.PaymentId is not null)
            return new PaymentWriteResult(PaymentWriteOutcome.AlreadyWritten, row);
        if (!IsFinal(row.State))
            return new PaymentWriteResult(PaymentWriteOutcome.NotFinal, row);

        var reservation = row.ReservationId is null
            ? null
            : await db.Reservations.AsNoTracking().FirstOrDefaultAsync(r => r.Id == row.ReservationId, cancellationToken);
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.AccountKey == row.AccountKey)
            .ToDictionaryAsync(a => a.Id, StringComparer.Ordinal, cancellationToken);
        // From what is stored: a payment that is missing is written, one that is there is left as it is.
        var outcome = await RecordAsync(db, row, reservation, accounts, false, cancellationToken);
        switch (outcome)
        {
            case PaymentRecordOutcome.Added when row.PaymentId is not null:
                logger.LogInformation("Deposit {DepositId} of invoice {InvoiceId}: the payment that was missing is written ({Status})",
                    row.DepositId, row.InvoiceId, row.PaymentStatus);
                return new PaymentWriteResult(PaymentWriteOutcome.Written, row);
            case PaymentRecordOutcome.AlreadyRecorded when row.PaymentId is not null:
                logger.LogInformation("Deposit {DepositId} of invoice {InvoiceId}: the invoice had the payment already ({Status}); that is noted on the deposit now",
                    row.DepositId, row.InvoiceId, row.PaymentStatus);
                return new PaymentWriteResult(PaymentWriteOutcome.Found, row);
            case PaymentRecordOutcome.Conflict:
                return new PaymentWriteResult(PaymentWriteOutcome.Conflict, row);
            case PaymentRecordOutcome.InvoiceUnavailable:
                return new PaymentWriteResult(PaymentWriteOutcome.InvoiceUnavailable, row);
            case PaymentRecordOutcome.Added or PaymentRecordOutcome.AlreadyRecorded:
                // The payment is on the invoice, and the deposit could not be given the note of it.
                return new PaymentWriteResult(PaymentWriteOutcome.NotNoted, row);
            default:
                // An error while writing: the invoice may have the payment or not.
                return new PaymentWriteResult(PaymentWriteOutcome.Failed, row);
        }
    }

    /// <summary>
    /// What each of the given deposits still waits for and what the server does about it by itself
    /// (<see cref="DepositOutlook"/>), by deposit row id. Asks the database only when one of them waits
    /// for something: which of their exchange accounts have a key that works, and what the watcher reads
    /// those accounts for on behalf of invoices.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DepositOutlook>> OutlookAsync(IReadOnlyCollection<DepositData> rows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var now = time.GetUtcNow();
        var usable = new HashSet<string>(StringComparer.Ordinal);
        var reads = new Dictionary<string, InvoiceReads>(StringComparer.Ordinal);
        var keys = rows.Where(d => DepositOutlook.NeedOf(d) != DepositNeed.Nothing).Select(d => d.AccountKey)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length > 0)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // The same two questions the watcher asks when it decides which accounts to read.
            usable.UnionWith(await db.Accounts.AsNoTracking()
                .Where(a => keys.Contains(a.AccountKey) && a.AuthFailedAt == null)
                .Select(a => a.AccountKey).Distinct().ToListAsync(cancellationToken));
            var groups = await db.Reservations.AsNoTracking()
                .Where(r => keys.Contains(r.AccountKey) && r.Address != null && (r.Active || r.LateUntil > now))
                .GroupBy(r => new { r.AccountKey, r.Asset })
                .Select(g => new { g.Key.AccountKey, g.Key.Asset, From = g.Min(r => r.From) })
                .ToListAsync(cancellationToken);
            foreach (var account in groups.GroupBy(g => g.AccountKey, StringComparer.Ordinal))
                reads[account.Key] = new InvoiceReads(account.Select(g => g.Asset).ToHashSet(StringComparer.Ordinal), account.Min(g => g.From));
        }
        var result = new Dictionary<string, DepositOutlook>(StringComparer.Ordinal);
        foreach (var row in rows)
            result[row.Id] = DepositOutlook.Of(row, now, usable.Contains(row.AccountKey), reads.GetValueOrDefault(row.AccountKey));
        return result;
    }

    /// <summary>
    /// How many of the store's deposits that wait for <paramref name="need"/> the watcher does nothing for
    /// by itself: the ones whose <see cref="DepositOutlook.Until"/> is null, counted by the database. A read
    /// of the account for an invoice can still return such a deposit (<see cref="DepositOutlook.WithInvoiceReads"/>).
    /// </summary>
    public async Task<int> CountLeftAloneAsync(string storeId, DepositNeed need, CancellationToken cancellationToken = default)
    {
        if (need is not (DepositNeed.Payment or DepositNeed.Read))
            return 0;
        // DepositOutlook.Of, which says what the watcher does: both of its bounds count from the first read.
        var now = time.GetUtcNow();
        var since = now - DepositWatcher.FollowLimit;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var waiting = Filter(Visible(db, storeId), new DepositFilter { Need = need });
        // A missing payment is written from what is stored: no key is needed for that.
        if (need == DepositNeed.Payment)
            return await waiting.Where(d => d.FirstSeen <= since).CountAsync(cancellationToken);
        var reach = now - DepositWatcher.FollowReach;
        // An account is read while any store has a key for it that the exchange did not refuse.
        var usable = db.Accounts.Where(a => a.AuthFailedAt == null).Select(a => a.AccountKey);
        return await waiting
            .Where(d => !(d.FirstSeen > since && d.Timestamp >= reach && usable.Contains(d.AccountKey)))
            .CountAsync(cancellationToken);
    }

    // ---- Store-facing queries --------------------------------------------------------------------

    /// <summary>
    /// The deposits a store may see, newest first: the ones credited to its invoices, and the ownerless ones
    /// on its exchange accounts.
    /// </summary>
    public async Task<IReadOnlyList<DepositData>> ListAsync(string storeId, DepositFilter? filter = null, CancellationToken cancellationToken = default)
    {
        filter ??= new DepositFilter();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = Filter(Visible(db, storeId), filter, await SearchedAccountsAsync(db, storeId, filter, cancellationToken));
        return await query
            .OrderByDescending(d => d.FirstSeen).ThenBy(d => d.Id)
            .Skip(Math.Max(0, filter.Skip)).Take(Math.Clamp(filter.Take, 1, MaxListPageSize + 1))
            .ToListAsync(cancellationToken);
    }

    public async Task<int> CountAsync(string storeId, DepositFilter? filter = null, CancellationToken cancellationToken = default)
    {
        filter ??= new DepositFilter();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await Filter(Visible(db, storeId), filter, await SearchedAccountsAsync(db, storeId, filter, cancellationToken))
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// The store's exchange accounts, read only for a search (<see cref="DepositFilter.Search"/>): the
    /// exchange's id of a deposit is unique within its account and indexed together with it, so the search
    /// names the accounts it looks in.
    /// </summary>
    private static async Task<string[]> SearchedAccountsAsync(ExchangePayDbContext db, string storeId, DepositFilter filter,
        CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(filter.Search)
            ? []
            : await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId).Select(a => a.AccountKey).Distinct().ToArrayAsync(cancellationToken);

    /// <summary>
    /// Deposits on the store's accounts that no invoice owns and no person set aside: the list a person
    /// decides from.
    /// </summary>
    public Task<IReadOnlyList<DepositData>> ListUnmatchedAsync(string storeId, int skip = 0, int take = 50, CancellationToken cancellationToken = default) =>
        ListAsync(storeId, new DepositFilter { Owned = false, SetAside = false, Skip = skip, Take = take }, cancellationToken);

    public async Task<DepositData?> GetAsync(string storeId, string depositId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
    }

    private static IQueryable<DepositData> Visible(ExchangePayDbContext db, string storeId)
    {
        var keys = db.Accounts.Where(a => a.StoreId == storeId).Select(a => a.AccountKey);
        return db.Deposits.AsNoTracking()
            .Where(d => d.StoreId == storeId || (d.StoreId == null && keys.Contains(d.AccountKey)));
    }

    /// <param name="searchedAccounts">The exchange accounts a search looks in (<see cref="SearchedAccountsAsync"/>).</param>
    private static IQueryable<DepositData> Filter(IQueryable<DepositData> query, DepositFilter filter, string[]? searchedAccounts = null)
    {
        if (filter.AccountId is { } accountId)
            query = query.Where(d => d.AccountId == accountId);
        if (filter.AccountKey is { } accountKey)
            query = query.Where(d => d.AccountKey == accountKey);
        if (!string.IsNullOrEmpty(filter.Search))
        {
            var text = filter.Search;
            var keys = searchedAccounts ?? [];
            // Both sides are equalities on the first columns of an index (the invoice id; the account
            // with the exchange's id), so PostgreSQL looks both up and reads no other deposit.
            query = query.Where(d => d.InvoiceId == text || (keys.Contains(d.AccountKey) && d.DepositId == text));
        }
        if (filter.Asset is { } asset)
        {
            asset = asset.ToUpperInvariant();
            query = query.Where(d => d.Asset == asset);
        }
        if (filter.InvoiceId is { } invoiceId)
            query = query.Where(d => d.InvoiceId == invoiceId);
        if (filter.Attribution is { } attribution)
            query = query.Where(d => d.Attribution == attribution);
        if (filter.Owned is { } owned)
            query = owned ? query.Where(d => d.InvoiceId != null) : query.Where(d => d.InvoiceId == null);
        if (filter.State is { } state)
            query = query.Where(d => d.State == state);
        if (filter.SetAside is { } setAside)
            query = setAside ? query.Where(d => d.SetAsideAt != null) : query.Where(d => d.SetAsideAt == null);
        // The same three answers as DepositOutlook.NeedOf, asked of the database.
        query = filter.Need switch
        {
            DepositNeed.Payment => query.Where(d => d.InvoiceId != null && d.PaymentId == null &&
                                                    (d.State == DepositState.Settled || d.State == DepositState.Failed)),
            DepositNeed.Read => query.Where(PaymentCanChange),
            DepositNeed.Nothing => query.Where(d => d.InvoiceId == null ||
                                                    (d.PaymentId != null &&
                                                     ((d.State == DepositState.Settled && d.PaymentStatus == nameof(RecordedPaymentStatus.Settled)) ||
                                                      (d.State == DepositState.Failed && d.PaymentStatus == nameof(RecordedPaymentStatus.Unaccounted))))),
            _ => query
        };
        if (filter.From is { } from)
        {
            from = from.ToUniversalTime();
            query = query.Where(d => d.FirstSeen >= from);
        }
        if (filter.To is { } to)
        {
            to = to.ToUniversalTime();
            query = query.Where(d => d.FirstSeen <= to);
        }
        return query;
    }

    // ---- What a person decides -----------------------------------------------------------------

    /// <summary>How far back from a deposit an invoice may have asked for it and still be suggested.</summary>
    public static readonly TimeSpan CandidateReach = TimeSpan.FromDays(7);

    /// <summary>
    /// The reservations of the store's invoices that asked for the deposit's asset in the days before it
    /// arrived, newest first and one per invoice: the invoices a person most likely means. A suggestion,
    /// never a decision.
    /// </summary>
    public async Task<IReadOnlyList<ReservationData>> FindCandidatesAsync(string storeId, DepositData deposit, int take = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        var arrived = DepositAttributor.Effective(ToFacts(deposit));
        var from = arrived - CandidateReach;
        var to = arrived + DepositAttributor.ClockSkew;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Reservations.AsNoTracking()
            .Where(r => r.StoreId == storeId && r.Asset == deposit.Asset && r.Address != null && r.From >= from && r.From <= to)
            .OrderByDescending(r => r.From).ThenBy(r => r.Id)
            .Take(MaxPageSize)
            .ToListAsync(cancellationToken);
        return rows
            .GroupBy(r => r.InvoiceId, StringComparer.Ordinal)
            // The reservation on the account the deposit arrived in says most about the invoice.
            .Select(g => g.OrderByDescending(r => r.AccountKey == deposit.AccountKey).ThenByDescending(r => r.From).First())
            .OrderByDescending(r => r.From).ThenBy(r => r.Id, StringComparer.Ordinal)
            .Take(Math.Clamp(take, 1, MaxPageSize))
            .ToArray();
    }

    /// <summary>The assets invoices of the store have asked for through this plugin, each named once.</summary>
    public async Task<IReadOnlyList<string>> ReservedAssetsAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // Asked one asset at a time, each time for the first one after the asset found last: every answer
        // is one look into an index, so this costs as much as the store has assets. "Which assets" asked in
        // one statement goes through every reservation the store ever had, and this is asked for every look
        // at the deposits.
        var assets = new List<string>();
        var found = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var query = db.Reservations.AsNoTracking().Where(r => r.StoreId == storeId);
            if (assets.Count > 0)
            {
                var last = assets[^1];
                query = query.Where(r => string.Compare(r.Asset, last) > 0);
            }
            var next = await query.OrderBy(r => r.Asset).Select(r => r.Asset).FirstOrDefaultAsync(cancellationToken);
            // An asset named twice would mean the database orders texts in a way that cannot be walked: stop then.
            if (next is null || !found.Add(next))
                return assets;
            assets.Add(next);
        }
    }

    /// <summary>
    /// Sets an ownerless deposit aside because a person said it is not a payment for an invoice, or puts
    /// it back among the deposits that wait for a decision.
    /// </summary>
    /// <returns>False when the store can't see the deposit or an invoice owns it.</returns>
    public async Task<bool> SetAsideAsync(string storeId, string depositId, bool aside, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(depositId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null || row.HasOwner)
            return false;
        DateTimeOffset? at = aside ? row.SetAsideAt ?? time.GetUtcNow() : null;
        var updated = await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.SetAsideAt, at), cancellationToken);
        if (updated > 0)
            logger.LogInformation("Store {StoreId}: deposit {DepositId} was {Action} by hand", storeId, row.DepositId,
                aside ? "set aside" : "put back among the deposits to decide on");
        return updated > 0;
    }

    /// <summary>
    /// Why a person can't credit the deposit to an invoice right now. Null when nothing about the deposit
    /// itself stands in the way.
    /// </summary>
    public static string? WhyNotAssignable(DepositData deposit)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        if (deposit.HasOwner)
            return $"The deposit already belongs to invoice {deposit.InvoiceId}.";
        if (deposit.Amount <= 0)
            return "The deposit has no amount.";
        return deposit.State switch
        {
            DepositState.Settled => null,
            DepositState.Failed => "The exchange rejected or returned this deposit, so it can't be credited.",
            DepositState.Held => "The exchange is holding this deposit until the account's owner acts. Sign in at the exchange and complete what it asks for; the deposit can be credited after that.",
            _ => "The exchange has not finished this deposit yet. It can be credited once the exchange counts it as final."
        };
    }

    // ---- Manual assignment ---------------------------------------------------------------------

    /// <summary>
    /// Credits an ownerless deposit to an invoice of the store because a person said so. The deposit must be
    /// on one of the store's accounts and final at the exchange, and the invoice must accept the deposit's
    /// asset through this plugin. A deposit the exchange has not finished is refused: after a decision by
    /// hand nothing may be left that can still fail, because an unfinished deposit is only followed for a
    /// limited time. The deposit is given back to the deposits that wait for a decision only when BTCPay
    /// Server answered that the invoice does not get the payment. When writing the payment ends in an
    /// error the deposit stays with the invoice (<see cref="AssignResult.PaymentOwed"/>).
    /// </summary>
    /// <param name="depositId">The id of the deposit row, as returned by the lists.</param>
    public async Task<AssignResult> AssignDepositAsync(string storeId, string depositId, string invoiceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(depositId);
        ArgumentException.ThrowIfNullOrWhiteSpace(invoiceId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null)
            return AssignResult.Failed("The deposit was not found.");
        // Decided on the deposit as it stands once no read of its account is at work on it: a read that
        // has just learnt that the exchange rejected the deposit must not be overtaken by this decision.
        using var accountLock = await _accountLocks.AcquireAsync(row.AccountKey, cancellationToken);
        row = await Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null)
            return AssignResult.Failed("The deposit was not found.");
        if (WhyNotAssignable(row) is { } obstacle)
            return AssignResult.Failed(obstacle);

        var invoice = await invoices.GetAsync(invoiceId, cancellationToken);
        if (invoice is null || !string.Equals(invoice.StoreId, storeId, StringComparison.Ordinal))
            return AssignResult.Failed("The invoice was not found in this store.");
        var paymentMethodId = ExchangePayAssets.IdOf(row.Asset);
        if (!invoice.PaymentMethodIds.Contains(paymentMethodId, StringComparer.OrdinalIgnoreCase))
            return AssignResult.Failed($"The invoice does not accept {row.Asset} through ExchangePay.");

        // The reservation the invoice had on this account, when there was one, gives the payment its address.
        var reservations = await db.Reservations.AsNoTracking()
            .Where(r => r.InvoiceId == invoiceId && r.PaymentMethodId == paymentMethodId && r.Address != null)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
        var reservation = reservations.FirstOrDefault(r => r.AccountKey == row.AccountKey) ?? reservations.FirstOrDefault();

        if (!await TakeOwnershipAsync(db, row, storeId, invoice.Id, paymentMethodId, reservation?.Id, AttributionKind.Matched,
                "Credited to the invoice by hand.", true, cancellationToken))
        {
            // The deposit is not what this decision went by any more. The person is told what it is now.
            var changed = await db.Deposits.AsNoTracking().FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
            if (changed is null)
                return AssignResult.Failed("The deposit was not found.");
            if (changed.HasOwner)
                return AssignResult.Failed("The deposit was credited to an invoice in the meantime.");
            return AssignResult.Failed(WhyNotAssignable(changed) ??
                "What the exchange reports about this deposit changed while it was being credited, so nothing was credited. Have a look at the deposit as it is now and decide again.");
        }
        // The deposit has its owner. What follows belongs to that and does not end with the request: a
        // request that is given up at this point would leave the deposit without its payment.
        var uncancelled = CancellationToken.None;
        // The payment is written from the row as it stands with its owner: another server process may have
        // saved more about the deposit since this request read it.
        row = await db.Deposits.AsNoTracking().FirstOrDefaultAsync(d => d.Id == depositId, uncancelled) ?? row;

        var accounts = await db.Accounts.AsNoTracking().Where(a => a.AccountKey == row.AccountKey)
            .ToDictionaryAsync(a => a.Id, StringComparer.Ordinal, uncancelled);
        var outcome = await RecordAsync(db, row, reservation, accounts, false, uncancelled);
        if (outcome is PaymentRecordOutcome.Conflict or PaymentRecordOutcome.InvoiceUnavailable)
        {
            // BTCPay Server answered, and the answer is that this invoice does not get the payment:
            // nothing was credited, and the deposit waits for a decision again.
            var owner = invoice.Id;
            await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == owner && d.PaymentId == null).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.StoreId, (string?)null)
                .SetProperty(d => d.InvoiceId, (string?)null)
                .SetProperty(d => d.PaymentMethodId, (string?)null)
                .SetProperty(d => d.ReservationId, (string?)null)
                .SetProperty(d => d.Attribution, AttributionKind.Unmatched)
                .SetProperty(d => d.Reason, "Crediting it to an invoice by hand failed, so it waits for a decision again.")
                .SetProperty(d => d.AssignedManually, false), uncancelled);
            return AssignResult.Failed(outcome == PaymentRecordOutcome.Conflict
                ? "A payment for this deposit already exists on another invoice."
                : $"Invoice {invoice.Id} can't take the payment: it no longer exists, or it can no longer be paid with {row.Asset} through ExchangePay.");
        }
        logger.LogInformation("Store {StoreId}: deposit {DepositId} was assigned by hand to invoice {InvoiceId}", storeId, row.DepositId, invoice.Id);
        if (row.PaymentId is null)
        {
            // An error, and no answer: the invoice may have the payment or not. The deposit is not given
            // back, because a deposit without an owner whose payment is on an invoice could be credited or
            // set aside a second time. It stays with the invoice, and the payment is made up for: the next
            // try finds it under its id or writes it.
            logger.LogWarning("Store {StoreId}: deposit {DepositId} belongs to invoice {InvoiceId} now, but its payment is not on record. It is made up for like every payment that was never written.",
                storeId, row.DepositId, invoice.Id);
        }
        try
        {
            await recorder.WriteInvoiceLogAsync(invoice.Id,
                $"Deposit {row.DepositId} ({row.Amount} {row.Asset}) was assigned to this invoice by hand.", false, uncancelled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Invoice {InvoiceId}: the note about a manual assignment could not be written", invoice.Id);
        }
        return new AssignResult(true, null, await db.Deposits.AsNoTracking().FirstOrDefaultAsync(d => d.Id == row.Id, uncancelled) ?? row);
    }
}
