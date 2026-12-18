using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payments;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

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
/// payments, follows their status and makes up for a payment that could not be written. This is what the
/// server does by itself. What the store's pages read is <see cref="DepositQueries"/>, and what a person
/// decides about a deposit is <see cref="DepositDecisions"/>.
/// </summary>
public sealed class DepositService(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    IPaymentRecorder recorder,
    ExchangePayAssets assets,
    TimeProvider time,
    ILogger<DepositService> logger,
    SettlementLedger ledger,
    DepositLocks locks)
{
    private const int MaxTextLength = 512;

    /// <summary>
    /// The longest id of a deposit that is taken from an exchange. An id is part of a unique index, of the
    /// id of BTCPay Server's payment and of log lines; the ids the exchanges give have a few dozen
    /// characters. A longer one, or one with a character that is no text, is not an id this plugin can
    /// keep: its record is left out, and the other records of the same answer are stored as always.
    /// </summary>
    public const int MaxDepositIdLength = 200;

    /// <summary>How often at most the log says that an account's read left records out.</summary>
    private static readonly TimeSpan LeftOutLogStep = TimeSpan.FromHours(1);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _leftOutLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// How long the time a deposit was last returned by its exchange may stay as it is while the exchange
    /// has finished the deposit and says nothing new about it. A read returns every deposit of about the
    /// last day, every few seconds; writing that time for each of them on every read would write the whole
    /// day's rows again and again, around the clock. The time of a deposit that is new, that changed or
    /// that the exchange has not finished is written by every read that returns it.
    /// </summary>
    public static readonly TimeSpan LastSeenStep = TimeSpan.FromHours(1);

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
        var leftOut = records.Count(r => !string.IsNullOrWhiteSpace(r.DepositId) && !IsUsableId(r.DepositId));
        if (leftOut > 0)
            LogLeftOut(account.AccountKey, leftOut);
        var usable = records
            .Where(r => !string.IsNullOrWhiteSpace(r.DepositId) && IsUsableId(r.DepositId) && !string.IsNullOrWhiteSpace(r.Asset) &&
                        wanted.Contains(r.Asset.ToUpperInvariant()))
            .GroupBy(r => r.DepositId, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(r => r.Timestamp).ThenBy(r => r.DepositId, StringComparer.Ordinal)
            .ToArray();
        if (usable.Length == 0)
            return ProcessSummary.Empty;

        seenAt = seenAt.ToUniversalTime();
        var accountKey = account.AccountKey;
        using var accountLock = await locks.AcquireAsync(accountKey, cancellationToken);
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
                touched.Add(new Touched(row, false, Apply(row, record, seenAt, false)));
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
                Apply(row, record, seenAt, true);
                db.Deposits.Add(row);
                touched.Add(new Touched(row, true, Change.None));
                added++;
            }
        }
        // The time is the database's, taken after the exchange answered: it is held against the time a
        // balance was asked for, which another server process may have written.
        var credited = touched.Where(t => (t.IsNew || (t.Change & (Change.State | Change.Amount)) != 0) && IsCredited(t.Row.State)).ToArray();
        if (credited.Length > 0)
        {
            var creditedSeenAt = await db.NowAsync(cancellationToken);
            foreach (var item in credited)
                item.Row.CreditedSeenAt = creditedSeenAt;
        }
        await db.SaveChangesAsync(cancellationToken);
        await TakeOverDecisionsAsync(db, touched, cancellationToken);

        var accounts = await db.Accounts.AsNoTracking().Where(a => a.AccountKey == accountKey)
            .ToDictionaryAsync(a => a.Id, StringComparer.Ordinal, cancellationToken);
        accounts[account.Id] = account;

        int attributed = 0, paymentsAdded = 0, paymentsUpdated = 0;

        // Deposits that already belong to an invoice keep it; only their status is followed. Most of what
        // a read returns is finished and unchanged: nothing is asked of the database for those, and the
        // claims of the others are read in one statement, however many there are.
        var followed = touched.Where(t => t.Row.HasOwner && NeedsFollowing(t.Row, t.Change)).ToArray();
        var claims = await ClaimsOfAsync(db, followed.Select(t => t.Row), cancellationToken);
        foreach (var item in followed)
        {
            var claim = item.Row.ReservationId is { } claimId ? claims.GetValueOrDefault(claimId) : null;
            switch (await FollowAsync(db, item.Row, item.Change, claim, accounts, cancellationToken))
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
            var creditedThroughAnotherKey = await CreditedThroughAnotherKeyAsync(db, accountKey, unowned, cancellationToken);
            var besideGiftCards = await BesideGiftCardsAsync(db, accountKey, unowned, cancellationToken);
            foreach (var row in unowned)
            {
                // The same deposit, read through another API key of its exchange account, already pays an
                // invoice. It is stored, the rules never credit it a second time, and a person sees why.
                if (creditedThroughAnotherKey.Contains(row.Id))
                {
                    if (row.Attribution != AttributionKind.Unmatched || row.Reason != CreditedThroughAnotherKeyReason)
                    {
                        await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == null).ExecuteUpdateAsync(s => s
                            .SetProperty(d => d.Attribution, AttributionKind.Unmatched)
                            .SetProperty(d => d.Reason, CreditedThroughAnotherKeyReason), cancellationToken);
                        logger.LogWarning("Deposit {DepositId} on {AccountKey} was not credited to any invoice: {Reason}",
                            row.DepositId, accountKey, CreditedThroughAnotherKeyReason);
                    }
                    continue;
                }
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
                // A gift card was redeemed into the account at about the time of this deposit, with the
                // same asset and amount as far as they are known. The card's money has its own row and
                // its own invoice; should the exchange list it among the deposits as well, this is it,
                // and the rules must not credit it a second time. They cannot tell, so a person decides.
                if (besideGiftCards.TryGetValue(row.Id, out var besideGiftCard))
                {
                    if (row.Attribution != AttributionKind.Unmatched || row.Reason != besideGiftCard)
                    {
                        await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == null).ExecuteUpdateAsync(s => s
                            .SetProperty(d => d.Attribution, AttributionKind.Unmatched)
                            .SetProperty(d => d.Reason, besideGiftCard), cancellationToken);
                        logger.LogWarning("Deposit {DepositId} on {AccountKey} was not credited to any invoice: {Reason}",
                            row.DepositId, accountKey, besideGiftCard);
                    }
                    continue;
                }
                var attribution = DepositAttributor.Attribute(row.ToFacts(), facts);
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

    /// <summary>
    /// Notes that the exchange returned a deposit at <paramref name="seenAt"/>. A read does not write
    /// that for every deposit it returns (<see cref="LastSeenStep"/>); a read a person asked for about
    /// one deposit does, through here.
    /// </summary>
    internal async Task NoteSeenAsync(string depositId, DateTimeOffset seenAt, CancellationToken cancellationToken = default)
    {
        seenAt = seenAt.ToUniversalTime();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Deposits.Where(d => d.Id == depositId && d.LastSeen < seenAt)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeen, seenAt), cancellationToken);
    }

    /// <summary>
    /// True for an id of a deposit that can be kept: of a sane length, made of text only, and not one of
    /// the ids this plugin gives the money of a redeemed gift card (<see cref="GiftCardIdPrefix"/>): a
    /// read that returned such an id would otherwise change a row that no read may touch.
    /// </summary>
    internal static bool IsUsableId(string depositId) =>
        depositId.Length <= MaxDepositIdLength && !depositId.Any(char.IsControl) && GiftCardEntryId(depositId) is null;

    private void LogLeftOut(string accountKey, int count)
    {
        var now = time.GetUtcNow();
        if (_leftOutLogged.TryGetValue(accountKey, out var last) && now - last < LeftOutLogStep && now >= last)
            return;
        _leftOutLogged[accountKey] = now;
        logger.LogWarning("{Count} deposits the exchange returned for {AccountKey} were left out: the exchange's id of each has more than {Limit} characters, holds a character that is no text, or begins like the ids this plugin gives the money of a redeemed gift card. Such a deposit is neither stored nor credited. This is said once an hour at most.",
            count, accountKey, MaxDepositIdLength);
    }

    /// <summary>The reason a deposit carries when it has the transaction id of a withdrawal this plugin sent.</summary>
    public const string OwnWithdrawalReason = "This is a withdrawal this plugin sent.";

    /// <summary>
    /// The reason a deposit carries when the same deposit was read through another API key of its exchange
    /// account and belongs to an invoice there.
    /// </summary>
    public const string CreditedThroughAnotherKeyReason =
        "This exchange account is connected with another API key as well, and through that key this deposit already belongs to an invoice. One deposit pays one invoice.";

    /// <summary>
    /// The rows of the same deposit under another account key of the same exchange that an invoice owns.
    ///
    /// An exchange account that names no account id is told apart by its API key, so one such account
    /// connected with two keys is two accounts to this plugin: each key reads the same history, and each
    /// read stores the same deposit under its own account key. The same happens after the key of such an
    /// account was replaced. Without this rule each of those rows could pay an invoice of its own.
    /// A deposit is the same when the exchange, the exchange's id of it and the asset are the same; where
    /// both rows know the address it arrived at, that has to be the same as well, because some exchanges
    /// give a deposit the id of its transaction, and one transaction can pay two accounts.
    /// </summary>
    internal static IQueryable<DepositData> OwnedTwins(ExchangePayDbContext db, string accountKey, string depositId, string asset, string? address)
    {
        var exchange = AccountService.ExchangeOfKey(accountKey) + ":";
        return db.Deposits.Where(o => o.DepositId == depositId && o.Asset == asset && o.AccountKey != accountKey &&
                                      o.AccountKey.StartsWith(exchange) && o.InvoiceId != null &&
                                      (address == null || o.Address == null || o.Address == address));
    }

    /// <summary>Which of these ownerless deposits an invoice owns under another account key of the same exchange (<see cref="OwnedTwins"/>).</summary>
    private static async Task<HashSet<string>> CreditedThroughAnotherKeyAsync(ExchangePayDbContext db, string accountKey,
        IReadOnlyCollection<DepositData> rows, CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var exchange = AccountService.ExchangeOfKey(accountKey) + ":";
        var ids = rows.Select(r => r.DepositId).Distinct(StringComparer.Ordinal).ToArray();
        var owned = await db.Deposits.AsNoTracking()
            .Where(o => ids.Contains(o.DepositId) && o.AccountKey != accountKey && o.AccountKey.StartsWith(exchange) && o.InvoiceId != null)
            .Select(o => new { o.DepositId, o.Asset, o.Address })
            .ToListAsync(cancellationToken);
        if (owned.Count == 0)
            return found;
        foreach (var row in rows)
        {
            if (owned.Any(o => string.Equals(o.DepositId, row.DepositId, StringComparison.Ordinal) &&
                               string.Equals(o.Asset, row.Asset, StringComparison.Ordinal) &&
                               (row.Address is null || o.Address is null || string.Equals(o.Address, row.Address, StringComparison.Ordinal))))
                found.Add(row.Id);
        }
        return found;
    }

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
    /// The exchange's id of the row that stands for the money of a redeemed gift card begins with this.
    /// A deposit the exchange returns with such an id is left out (<see cref="IsUsableId"/>), so no read
    /// ever changes such a row.
    /// </summary>
    public const string GiftCardIdPrefix = "gift-card:";

    /// <summary>
    /// The id of the gift-card entry whose money a row with this id of a deposit stands for. Null for
    /// the id of a deposit an exchange reported. The one place that says which rows are a card's money:
    /// no exchange knows such a row by its id, so it is never asked about one, and the pages name the card.
    /// </summary>
    public static string? GiftCardEntryId(string depositId) =>
        depositId.StartsWith(GiftCardIdPrefix, StringComparison.Ordinal) ? depositId[GiftCardIdPrefix.Length..] : null;

    /// <summary>
    /// How far the exchange's time of a deposit may lie before and after the moment a gift card's code was
    /// sent for the deposit to count as possibly the card's money. Before, for clocks that differ; after,
    /// for an exchange that takes its time to book what it redeemed.
    /// </summary>
    public static readonly TimeSpan GiftCardSentAfter = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan GiftCardSentBefore = TimeSpan.FromMinutes(10);

    /// <summary>The reason a deposit carries that may be the money of a gift card redeemed for the named invoice.</summary>
    public static string BesideGiftCardReason(string invoiceId) =>
        $"A gift card was redeemed into this account for invoice {invoiceId} at about the time of this deposit, and the card's money is credited there. " +
        "The exchange does not say whether this deposit is that money once more or a payment of its own, so it waits for a person.";

    /// <summary>
    /// The reason a deposit carries that may be the money of a gift card a person said was redeemed for
    /// the named invoice, while nobody knew what the card held and nothing was written for it.
    /// </summary>
    public static string BesideUnwrittenGiftCardReason(string invoiceId) =>
        $"A gift card was redeemed into this account for invoice {invoiceId} at about the time of this deposit, and nothing was written for it, because what the card held was not known. " +
        "This deposit may be the card's money, so it waits for a person.";

    /// <summary>
    /// Which of these ownerless deposits may be the money of a gift card, each with the reason it then
    /// carries. A card counts from the moment its code is on the way and for as long as it was redeemed or
    /// may have been; one the exchange turned down, or that was found not redeemed, counts no longer, and
    /// the next read credits by the rules what it held back.
    /// </summary>
    private static async Task<Dictionary<string, string>> BesideGiftCardsAsync(ExchangePayDbContext db, string accountKey,
        IReadOnlyCollection<DepositData> rows, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var from = rows.Min(r => r.Timestamp) - GiftCardSentBefore;
        var to = rows.Max(r => r.Timestamp) + GiftCardSentAfter;
        var cards = await db.GiftCardRedemptions.AsNoTracking()
            .Where(g => g.AccountKey == accountKey && g.CreatedAt >= from && g.CreatedAt <= to && g.SentAt != null)
            .Where(GiftCardPayments.MayHaveCredited)
            .OrderBy(g => g.CreatedAt)
            .Select(g => new
            {
                g.InvoiceId, SentAt = g.SentAt!.Value, g.Asset, g.Amount,
                Unwritten = g.State == GiftCardRedemptionState.Redeemed && g.DepositRowId == null
            })
            .ToListAsync(cancellationToken);
        if (cards.Count == 0)
            return found;
        foreach (var row in rows)
        {
            var card = cards.FirstOrDefault(c => row.Timestamp >= c.SentAt - GiftCardSentAfter && row.Timestamp <= c.SentAt + GiftCardSentBefore &&
                                                 (c.Asset is null || string.Equals(c.Asset, row.Asset, StringComparison.Ordinal)) &&
                                                 (c.Amount is null || c.Amount == row.Amount));
            if (card is not null)
                found[row.Id] = card.Unwritten ? BesideUnwrittenGiftCardReason(card.InvoiceId) : BesideGiftCardReason(card.InvoiceId);
        }
        return found;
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

    private static Change Apply(DepositData row, DepositRecord record, DateTimeOffset seenAt, bool isNew)
    {
        var change = Change.None;
        // An exchange that names no amount, or less than none, for a deposit it named one for has taken
        // the deposit back, whatever state it gives: the deposit stops counting and keeps the amount it
        // had. No payment is ever written with an amount of zero or below.
        if (!isNew && record.Amount <= 0 && row.Amount > 0)
            record = record with { Amount = row.Amount, State = DepositState.Failed };
        if (row.State != record.State)
            change |= Change.State;
        if (row.Amount != record.Amount)
            change |= Change.Amount;
        var rawStatus = Cut(record.RawStatus) ?? "";
        var txId = Cut(record.TxId);
        if (!string.Equals(row.RawStatus, rawStatus, StringComparison.Ordinal) ||
            (txId is not null && !string.Equals(row.TxId, txId, StringComparison.Ordinal)))
            change |= Change.Info;

        var details = Details(row);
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
        // A deposit that is not credited has no time since when it is. A credited one gets its time, and a
        // new one with every change of its state or its amount, from the read before it is stored.
        if (!IsCredited(record.State))
            row.CreditedSeenAt = null;
        // A finished deposit the exchange says nothing new about is left as it is, so that the read
        // writes nothing for it: its time is brought up to date once in a while only.
        if (isNew || change != Change.None || details != Details(row) || !IsFinal(row.State) ||
            seenAt - row.LastSeen >= LastSeenStep || row.LastSeen > seenAt)
            row.LastSeen = seenAt;
        return change;
    }

    /// <summary>What a read may learn about a deposit beyond its state, its amount and its status text.</summary>
    private static (decimal? Fee, bool IsInternal, string? TxId, string? NetworkId, string? Chain, string? Address, string? Memo,
        string? Sender, DateTimeOffset Timestamp) Details(DepositData row) =>
        (row.Fee, row.IsInternal, row.TxId, row.NetworkId, row.Chain, row.Address, row.Memo, row.Sender, row.Timestamp);

    /// <summary>
    /// A text of the exchange as it is stored: without the characters that are no text (the database
    /// refuses one of them outright, and a line break would forge a line of the log), trimmed and of a
    /// sane length.
    /// </summary>
    internal static string? Cut(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.Any(char.IsControl))
            value = string.Concat(value.Where(c => !char.IsControl(c)));
        value = value.Trim();
        if (value.Length == 0)
            return null;
        return value.Length <= MaxTextLength ? value : value[..MaxTextLength];
    }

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
        var earliest = deposits.Min(d => DepositAttributor.Effective(d.ToFacts()));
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
    internal static async Task<bool> TakeOwnershipAsync(ExchangePayDbContext db, DepositData row, string storeId, string invoiceId,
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
        // One deposit pays one invoice, also where it is stored under two account keys (OwnedTwins). The
        // rows of one deposit take their owners one after the other: whoever comes second finds the first
        // and takes nothing. The lock lasts as long as the transaction, and the statement that follows it
        // sees what the holder before committed, because a statement of a read-committed transaction
        // reads the database as it is when the statement starts.
        var twins = OwnedTwins(db, row.AccountKey, row.DepositId, row.Asset, row.Address);
        free = free.Where(d => !twins.Any());
        var oneDeposit = "deposit|" + AccountService.ExchangeOfKey(row.AccountKey) + "|" + row.DepositId;
        async Task<int> TakeAsync()
        {
            await NamedLocks.TakeAsync(db, oneDeposit, cancellationToken);
            return await free.ExecuteUpdateAsync(s => s
                .SetProperty(d => d.StoreId, storeId)
                .SetProperty(d => d.InvoiceId, invoiceId)
                .SetProperty(d => d.PaymentMethodId, paymentMethodId)
                .SetProperty(d => d.ReservationId, reservationId)
                .SetProperty(d => d.Attribution, kind)
                .SetProperty(d => d.Reason, reason)
                .SetProperty(d => d.AssignedManually, manual)
                .SetProperty(d => d.SetAsideAt, (DateTimeOffset?)null), cancellationToken);
        }
        // Tried again after a connection that broke while committing, the statement can find the row
        // owned by its own first try and say that nothing was taken. Nothing is lost by that: a deposit
        // that has its invoice and no payment yet is given its payment at the next pass (ListOwedAsync).
        var updated = db.Database.CurrentTransaction is not null
            ? await TakeAsync()
            : await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
                var taken = await TakeAsync();
                // Not given up between the statement and its commit: a request that ends at that moment
                // has its deposit credited or not, as the statement says, like before there was a lock.
                await transaction.CommitAsync(CancellationToken.None);
                return taken;
            });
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

    /// <summary>
    /// Takes a deposit from the invoice that owns it and puts it back among the deposits that wait for a
    /// decision, after BTCPay Server answered that this invoice does not get the payment. Only a deposit
    /// without a payment on record is given back: one whose payment is on an invoice stays where it is.
    /// </summary>
    /// <param name="owner">The invoice the deposit was given to.</param>
    /// <param name="reason">Why it waits again, for the person who decides.</param>
    internal static Task<int> GiveBackAsync(ExchangePayDbContext db, string rowId, string owner, string reason, CancellationToken cancellationToken) =>
        db.Deposits.Where(d => d.Id == rowId && d.InvoiceId == owner && d.PaymentId == null).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.StoreId, (string?)null)
            .SetProperty(d => d.InvoiceId, (string?)null)
            .SetProperty(d => d.PaymentMethodId, (string?)null)
            .SetProperty(d => d.ReservationId, (string?)null)
            .SetProperty(d => d.Attribution, AttributionKind.Unmatched)
            .SetProperty(d => d.Reason, reason)
            .SetProperty(d => d.AssignedManually, false), cancellationToken);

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
    internal async Task<PaymentRecordOutcome?> RecordAsync(ExchangePayDbContext db, DepositData row, ReservationData? reservation,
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

    /// <summary>
    /// Whether a read that returned an owned deposit leaves anything to do for its payment: there is none
    /// on record, the exchange says something new, or the payment on record is not the one the deposit's
    /// state calls for.
    /// </summary>
    private static bool NeedsFollowing(DepositData row, Change change) =>
        row.PaymentId is null || change != Change.None || !PaymentInLine(row.State, row.PaymentStatus);

    /// <summary>The claims these deposits were credited through, by id, read in one statement.</summary>
    private static async Task<Dictionary<string, ReservationData>> ClaimsOfAsync(ExchangePayDbContext db, IEnumerable<DepositData> rows,
        CancellationToken cancellationToken)
    {
        var ids = rows.Select(r => r.ReservationId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return new Dictionary<string, ReservationData>(StringComparer.Ordinal);
        return await db.Reservations.AsNoTracking().Where(r => ids.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, StringComparer.Ordinal, cancellationToken);
    }

    /// <summary>
    /// Brings the payment of an owned deposit in line with what the exchange says now. Asked only for a
    /// deposit that <see cref="NeedsFollowing"/>.
    /// </summary>
    private async Task<PaymentRecordOutcome?> FollowAsync(ExchangePayDbContext db, DepositData row, Change change,
        ReservationData? reservation, IReadOnlyDictionary<string, AccountData> accounts, CancellationToken cancellationToken)
    {
        if (row.PaymentId is null)
            return await RecordAsync(db, row, reservation, accounts, true, cancellationToken);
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
    /// True for a state in which the exchange has put the amount into the account's balance, final or not.
    /// A deposit the exchange only announces, holds for its owner to act or took back is not in the balance.
    /// </summary>
    public static bool IsCredited(DepositState state) => state is DepositState.Processing or DepositState.Settled;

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
    /// Writes the payment of a deposit that has an owner and no payment on record, for the watcher, which
    /// makes up for such payments by itself, whichever store they belong to.
    /// </summary>
    /// <param name="depositId">The id of the deposit row.</param>
    internal Task<PaymentWriteResult> WriteOwedPaymentAsync(string depositId, CancellationToken cancellationToken = default) =>
        WriteOwedAsync(null, depositId, cancellationToken);

    /// <summary>
    /// Writes the payment a deposit should have had since it got its owner. The deposit stays with the
    /// invoice that owns it whatever happens here, the payment has the id it would have had from the
    /// start (so a payment that was written and not noted is found, not written again), and a deposit
    /// the exchange rejected becomes what it would have become then: a payment that does not count.
    /// </summary>
    /// <param name="storeId">
    /// The store whose person asked for it (<see cref="DepositDecisions.WritePaymentAsync"/>): only a deposit
    /// that store may see is written. Null for the watcher.
    /// </param>
    internal async Task<PaymentWriteResult> WriteOwedAsync(string? storeId, string depositId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var visible = storeId is null ? db.Deposits.AsNoTracking() : DepositQueries.Visible(db, storeId);
        var row = await visible.FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null)
            return new PaymentWriteResult(PaymentWriteOutcome.NotFound, null);
        // Read once more behind the lock: a read of the account may have written the payment meanwhile,
        // or learnt that the exchange changed its mind about the deposit.
        using var accountLock = await locks.AcquireAsync(row.AccountKey, cancellationToken);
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
}
