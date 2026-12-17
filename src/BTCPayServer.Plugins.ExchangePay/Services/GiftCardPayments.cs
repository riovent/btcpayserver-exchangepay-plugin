using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What a payer entered at the checkout of an invoice to pay it with a gift card.</summary>
public sealed record GiftCardEntry
{
    public required string InvoiceId { get; init; }
    /// <summary>Descriptor id of the exchange whose card it is.</summary>
    public required string Exchange { get; init; }
    /// <summary>The code that redeems the card.</summary>
    public required string Code { get; init; }
    /// <summary>The number of the card, where the exchange reads a card by one before it is redeemed.</summary>
    public string? Number { get; init; }
    public string? Passphrase { get; init; }
    /// <summary>
    /// What the payer was told the card holds and said yes to. A card that is read before it is redeemed is
    /// redeemed only when both are what the read says at that moment.
    /// </summary>
    public string? ConfirmAsset { get; init; }
    public decimal? ConfirmAmount { get; init; }

    // A record prints its members. What redeems a card is for the exchange and for nobody's log.
    public override string ToString() => $"{nameof(GiftCardEntry)} {{ InvoiceId = {InvoiceId}, Exchange = {Exchange} }}";
}

/// <summary>What became of an entry.</summary>
public enum GiftCardOutcome
{
    /// <summary>The card was redeemed and its money belongs to the invoice.</summary>
    Credited,
    /// <summary>The card was redeemed and the invoice could not take the money. The store has it and decides.</summary>
    Kept,
    /// <summary>Nothing was redeemed yet: the payer is told what the card holds and asked to say yes.</summary>
    Confirm,
    /// <summary>Nothing was redeemed, and entering the same again changes nothing.</summary>
    Refused,
    /// <summary>Nothing was redeemed, and it may work later.</summary>
    Unavailable,
    /// <summary>The code was sent and nobody knows yet whether it was redeemed. It is looked up.</summary>
    Unknown
}

/// <param name="Text">What the payer is told.</param>
public sealed record GiftCardAnswer(GiftCardOutcome Outcome, PayerText Text)
{
    /// <summary>What the card holds, where that is known.</summary>
    public string? Asset { get; init; }
    public decimal? Amount { get; init; }
}

/// <summary>
/// Paying an invoice with a gift card of an exchange: the code a payer enters is redeemed into the
/// merchant's account at that exchange, and what the card holds is credited to the invoice like a deposit.
/// </summary>
/// <remarks>
/// A code can be redeemed once, and whoever sends it first has the money. So an entry is written down before
/// its code leaves, a code that was sent is never sent a second time by this plugin, and an answer that was
/// lost is looked up (<see cref="LookUpAsync"/>) or left to a person. The money of a redeemed card is a row
/// among the deposits, with an id no exchange gives (<see cref="DepositService.GiftCardIdPrefix"/>), and its
/// payment is written the way every deposit's is.
/// <para>
/// A payer can do harm with wrong entries: an exchange that counts them stops redeeming for the account.
/// The plugin counts them itself and stops earlier, so that the account is never locked by its checkout.
/// </para>
/// </remarks>
public sealed partial class GiftCardPayments(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    SecretProtector secrets,
    DepositService deposits,
    DepositLocks locks,
    IInvoiceLookup invoices,
    IPaymentRecorder recorder,
    ExchangePayAssets assets,
    TimeProvider time,
    ILogger<GiftCardPayments> logger)
{
    /// <summary>How long one request to the exchange may take.</summary>
    public static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(30);
    /// <summary>How long an entry waits for the entries before it on the same account.</summary>
    public static readonly TimeSpan TurnLimit = TimeSpan.FromSeconds(20);
    /// <summary>An invoice that expires sooner than this takes no card: the money would arrive after its end.</summary>
    public static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How many tries the plugin keeps back from the number after which the exchange stops: the exchange
    /// may count tries the plugin does not know of, made by the merchant in its own pages.
    /// </summary>
    public const int TriesKeptBack = 2;
    /// <summary>The plugin's own limit where the exchange documents none.</summary>
    public const int DefaultTries = 5;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(1);
    /// <summary>How long nothing is sent after the exchange said that the account or its key cannot redeem.</summary>
    public static readonly TimeSpan FaultPause = TimeSpan.FromMinutes(10);

    /// <summary>After this time an entry that still reads as on its way is taken for one whose answer was lost.</summary>
    public static readonly TimeSpan SendingGrace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan FirstLookup = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestLookupStep = TimeSpan.FromHours(1);
    /// <summary>How long an outcome is looked up before it is left to a person.</summary>
    public static readonly TimeSpan LookupFor = TimeSpan.FromHours(24);
    /// <summary>
    /// How long after a code was sent a lookup that does not find it redeemed counts as proof that it was
    /// not. Before that the exchange may not have booked yet what it took.
    /// </summary>
    public static readonly TimeSpan AbsenceWait = TimeSpan.FromMinutes(5);
    /// <summary>How far before the send the exchange's list is read: its clock is not this server's.</summary>
    public static readonly TimeSpan ListReach = TimeSpan.FromMinutes(10);
    public const int LookupBatch = 20;

    public const int MaxCodeLength = 128;
    public const int MaxNumberLength = 64;
    public const int MaxPassphraseLength = 128;

    public const string BadEntryText = "What was entered is too long, or holds a character no gift card has.";
    public const string NeedCodeText = "Enter the code of the gift card.";
    public const string NeedNumberText = "The number of the gift card is needed as well.";
    public const string ClosedText = "This invoice cannot be paid with a gift card any more.";
    public const string ExpiresSoonText = "This invoice expires too soon for a gift card to be redeemed in time.";
    public const string NotOfferedText = "This store does not take this gift card.";
    public const string BusyText = "Another gift card is being redeemed right now. Try again in a moment.";
    public const string TooOftenText = "Too many gift cards were entered for this invoice. Wait a moment and try again.";
    public const string PausedText = "Gift cards cannot be redeemed here at the moment. Pay another way, or try again later.";
    public const string NotAskedText = "The exchange could not be asked about the gift card right now. Nothing was redeemed. Try again in a moment.";
    public const string WrongText = "The exchange does not know this gift card. Check what you entered.";
    public const string UsedText = "This gift card was redeemed before.";
    public const string NotAcceptedText = "The exchange does not let this store redeem this gift card.";
    public const string TurnedDownText = "The exchange turned the gift card down. Nothing was redeemed.";
    public const string AssetNotTakenText = "This gift card holds {0}, which this invoice does not take. Nothing was redeemed.";
    public const string ConfirmText = "This gift card holds {0} {1}. Redeeming it cannot be undone.";
    public const string CreditedText = "The gift card was redeemed: {0} {1} were credited to this invoice.";
    public const string CreditedSoonText = "The gift card was redeemed: {0} {1}. The payment appears on this invoice shortly.";
    public const string KeptText = "The gift card was redeemed: {0} {1}. This invoice could not take the payment, so the store holds it. Contact the store.";
    public const string UnknownText = "The exchange did not say whether the gift card was redeemed. Do not enter it again: the outcome is being looked up. If the payment does not show up, contact the store.";
    public const string InHandText = "This gift card was entered before and is still being looked at. If the payment does not show up, contact the store.";
    public const string RedeemedForThisText = "This gift card was already redeemed for this invoice.";
    public const string RedeemedHereText = "This gift card was already redeemed at this store.";
    /// <summary>What the merchant reads on an entry that was closed as not redeemed and is in doubt again.</summary>
    public const string DoubtedText =
        "This entry was closed as not redeemed. The exchange has since said that the code was redeemed before, so this account may have redeemed it with this entry after all.";

    /// <summary>
    /// The entries of a code that was redeemed or may have been: everything but one the exchange turned
    /// down and one that was found not redeemed. The unique index over an account's codes holds these.
    /// </summary>
    internal static readonly Expression<Func<GiftCardRedemptionData, bool>> MayHaveCredited = g =>
        g.State != GiftCardRedemptionState.Refused && g.State != GiftCardRedemptionState.NotRedeemed;

    // One entry at a time per account, in this server process: the tries are counted before an entry is
    // sent, and two entries that count at the same moment would both find room for one. The turn at the
    // account's deposits (DepositLocks) is not taken for this: an entry waits for the exchange, and a read
    // of the account's deposits must not wait that long.
    private readonly KeyedLock _turns = new();

    // ---- An entry ------------------------------------------------------------------------------

    /// <summary>
    /// Takes an entry: reads the card where the exchange reads one, redeems the code, credits the invoice.
    /// Never throws for what the exchange or the payer did; the answer says what the payer is told.
    /// </summary>
    public Task<GiftCardAnswer> EnterAsync(GiftCardEntry entry, CancellationToken cancellationToken = default) =>
        EnterAsync(entry, null, cancellationToken);

    /// <summary>
    /// Takes an entry from a caller nobody knows. <paramref name="throttle"/> answers whether one more entry
    /// may go on, and it is asked only for an entry the exchange would be asked about: one that names an
    /// invoice that can still be paid and a gift card its store takes. What is turned down before that
    /// costs a read of the database and uses up none of the room of the payers who enter a card.
    /// </summary>
    public async Task<GiftCardAnswer> EnterAsync(GiftCardEntry entry, Func<Task<bool>>? throttle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var code = Typed(entry.Code, MaxCodeLength, keepBlanks: false);
        var number = Typed(entry.Number, MaxNumberLength, keepBlanks: false);
        var passphrase = Typed(entry.Passphrase, MaxPassphraseLength, keepBlanks: true);
        if (code is null || number is null || passphrase is null)
            return Refused(BadEntryText);
        if (code.Length == 0)
            return Refused(NeedCodeText);

        var invoice = await invoices.GetAsync(entry.InvoiceId, cancellationToken);
        if (WhyNotPayable(invoice) is { } closed)
            return Refused(closed);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var account = await AccountForAsync(db, invoice!.StoreId, entry.Exchange, cancellationToken);
        if (account is null || ExchangeRegistry.Find(account.Exchange)?.GiftCards is not { } support)
            return Refused(NotOfferedText);
        if (support.NumberLabel is not null && number.Length == 0)
            return Refused(NeedNumberText);
        if (throttle is not null && !await throttle())
            return Unavailable(TooOftenText);

        if (await TakeTurnAsync(account.AccountKey, cancellationToken) is not { } turn)
            return Unavailable(BusyText);
        using (turn)
        {
            // Read again: the entries before this one may have taken a while, and may have paid the invoice.
            invoice = await invoices.GetAsync(entry.InvoiceId, cancellationToken);
            if (WhyNotPayable(invoice) is { } closedNow)
                return Refused(closedNow);
            return await EnterInTurnAsync(db, entry, invoice!, account, support, code, number, passphrase, cancellationToken);
        }
    }

    /// <summary>The account's turn; null when what holds it took longer than <see cref="TurnLimit"/>.</summary>
    private async Task<IDisposable?> TakeTurnAsync(string accountKey, CancellationToken cancellationToken)
    {
        using var wait = new CancellationTokenSource(TurnLimit, time);
        using var waited = CancellationTokenSource.CreateLinkedTokenSource(wait.Token, cancellationToken);
        try
        {
            return await _turns.AcquireAsync(accountKey, waited.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<GiftCardAnswer> EnterInTurnAsync(ExchangePayDbContext db, GiftCardEntry entry, InvoiceSnapshot invoice, AccountData account,
        GiftCardSupport support, string code, string number, string passphrase, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var accountKey = account.AccountKey;
        if (await PausedAsync(db, accountKey, support, now, cancellationToken))
            return Unavailable(PausedText);

        // A code that was redeemed here, or may have been, is never sent again.
        var hash = HashOf(code);
        var before = await db.GiftCardRedemptions.AsNoTracking()
            .Where(g => g.AccountKey == accountKey && g.CodeHash == hash).Where(MayHaveCredited)
            .Select(g => new { g.State, g.InvoiceId }).FirstOrDefaultAsync(cancellationToken);
        if (before is not null)
            return AlreadyEntered(before.State, before.InvoiceId, invoice.Id);

        IGiftCards client;
        try
        {
            client = clients.GetClient(account);
        }
        catch (AccountUnavailableException e)
        {
            logger.LogWarning("Gift card for invoice {InvoiceId}: the account {AccountId} cannot be used: {Reason}", invoice.Id, account.Id, e.Message);
            return Unavailable(PausedText);
        }

        var entered = new Entered(invoice, account, hash, HintOf(code), support.NumberLabel is not null ? number : null, now);
        string? asset = null;
        decimal? amount = null;
        if (support.NumberLabel is not null)
        {
            GiftCardCheck card;
            try
            {
                using var limit = new CancellationTokenSource(CallLimit, time);
                card = await client.CheckGiftCardAsync(number, limit.Token);
            }
            catch (ExchangeApiException refusal) when (!refusal.OutcomeUnknown)
            {
                var why = client.ReadGiftCardRefusal(refusal);
                await NoteReadTurnedDownAsync(db, entered, why, ErrorText.Describe(refusal));
                return ForRefusal(why);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Gift card for invoice {InvoiceId}: the card could not be read by its number: {Reason}", invoice.Id, ErrorText.Describe(e));
                return Unavailable(NotAskedText);
            }
            if (!card.Valid || card.Amount <= 0)
            {
                await NoteReadTurnedDownAsync(db, entered, GiftCardRefusal.WrongEntry, "Read by its number, the card cannot be redeemed.");
                return Refused(WrongText);
            }
            asset = string.IsNullOrWhiteSpace(card.Asset) ? null : card.Asset.Trim().ToUpperInvariant();
            amount = card.Amount;
            // Where a card is read first, the payer says yes to what it holds. A read that leaves the asset
            // or the amount out gives nothing to say yes to, and nothing is redeemed unseen there.
            if (asset is null || amount is not { } holds)
            {
                logger.LogWarning("Gift card for invoice {InvoiceId}: read by its number, the card can be redeemed, but the exchange did not say what it holds.", invoice.Id);
                return Unavailable(NotAskedText);
            }
            if (!Takes(invoice, asset))
                return Refused(new PayerText(AssetNotTakenText, asset));
            // The payer is told what the card holds before it is gone, and redeems what they were told.
            if (!string.Equals(entry.ConfirmAsset?.Trim(), asset, StringComparison.OrdinalIgnoreCase) || entry.ConfirmAmount != holds)
                return new GiftCardAnswer(GiftCardOutcome.Confirm, new PayerText(ConfirmText, Digits.Plain(holds), asset)) { Asset = asset, Amount = holds };
        }

        // Written down before the code leaves: whatever happens to this request from here on, the entry
        // is there, and the code is never sent a second time.
        var row = entered.ToRow(GiftCardRedemptionState.Sending);
        row.Asset = asset;
        row.Amount = amount;
        row.SentAt = now;
        row.NextLookupAt = now + SendingGrace;
        row.LookupUntil = now + LookupFor;
        // Kept only where a list can be asked about it later, and only until the outcome is known.
        row.ProtectedCode = support.ListsRedemptions ? secrets.Protect(code) : null;
        try
        {
            if (!await WriteSendingAsync(db, row, account, cancellationToken))
            {
                logger.LogInformation("Gift card for invoice {InvoiceId}: the account {AccountId} was changed or removed while the entry was looked at. Nothing was sent.",
                    invoice.Id, account.Id);
                return Unavailable(NotAskedText);
            }
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
                                          {
                                              SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ExchangePayDbContext.OpenGiftCardIndex
                                          })
        {
            // Another server process took the same code a moment ago.
            return new GiftCardAnswer(GiftCardOutcome.Unknown, new PayerText(InHandText));
        }

        // From here on nothing ends with the payer's request: the code is on its way.
        try
        {
            GiftCardRedemption redeemed;
            try
            {
                using var limit = new CancellationTokenSource(CallLimit, time);
                redeemed = await client.RedeemGiftCardAsync(new GiftCardRedemptionRequest
                {
                    Code = code,
                    Passphrase = support.TakesPassphrase && passphrase.Length > 0 ? passphrase : null,
                    PayerReference = ReferenceOf(invoice.Id)
                }, limit.Token);
            }
            catch (ExchangeApiException refusal) when (!refusal.OutcomeUnknown)
            {
                var why = client.ReadGiftCardRefusal(refusal);
                await TurnedDownAsync(db, row, why, ErrorText.Describe(refusal));
                return ForRefusal(why);
            }
            catch (Exception e)
            {
                row.State = GiftCardRedemptionState.Unknown;
                row.Detail = DepositService.Cut(ErrorText.Describe(e));
                row.NextLookupAt = time.GetUtcNow() + FirstLookup;
                row.UpdatedAt = time.GetUtcNow();
                await db.SaveChangesAsync(CancellationToken.None);
                logger.LogWarning("Gift card for invoice {InvoiceId} on {AccountKey}: the request ended without an answer that says whether the code was redeemed ({Reason}). It is looked up.",
                    invoice.Id, accountKey, row.Detail);
                return new GiftCardAnswer(GiftCardOutcome.Unknown, new PayerText(UnknownText));
            }
            return await CompleteAsync(db, row, account, support, redeemed);
        }
        catch (Exception e)
        {
            // The exchange answered and the answer could not be written down. The entry still reads as on
            // its way, and the lookups take it from there.
            logger.LogError(e, "Gift card for invoice {InvoiceId} on {AccountKey}: what the exchange answered could not be written down. The outcome is looked up.",
                invoice.Id, accountKey);
            return new GiftCardAnswer(GiftCardOutcome.Unknown, new PayerText(UnknownText));
        }
    }

    private const string ShareAccountRow =
        $"SELECT * FROM \"{ExchangePayConstants.DatabaseSchema}\".\"Accounts\" WHERE \"Id\" = {{0}} FOR SHARE";

    /// <summary>
    /// Writes the entry that says a code is on its way, while holding the account's row: an account is
    /// removed, and a key is replaced, only by somebody who holds that row, so either the entry is there
    /// for them to see or they came first. False, and nothing written, when they came first: the account
    /// is gone or takes no cards any more, or its key is not the one the client was made with. The code
    /// stays here then.
    /// </summary>
    private static Task<bool> WriteSendingAsync(ExchangePayDbContext db, GiftCardRedemptionData row, AccountData account,
        CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var held = (await db.Accounts.FromSqlRaw(ShareAccountRow, account.Id).AsNoTracking().ToListAsync(token)).FirstOrDefault();
            if (held is null || !held.Enabled || !held.TakeGiftCards || held.Role != AccountRole.Receive || held.AuthFailedAt is not null ||
                !string.Equals(held.Credentials, account.Credentials, StringComparison.Ordinal) || held.KeyChangedAt != account.KeyChangedAt)
                return false;
            // The database's clock at the start of this transaction: a key that is replaced later has a later time.
            row.SentAtByDatabase = await db.NowAsync(token);
            db.GiftCardRedemptions.Add(row);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return true;
        }, cancellationToken);

    /// <summary>
    /// The account of the store that takes the cards of an exchange: one that receives, is switched on, has
    /// a key the exchange accepts and has gift cards switched on. The first by its place in the store's order.
    /// </summary>
    private static Task<AccountData?> AccountForAsync(ExchangePayDbContext db, string storeId, string exchange, CancellationToken cancellationToken) =>
        AccountService.TakingGiftCards(db, storeId).FirstOrDefaultAsync(a => a.Exchange == exchange, cancellationToken);

    /// <summary>Why the invoice takes no gift card now. Null when it does.</summary>
    private PayerText? WhyNotPayable(InvoiceSnapshot? invoice)
    {
        if (invoice is null || invoice.Archived || invoice.Stage != InvoiceStage.Open ||
            !invoice.PaymentMethodIds.Any(ExchangePayAssets.IsExchangePay))
            return new PayerText(ClosedText);
        return invoice.ExpiresAt - time.GetUtcNow() < ExpiryMargin ? new PayerText(ExpiresSoonText) : null;
    }

    private static bool Takes(InvoiceSnapshot invoice, string asset) =>
        invoice.PaymentMethodIds.Contains(ExchangePayAssets.IdOf(asset), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True while nothing may be sent for the account: the exchange said it stopped redeeming for it, or
    /// that the account or its key cannot redeem, or the entries that count as tries have reached the
    /// plugin's own limit. Reads by number and codes are counted apart, as the exchange counts them.
    /// </summary>
    internal static async Task<bool> PausedAsync(ExchangePayDbContext db, string accountKey, GiftCardSupport support, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var codes = LimitOf(support.WrongCodes);
        var numbers = LimitOf(support.WrongNumbers);
        var longest = codes.Within > numbers.Within ? codes.Within : numbers.Within;
        var reach = now - (longest > FaultPause ? longest : FaultPause);
        var recent = await db.GiftCardRedemptions.AsNoTracking()
            .Where(g => g.AccountKey == accountKey && g.CreatedAt > reach && g.State != GiftCardRedemptionState.Redeemed)
            .Select(g => new { g.CreatedAt, g.Refusal, g.AtCheck })
            .ToListAsync(cancellationToken);
        if (recent.Any(g => g.Refusal == GiftCardRefusal.LockedOut && g.CreatedAt > now - (g.AtCheck ? numbers : codes).Within))
            return true;
        if (recent.Any(g => g.Refusal is GiftCardRefusal.AccountCannot or GiftCardRefusal.KeyCannot && g.CreatedAt > now - FaultPause))
            return true;
        if (recent.Count(g => !g.AtCheck && IsTry(g.Refusal) && g.CreatedAt > now - codes.Within) >= codes.Tries)
            return true;
        return support.NumberLabel is not null &&
               recent.Count(g => g.AtCheck && IsTry(g.Refusal) && g.CreatedAt > now - numbers.Within) >= numbers.Tries;
    }

    /// <summary>
    /// What the exchange may count as a wrong try: an entry it did not know or had redeemed before, one it
    /// turned down without a reason this plugin can read, and one whose outcome is not a refusal at all,
    /// because nobody knows what the exchange made of it.
    /// </summary>
    private static bool IsTry(GiftCardRefusal? refusal) =>
        refusal is null or GiftCardRefusal.WrongEntry or GiftCardRefusal.AlreadyRedeemed or GiftCardRefusal.Other;

    private static (int Tries, TimeSpan Within) LimitOf(GiftCardLockOut? documented) =>
        documented is null ? (DefaultTries, DefaultWindow) : (Math.Max(1, documented.WrongEntries - TriesKeptBack), documented.Within);

    private static GiftCardAnswer AlreadyEntered(GiftCardRedemptionState state, string itsInvoice, string invoiceId) =>
        state != GiftCardRedemptionState.Redeemed
            ? new GiftCardAnswer(GiftCardOutcome.Unknown, new PayerText(InHandText))
            : Refused(string.Equals(itsInvoice, invoiceId, StringComparison.Ordinal) ? RedeemedForThisText : RedeemedHereText);

    private static GiftCardAnswer ForRefusal(GiftCardRefusal why) => why switch
    {
        GiftCardRefusal.WrongEntry => Refused(WrongText),
        GiftCardRefusal.AlreadyRedeemed => Refused(UsedText),
        GiftCardRefusal.NotAccepted => Refused(NotAcceptedText),
        GiftCardRefusal.LockedOut or GiftCardRefusal.AccountCannot or GiftCardRefusal.KeyCannot => Unavailable(PausedText),
        _ => Refused(TurnedDownText)
    };

    private static GiftCardAnswer Refused(string text) => Refused(new PayerText(text));
    private static GiftCardAnswer Refused(PayerText text) => new(GiftCardOutcome.Refused, text);
    private static GiftCardAnswer Unavailable(string text) => new(GiftCardOutcome.Unavailable, new PayerText(text));

    /// <summary>What an entry is written down with, whatever becomes of it.</summary>
    private sealed record Entered(InvoiceSnapshot Invoice, AccountData Account, string CodeHash, string CodeHint, string? Number, DateTimeOffset At)
    {
        public GiftCardRedemptionData ToRow(GiftCardRedemptionState state) => new()
        {
            Id = AccountService.NewId(),
            StoreId = Invoice.StoreId,
            InvoiceId = Invoice.Id,
            AccountId = Account.Id,
            AccountKey = Account.AccountKey,
            CodeHash = CodeHash,
            CodeHint = CodeHint,
            Number = Number,
            State = state,
            CreatedAt = At,
            UpdatedAt = At
        };
    }

    /// <summary>The read by number was turned down: the code never left. Written down because it counts as a try.</summary>
    private async Task NoteReadTurnedDownAsync(ExchangePayDbContext db, Entered entered, GiftCardRefusal why, string detail)
    {
        var row = entered.ToRow(GiftCardRedemptionState.Refused);
        row.AtCheck = true;
        row.Refusal = why;
        row.Detail = DepositService.Cut(detail);
        db.GiftCardRedemptions.Add(row);
        await db.SaveChangesAsync(CancellationToken.None);
        LogTurnedDown(row);
    }

    private async Task TurnedDownAsync(ExchangePayDbContext db, GiftCardRedemptionData row, GiftCardRefusal why, string detail)
    {
        var now = time.GetUtcNow();
        row.State = GiftCardRedemptionState.Refused;
        row.Refusal = why;
        row.Detail = DepositService.Cut(detail);
        row.ProtectedCode = null;
        row.NextLookupAt = null;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(CancellationToken.None);
        LogTurnedDown(row);
        if (why != GiftCardRefusal.AlreadyRedeemed)
            return;
        // The exchange says the code was redeemed before. An earlier entry of the same code on this
        // account that was closed as not redeemed, by a lookup or by a person, is in doubt then: it may
        // have been this account that redeemed it after all. A person looks at it. Written after the row
        // above, which holds the place of the account's one open entry of the code until it is turned down.
        var accountKey = row.AccountKey;
        var hash = row.CodeHash;
        var doubted = await db.GiftCardRedemptions
            .Where(g => g.AccountKey == accountKey && g.CodeHash == hash && g.State == GiftCardRedemptionState.NotRedeemed)
            .OrderByDescending(g => g.CreatedAt).FirstOrDefaultAsync(CancellationToken.None);
        if (doubted is null)
            return;
        doubted.State = GiftCardRedemptionState.Undecided;
        doubted.Detail = DoubtedText;
        doubted.UpdatedAt = now;
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogWarning("Gift card for invoice {InvoiceId} on {AccountKey}: an entry that was found not redeemed waits for a person again, because the exchange now says the code was redeemed before.",
            doubted.InvoiceId, accountKey);
    }

    private void LogTurnedDown(GiftCardRedemptionData row) =>
        logger.LogInformation("Gift card for invoice {InvoiceId} on {AccountKey}: the exchange turned the {What} down ({Why}): {Detail}",
            row.InvoiceId, row.AccountKey, row.AtCheck ? "read by number" : "code", row.Refusal, row.Detail);

    // ---- A redeemed card -----------------------------------------------------------------------

    /// <summary>
    /// Writes down that the exchange redeemed the code, puts the card's money among the deposits as a row
    /// of its own that belongs to the invoice, and writes its payment.
    /// </summary>
    /// <param name="row">The entry, tracked by <paramref name="db"/>.</param>
    /// <param name="detail">What the entry says for the merchant from then on; nothing where the exchange's own answer ended it.</param>
    private async Task<GiftCardAnswer> CompleteAsync(ExchangePayDbContext db, GiftCardRedemptionData row, AccountData account, GiftCardSupport support,
        GiftCardRedemption redeemed, string? detail = null)
    {
        var uncancelled = CancellationToken.None;
        var now = time.GetUtcNow();
        var asset = string.IsNullOrWhiteSpace(redeemed.Asset) ? null : redeemed.Asset.Trim().ToUpperInvariant();
        row.Reference = DepositService.Cut(redeemed.Reference);
        row.RedeemedAt = redeemed.RedeemedAt?.ToUniversalTime() ?? now;
        row.ProtectedCode = null;
        row.NextLookupAt = null;
        row.UpdatedAt = now;
        if (asset is null || redeemed.Amount <= 0)
        {
            // Redeemed, and the exchange did not say what the card held: no amount can be credited.
            row.State = GiftCardRedemptionState.Undecided;
            row.Detail = "The exchange redeemed the code and did not say what the card held.";
            await db.SaveChangesAsync(uncancelled);
            logger.LogWarning("Gift card for invoice {InvoiceId} on {AccountKey}: redeemed, but the exchange did not say what the card held. A person decides.",
                row.InvoiceId, row.AccountKey);
            return new GiftCardAnswer(GiftCardOutcome.Unknown, new PayerText(UnknownText));
        }

        // The invoice gets the money when it takes the card's asset. It is asked again here: at an
        // exchange that reads no card before it is redeemed, the asset is known only now.
        var paymentMethodId = ExchangePayAssets.IdOf(asset);
        var takes = assets.TryGetAsset(paymentMethodId, out _);
        if (takes)
        {
            try
            {
                takes = await invoices.GetAsync(row.InvoiceId, uncancelled) is { } invoice && Takes(invoice, asset);
            }
            catch (Exception e)
            {
                // Not known. The payment is tried, and BTCPay Server's answer decides.
                logger.LogWarning(e, "Gift card for invoice {InvoiceId}: the invoice could not be read after the card was redeemed", row.InvoiceId);
            }
        }

        using var accountLock = await locks.AcquireAsync(row.AccountKey, uncancelled);
        var deposit = new DepositData
        {
            Id = AccountService.NewId(),
            AccountId = row.AccountId,
            AccountKey = row.AccountKey,
            DepositId = DepositService.GiftCardIdPrefix + row.Id,
            Asset = asset,
            Amount = redeemed.Amount,
            State = DepositState.Settled,
            RawStatus = "redeemed",
            IsInternal = true,
            Timestamp = row.RedeemedAt.Value,
            FirstSeen = now,
            LastSeen = now,
            // The database's time, like that of every deposit: it is held against the time a balance was read.
            CreditedSeenAt = await db.NowAsync(uncancelled),
            // Counted and moved on with the deposits only where the exchange says it credits their wallet,
            // and never on an account that has become a main account since: nothing there is counted.
            OutsideLedger = !support.CreditedWithDeposits || account.Role != AccountRole.Receive,
            Attribution = takes ? AttributionKind.Matched : AttributionKind.Unmatched,
            Reason = takes
                ? $"Redeemed from a {support.ProductName} at the checkout of this invoice."
                : $"Redeemed from a {support.ProductName} at the checkout of invoice {row.InvoiceId}, which does not take {asset}.",
            StoreId = takes ? row.StoreId : null,
            InvoiceId = takes ? row.InvoiceId : null,
            PaymentMethodId = takes ? paymentMethodId : null
        };
        db.Deposits.Add(deposit);
        row.State = GiftCardRedemptionState.Redeemed;
        row.Asset = asset;
        row.Amount = redeemed.Amount;
        row.DepositRowId = deposit.Id;
        row.Detail = detail;
        // The entry and the money it stands for are written together, or neither is.
        await db.SaveChangesAsync(uncancelled);
        logger.LogInformation("Gift card for invoice {InvoiceId} on {AccountKey}: redeemed, {Amount} {Asset}", row.InvoiceId, row.AccountKey, redeemed.Amount, asset);
        if (!takes)
        {
            logger.LogWarning("Gift card for invoice {InvoiceId} on {AccountKey}: the invoice does not take {Asset}. The money waits among the deposits for a decision.",
                row.InvoiceId, row.AccountKey, asset);
            return new GiftCardAnswer(GiftCardOutcome.Kept, new PayerText(KeptText, Digits.Plain(redeemed.Amount), asset)) { Asset = asset, Amount = redeemed.Amount };
        }

        var accounts = new Dictionary<string, AccountData>(StringComparer.Ordinal) { [account.Id] = account };
        var outcome = await deposits.RecordAsync(db, deposit, null, accounts, false, uncancelled);
        if (outcome is PaymentRecordOutcome.Conflict or PaymentRecordOutcome.InvoiceUnavailable)
        {
            // BTCPay Server answered that this invoice does not get the payment. The store has the money,
            // and a person decides where it goes.
            await DepositService.GiveBackAsync(db, deposit.Id, row.InvoiceId,
                $"Redeemed from a {support.ProductName} at the checkout of invoice {row.InvoiceId}, which could not take the payment.", uncancelled);
            return new GiftCardAnswer(GiftCardOutcome.Kept, new PayerText(KeptText, Digits.Plain(redeemed.Amount), asset)) { Asset = asset, Amount = redeemed.Amount };
        }
        try
        {
            await recorder.WriteInvoiceLogAsync(row.InvoiceId,
                $"A {support.ProductName}{Ending(row.CodeHint)} was redeemed for this invoice: {Digits.Plain(redeemed.Amount)} {asset}.", false, uncancelled);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Invoice {InvoiceId}: the note about a redeemed gift card could not be written", row.InvoiceId);
        }
        // Without a payment on record the deposit keeps its invoice, and the payment is made up for like
        // every payment that could not be written.
        return new GiftCardAnswer(GiftCardOutcome.Credited,
            new PayerText(deposit.PaymentId is null ? CreditedSoonText : CreditedText, Digits.Plain(redeemed.Amount), asset))
        {
            Asset = asset,
            Amount = redeemed.Amount
        };
    }

    // ---- Looking up ----------------------------------------------------------------------------

    /// <summary>
    /// Looks up the entries whose outcome nobody knows and that are due: those whose answer was lost, and
    /// those that still read as on their way long after they were sent. Called by a loop of its own.
    /// </summary>
    /// <returns>How many entries reached an outcome.</returns>
    public async Task<int> LookUpAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        List<(string Id, string AccountKey)> due;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            due = (await db.GiftCardRedemptions.AsNoTracking()
                    .Where(g => (g.State == GiftCardRedemptionState.Sending || g.State == GiftCardRedemptionState.Unknown) && g.NextLookupAt <= now)
                    .OrderBy(g => g.NextLookupAt).ThenBy(g => g.Id)
                    .Select(g => new { g.Id, g.AccountKey })
                    .Take(LookupBatch)
                    .ToListAsync(cancellationToken))
                .Select(g => (g.Id, g.AccountKey)).ToList();
        }
        var ended = 0;
        foreach (var (id, accountKey) in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var turn = await _turns.AcquireAsync(accountKey, cancellationToken);
            if (await LookUpOneAsync(id, cancellationToken))
                ended++;
        }
        return ended;
    }

    private async Task<bool> LookUpOneAsync(string id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.GiftCardRedemptions.FirstOrDefaultAsync(g => g.Id == id, cancellationToken);
        var now = time.GetUtcNow();
        if (row is null || row.State is not (GiftCardRedemptionState.Sending or GiftCardRedemptionState.Unknown) || row.NextLookupAt > now)
            return false;

        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.AccountId, cancellationToken);
        if (account is null || !string.Equals(account.AccountKey, row.AccountKey, StringComparison.Ordinal))
            return await LeaveToPersonAsync(db, row, "The account is no longer connected, so the outcome cannot be looked up.");
        // A key that may belong to another account of the exchange knows nothing of what the old one sent.
        if (account.KeyChangedAt is { } changed && (row.SentAtByDatabase is not { } sent || changed > sent))
            return await LeaveToPersonAsync(db, row, "The account's API key was replaced after the code was sent, so the outcome cannot be looked up with it.");
        if (ExchangeRegistry.Find(account.Exchange)?.GiftCards is not { } support)
            return await LeaveToPersonAsync(db, row, "This version cannot look up a gift card at this exchange.");

        var sentAt = row.SentAt ?? row.CreatedAt;
        string? code = null;
        if (support.ListsRedemptions && !secrets.TryUnprotect(row.ProtectedCode, out code))
            return await LeaveToPersonAsync(db, row, "The code is no longer readable on this server, so the exchange's list of redeemed codes cannot be asked about it.");
        if (code is null && (support.NumberLabel is null || row.Number is null))
            return await LeaveToPersonAsync(db, row, "The exchange offers no way to look up whether a code was redeemed.");

        // Only what the exchange is asked stands inside the try: an error of the database while the
        // answer is written down is the run's, and the next run starts from what is stored.
        GiftCardRedemption? redeemed = null;
        var redeemable = false;
        try
        {
            IGiftCards client;
            client = clients.GetClient(account);
            using var limit = new CancellationTokenSource(CallLimit, time);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            if (code is not null)
                redeemed = await client.GetGiftCardRedemptionAsync(code, sentAt - ListReach, both.Token);
            else
                redeemable = (await client.CheckGiftCardAsync(row.Number!, both.Token)).Valid;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            row.Lookups++;
            row.Detail = DepositService.Cut("The outcome could not be looked up: " + ErrorText.Describe(e));
            if (now >= row.LookupUntil)
                return await LeaveToPersonAsync(db, row, row.Detail!);
            row.NextLookupAt = now + StepAfter(row.Lookups);
            row.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            return false;
        }
        if (redeemed is not null)
        {
            await CompleteAsync(db, row, account, support, redeemed);
            return true;
        }
        if (code is not null)
            return await AbsentAsync(db, row, sentAt, "The exchange's list of redeemed codes does not have the code.");
        // A card that can still be redeemed was not redeemed. One that cannot was redeemed by someone,
        // and a read by number does not say by whom.
        return redeemable
            ? await AbsentAsync(db, row, sentAt, "Read by its number after the code was sent, the card could still be redeemed.")
            : await LeaveToPersonAsync(db, row, "Read by its number, the card can no longer be redeemed. The exchange does not say which account redeemed it.");
    }

    /// <summary>The wait after so many lookups that failed: a minute, then twice as long each time, an hour at most.</summary>
    internal static TimeSpan StepAfter(int lookups) =>
        lookups >= 7 ? LongestLookupStep : TimeSpan.FromTicks(FirstLookup.Ticks << Math.Max(0, lookups - 1));

    /// <summary>
    /// A lookup did not find the code redeemed. That proves it was not only some time after the send; until
    /// then the entry is looked up again.
    /// </summary>
    private async Task<bool> AbsentAsync(ExchangePayDbContext db, GiftCardRedemptionData row, DateTimeOffset sentAt, string detail)
    {
        var now = time.GetUtcNow();
        row.UpdatedAt = now;
        if (now < sentAt + AbsenceWait)
        {
            row.NextLookupAt = sentAt + AbsenceWait;
            await db.SaveChangesAsync(CancellationToken.None);
            return false;
        }
        row.State = GiftCardRedemptionState.NotRedeemed;
        row.Detail = detail;
        row.ProtectedCode = null;
        row.NextLookupAt = null;
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogInformation("Gift card for invoice {InvoiceId} on {AccountKey}: the code was not redeemed. {Detail}", row.InvoiceId, row.AccountKey, detail);
        return true;
    }

    private async Task<bool> LeaveToPersonAsync(ExchangePayDbContext db, GiftCardRedemptionData row, string detail)
    {
        row.State = GiftCardRedemptionState.Undecided;
        row.Detail = detail;
        row.ProtectedCode = null;
        row.NextLookupAt = null;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogWarning("Gift card for invoice {InvoiceId} on {AccountKey}: nobody knows whether the code was redeemed, and a person has to decide. {Detail}",
            row.InvoiceId, row.AccountKey, detail);
        return true;
    }

    // ---- What a payer typed --------------------------------------------------------------------

    /// <summary>
    /// What a payer typed, without blanks where blanks mean nothing. Empty for nothing; null when it is
    /// longer than anything of its kind or holds a character that is no text.
    /// </summary>
    private static string? Typed(string? value, int longest, bool keepBlanks)
    {
        if (value is null)
            return "";
        var text = keepBlanks ? value : string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
        return text.Length > longest || text.Any(char.IsControl) ? null : text;
    }

    /// <summary>
    /// The digest by which a code is known again. Small and capital letters count as the same: where the
    /// exchange tells them apart, two codes that differ in nothing else are taken for one here, which
    /// refuses one entry too many and never sends a code twice.
    /// </summary>
    internal static string HashOf(string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code.ToUpperInvariant())));

    /// <summary>The last characters of a code, for a person who tells cards apart. None of a code too short to give any away.</summary>
    internal static string HintOf(string code) => code.Length >= 8 ? code[^4..] : "";

    /// <summary>How a sentence names a card by those characters; nothing where there are none.</summary>
    private static string Ending(string hint) => hint.Length == 0 ? "" : " ending in " + hint;

    /// <summary>What the exchange is told about who redeems: a digest of the invoice, which names nobody.</summary>
    private static string ReferenceOf(string invoiceId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(invoiceId)))[..24];
}
