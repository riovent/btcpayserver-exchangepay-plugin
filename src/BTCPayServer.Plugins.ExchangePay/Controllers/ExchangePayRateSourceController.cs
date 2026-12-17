using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Plugins.ExchangePay.Rates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The page of the combined rate source, which BTCPay Server's rate settings link the source's name to (see
/// <see cref="ExchangePayRates.CombinedRoute"/>). Whoever sees that link is signed in, and the page says
/// nothing a store keeps to itself, so it asks for no store. It is given nothing it could ask an exchange
/// with: opening it reads nothing and sends nothing.
/// </summary>
[StopsWithRemoval]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public sealed class ExchangePayRateSourceController : Controller
{
    [HttpGet(ExchangePayRates.CombinedRoute)]
    public IActionResult Combined() => Content(ExchangePayRates.DescribeCombined(ExchangePayRates.Sources), "application/json");
}
