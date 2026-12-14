using BTCPayServer.Plugins.ExchangePay.Payments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using NicolasDorier.RateLimits;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>What the checkout page calls when the payer picks a network.</summary>
[AllowAnonymous]
public sealed class ExchangePayCheckoutController(
    ExchangePayPromptService prompts,
    IRateLimitService rateLimits,
    IStringLocalizer stringLocalizer) : Controller
{
    public sealed class NetworkRequest
    {
        public string? Network { get; set; }
    }

    /// <summary>
    /// Anonymous like the checkout page itself: whoever has the invoice link may pay it. Nothing from the
    /// body is used but the network id, and that is checked against what the invoice offers.
    /// </summary>
    [HttpPost(ExchangePayConstants.NetworkRoute)]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> SelectNetwork(string invoiceId, string paymentMethodId, [FromBody] NetworkRequest? request,
        CancellationToken cancellationToken)
    {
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
    /// The checkout page shows this sentence to the payer as it is, so it goes through the server's
    /// translations here, as the page's own texts do where the page is made.
    /// </summary>
    private object Error(SelectNetworkResult result) =>
        new { error = result.Text is { } text ? stringLocalizer[text.Template, text.Arguments].Value : null };
}
