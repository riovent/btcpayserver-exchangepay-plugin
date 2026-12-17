using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using NicolasDorier.RateLimits;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>What the checkout page calls when the payer picks a network or enters a gift card.</summary>
[StopsWithRemoval]
[AllowAnonymous]
public sealed class ExchangePayCheckoutController(
    ExchangePayPromptService prompts,
    GiftCardPayments giftCards,
    IRateLimitService rateLimits,
    CheckoutRateLimit callers,
    IStringLocalizer stringLocalizer) : Controller
{
    public sealed class NetworkRequest
    {
        public string? Network { get; set; }
    }

    /// <summary>
    /// What the payer typed for a gift card. A class and no record: nothing prints its fields, so a code
    /// cannot reach a log through it.
    /// </summary>
    public sealed class GiftCardRequest
    {
        /// <summary>Which exchange's gift card it is, by the id the checkout's data gave for it.</summary>
        public string? Kind { get; set; }
        public string? Code { get; set; }
        public string? Number { get; set; }
        public string? Passphrase { get; set; }
        /// <summary>What the payer was shown the card holds and said yes to; empty on the first call.</summary>
        public string? ConfirmAsset { get; set; }
        public string? ConfirmAmount { get; set; }
    }

    /// <summary>
    /// Anonymous like the checkout page itself: whoever has the invoice link may pay it. Nothing from the
    /// body is used but the network id, and that is checked against what the invoice offers.
    /// </summary>
    /// <remarks>
    /// Whoever calls is counted first. The limit per invoice below is asked only after the invoice was
    /// read, so without the count per caller every call with an invented invoice id costs that read.
    /// </remarks>
    [HttpPost(ExchangePayConstants.NetworkRoute)]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> SelectNetwork(string invoiceId, string paymentMethodId, [FromBody] NetworkRequest? request,
        CancellationToken cancellationToken)
    {
        if (!callers.Admits(HttpContext.Connection.RemoteIpAddress))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = TooManyRequests() });

        var result = await prompts.SelectNetworkAsync(invoiceId, paymentMethodId, request?.Network,
            // Per invoice, as BTCPay does for its other public invoice calls: one invoice can't be used to
            // keep the exchanges busy, and other payers are not slowed down.
            () => rateLimits.Throttle(ZoneLimits.PublicInvoices, $"{ExchangePayConstants.NetworkThrottleScope}:{invoiceId}", cancellationToken),
            cancellationToken);
        return result.Status switch
        {
            SelectNetworkStatus.Selected or SelectNetworkStatus.Unchanged => Ok(new
            {
                networkId = result.Details!.NetworkId,
                networkName = result.Details.NetworkName,
                address = result.Details.Address,
                memo = result.Details.Memo
            }),
            SelectNetworkStatus.NotFound => NotFound(),
            SelectNetworkStatus.Throttled => StatusCode(StatusCodes.Status429TooManyRequests, Error(result)),
            SelectNetworkStatus.Unavailable => StatusCode(StatusCodes.Status409Conflict, Error(result)),
            _ => BadRequest(Error(result))
        };
    }

    /// <summary>
    /// Takes a gift card for an invoice. Anonymous like the checkout page itself: whoever has the invoice
    /// link may pay it, and a card that is redeemed here pays this invoice and nothing else.
    /// </summary>
    /// <remarks>
    /// The same two limits as a pick of a network, in the same order. The one per invoice matters more
    /// here: every entry that passes it is a question to the exchange, and an exchange locks an account
    /// out of gift cards after a few wrong codes. The answer is always a sentence for the payer and what
    /// became of the card; the status says only whether the call was let through.
    /// </remarks>
    [HttpPost(ExchangePayConstants.GiftCardRoute)]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> EnterGiftCard(string invoiceId, [FromBody] GiftCardRequest? request, CancellationToken cancellationToken)
    {
        if (!callers.Admits(HttpContext.Connection.RemoteIpAddress))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { outcome = Named(GiftCardOutcome.Unavailable), text = TooManyRequests() });

        var held = false;
        var answer = await giftCards.EnterAsync(new GiftCardEntry
        {
            InvoiceId = invoiceId,
            Exchange = request?.Kind ?? "",
            Code = request?.Code ?? "",
            Number = request?.Number,
            Passphrase = request?.Passphrase,
            ConfirmAsset = request?.ConfirmAsset,
            // Digits and a point, as the page was given them. Anything else is no confirmation, and the
            // payer is asked again.
            ConfirmAmount = decimal.TryParse(request?.ConfirmAmount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var confirmed) ? confirmed : null
        }, async () =>
        {
            held = !await rateLimits.Throttle(ZoneLimits.PublicInvoices, $"{ExchangePayConstants.GiftCardThrottleScope}:{invoiceId}", cancellationToken);
            return !held;
        }, cancellationToken);
        var said = new
        {
            outcome = Named(answer.Outcome),
            text = stringLocalizer[answer.Text.Template, answer.Text.Arguments].Value,
            asset = answer.Asset,
            amount = answer.Amount is { } amount ? Digits.Plain(amount) : null
        };
        return held ? StatusCode(StatusCodes.Status429TooManyRequests, said) : Ok(said);
    }

    // The outcome as the page's script reads it.
    private static string Named(GiftCardOutcome outcome) => outcome.ToString().ToLowerInvariant();

    private string TooManyRequests() => stringLocalizer[ExchangePayPromptService.TooManyRequestsText].Value;

    /// <summary>
    /// The checkout page shows this sentence to the payer as it is, so it goes through the server's
    /// translations here, as the page's own texts do where the page is made.
    /// </summary>
    private object Error(SelectNetworkResult result) =>
        new { error = result.Text is { } text ? stringLocalizer[text.Template, text.Arguments].Value : null };
}
