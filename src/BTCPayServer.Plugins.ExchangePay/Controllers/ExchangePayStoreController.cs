using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// What every settings page of the plugin shares. Only people who may change the store's settings get in;
/// the route, the store and the anti-forgery check are those of <see cref="ExchangePayPageController"/>.
/// </summary>
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
public abstract class ExchangePayStoreController(IStringLocalizer stringLocalizer) : ExchangePayPageController(stringLocalizer);
