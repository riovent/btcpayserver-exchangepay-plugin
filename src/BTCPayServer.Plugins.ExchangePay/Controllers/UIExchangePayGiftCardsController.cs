using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The gift cards payers entered at the checkouts of a store: the list of them, the page of one, and the
/// two things a person can say about an entry whose outcome nothing else could find out. The pages read
/// through <see cref="GiftCardPages"/>; a decision is taken by <see cref="GiftCardPayments"/>, which checks
/// everything again, so nothing here decides what a form is allowed to do.
/// </summary>
public sealed class UIExchangePayGiftCardsController(GiftCardPages pages, GiftCardPayments cards, IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    public const string CreditedText = "The entry is closed as redeemed. What the card held is written on the invoice.";
    public const string KeptText =
        "The entry is closed as redeemed. The invoice could not take what the card held, so it waits among the deposits for a decision.";
    public const string UnwrittenText =
        "The entry is closed as redeemed. Nothing was written on the invoice: what the card held is not known here, so credit the invoice by hand.";
    public const string NotRedeemedText = "The entry is closed as not redeemed. The code can be entered again.";

    [HttpGet("gift-cards")]
    public async Task<IActionResult> GiftCards(string? state = null, string? account = null, string? invoice = null, int skip = 0, int count = 0) =>
        Page("GiftCards", await pages.ReadListAsync(StoreId, new GiftCardListQuery(state, account, invoice, skip, count), HttpContext.RequestAborted));

    [HttpGet("gift-cards/{entryId}")]
    public async Task<IActionResult> GiftCard(string entryId) =>
        await pages.ReadEntryAsync(StoreId, entryId, HttpContext.RequestAborted) is { } model ? Page("GiftCard", model) : NotFound();

    [HttpPost("gift-cards/{entryId}/redeemed")]
    public async Task<IActionResult> Redeemed(string entryId, long seen, bool looked, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        var decision = await cards.RedeemedByPersonAsync(StoreId, user, entryId, Seen(seen), looked, note, HttpContext.RequestAborted);
        Report(decision.Outcome, decision.Money switch
        {
            GiftCardOutcome.Credited => CreditedText,
            GiftCardOutcome.Kept => KeptText,
            _ => UnwrittenText
        });
        return RedirectToAction(nameof(GiftCard), new { storeId = StoreId, entryId });
    }

    [HttpPost("gift-cards/{entryId}/not-redeemed")]
    public async Task<IActionResult> NotRedeemed(string entryId, long seen, bool looked, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        var decision = await cards.NotRedeemedByPersonAsync(StoreId, user, entryId, Seen(seen), looked, note, HttpContext.RequestAborted);
        Report(decision.Outcome, NotRedeemedText);
        return RedirectToAction(nameof(GiftCard), new { storeId = StoreId, entryId });
    }
}
