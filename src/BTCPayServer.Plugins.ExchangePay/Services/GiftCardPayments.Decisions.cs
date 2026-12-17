using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What became of a person's decision about an entry of a gift card.</summary>
/// <param name="Outcome">Whether the decision was written, and why not when it was not.</param>
/// <param name="Money">
/// Where the card's money went when the decision put it among the deposits: to the invoice
/// (<see cref="GiftCardOutcome.Credited"/>) or to the store, for a decision there
/// (<see cref="GiftCardOutcome.Kept"/>). Null when the decision put no money anywhere.
/// </param>
public sealed record GiftCardDecision(DecisionOutcome Outcome, GiftCardOutcome? Money = null);

// A person's decisions about an entry nobody could tell the outcome of.
public sealed partial class GiftCardPayments
{
    public const string RedeemedAction = "GiftCardRedeemed";
    public const string RedeemedUnwrittenAction = "GiftCardRedeemedUnwritten";
    public const string NotRedeemedAction = "GiftCardNotRedeemed";

    public const string LookFirstText = "Tick the box to confirm that you looked at the account at the exchange.";
    public const string EntryChangedText = "The entry has changed since the page was loaded. Look at it again.";
    public const string NotWaitingText = "This entry does not wait for a decision.";
    public const string DecisionBusyText = "A gift card is being redeemed on this account right now. Try again in a moment.";

    public const string SaidRedeemedText = "A person said that the exchange redeemed the code.";
    public const string SaidRedeemedUnwrittenText =
        "A person said that the exchange redeemed the code. What the card held is not known here, so nothing was written on the invoice and nothing was put among the deposits.";
    public const string SaidNotRedeemedText = "A person said that the exchange did not redeem the code.";

    /// <summary>
    /// True when "the exchange redeemed it" can put the card's money among the deposits: the entry knows
    /// what the card holds, from the read by its number, and its account is still the one the code was
    /// sent for. An amount is never taken from a person: where the entry knows none, the same decision
    /// ends the entry and writes no money anywhere.
    /// </summary>
    public static bool KnowsMoney(GiftCardRedemptionData row, AccountData? account)
    {
        ArgumentNullException.ThrowIfNull(row);
        return !string.IsNullOrWhiteSpace(row.Asset) && row.Amount > 0m && account is not null &&
               string.Equals(account.AccountKey, row.AccountKey, StringComparison.Ordinal) &&
               ExchangeRegistry.Find(account.Exchange)?.GiftCards is not null;
    }

    /// <summary>
    /// A person says that the exchange redeemed the code of an entry that waits for a decision. Where the
    /// entry knows what the card holds, the money is put among the deposits and written on the invoice
    /// exactly as for a card the exchange answered about. Where it does not, the entry ends as redeemed
    /// and nothing is written: the money is in the account, and the person credits the invoice by hand.
    /// </summary>
    /// <param name="seenUpdatedAt">The entry's <c>UpdatedAt</c> the page showed.</param>
    /// <param name="looked">The box that says the person looked at the account at the exchange.</param>
    public Task<GiftCardDecision> RedeemedByPersonAsync(string storeId, string userId, string entryId, DateTimeOffset seenUpdatedAt, bool looked,
        string? note, CancellationToken cancellationToken = default) =>
        DecideAsync(storeId, userId, entryId, seenUpdatedAt, looked, note, redeemed: true, cancellationToken);

    /// <summary>
    /// A person says that the exchange did not redeem the code of an entry that waits for a decision. The
    /// entry ends as not redeemed, and the code can be entered again.
    /// </summary>
    /// <param name="seenUpdatedAt">The entry's <c>UpdatedAt</c> the page showed.</param>
    /// <param name="looked">The box that says the person looked at the account at the exchange.</param>
    public Task<GiftCardDecision> NotRedeemedByPersonAsync(string storeId, string userId, string entryId, DateTimeOffset seenUpdatedAt, bool looked,
        string? note, CancellationToken cancellationToken = default) =>
        DecideAsync(storeId, userId, entryId, seenUpdatedAt, looked, note, redeemed: false, cancellationToken);

    private async Task<GiftCardDecision> DecideAsync(string storeId, string userId, string entryId, DateTimeOffset seenUpdatedAt, bool looked,
        string? note, bool redeemed, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        static GiftCardDecision No(string why) => new(DecisionOutcome.No(why));

        string? accountKey;
        await using (var read = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            accountKey = await read.GiftCardRedemptions.AsNoTracking().Where(g => g.Id == entryId && g.StoreId == storeId)
                .Select(g => g.AccountKey).FirstOrDefaultAsync(cancellationToken);
        }
        if (accountKey is null)
            return No(SettlementDecisions.NotThisStoreText);
        // Only somebody who looked at the exchange can know what no lookup could tell.
        if (!looked)
            return No(LookFirstText);

        // In the account's turn, like an entry and a lookup: neither changes the entry meanwhile.
        if (await TakeTurnAsync(accountKey, cancellationToken) is not { } turn)
            return No(DecisionBusyText);
        using (turn)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var row = await db.GiftCardRedemptions.FirstOrDefaultAsync(g => g.Id == entryId, cancellationToken);
            if (row is null || row.StoreId != storeId)
                return No(SettlementDecisions.NotThisStoreText);
            if (row.State != GiftCardRedemptionState.Undecided)
                return No(NotWaitingText);
            if (row.UpdatedAt != seenUpdatedAt)
                return No(EntryChangedText);

            var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.AccountId, cancellationToken);
            var writesMoney = redeemed && KnowsMoney(row, account);
            var decision = new DecisionData
            {
                Id = AccountService.NewId(),
                StoreId = storeId,
                UserId = userId,
                At = await db.NowAsync(cancellationToken),
                Action = !redeemed ? NotRedeemedAction : writesMoney ? RedeemedAction : RedeemedUnwrittenAction,
                GiftCardId = row.Id,
                AccountId = account?.Id,
                Details = JsonConvert.SerializeObject(new
                {
                    entry = row.Id, invoice = row.InvoiceId, codeEnding = row.CodeHint, asset = row.Asset, amount = row.Amount
                }),
                Note = DecisionText.Note(note)
            };
            // The decision is written with what it changes, or neither is.
            db.Decisions.Add(decision);
            logger.LogInformation("Gift card for invoice {InvoiceId} on {AccountKey}: {Action} by {UserId}.", row.InvoiceId, row.AccountKey, decision.Action, userId);
            if (writesMoney)
            {
                var answer = await CompleteAsync(db, row, account!, ExchangeRegistry.Find(account!.Exchange)!.GiftCards!,
                    new GiftCardRedemption
                    {
                        Asset = row.Asset!, Amount = row.Amount!.Value, Reference = row.Reference, RedeemedAt = row.RedeemedAt ?? row.SentAt
                    }, WithNote(SaidRedeemedText, decision.Note));
                return new GiftCardDecision(DecisionOutcome.Yes(decision.Id), answer.Outcome);
            }

            var now = time.GetUtcNow();
            if (redeemed)
            {
                row.State = GiftCardRedemptionState.Redeemed;
                row.RedeemedAt ??= row.SentAt ?? now;
                row.Detail = WithNote(SaidRedeemedUnwrittenText, decision.Note);
            }
            else
            {
                row.State = GiftCardRedemptionState.NotRedeemed;
                row.Detail = WithNote(SaidNotRedeemedText, decision.Note);
            }
            row.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            return new GiftCardDecision(DecisionOutcome.Yes(decision.Id));
        }
    }

    /// <summary>The sentence an entry keeps about a person's decision, with what the person typed.</summary>
    private static string WithNote(string sentence, string note) =>
        DepositService.Cut(note.Length == 0 ? sentence : $"{sentence} Their note: {note}")!;
}
