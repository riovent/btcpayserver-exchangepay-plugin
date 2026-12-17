namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// How often one caller may tell the checkout page's endpoint which network a payer picked. A payer calls
/// once for each network looked at; many payers behind one address are still far below the limit.
/// </summary>
/// <remarks>
/// A table of its own, so that whoever floods the webhook address does not turn payers away and whoever
/// floods the checkout does not keep an exchange's call out.
/// </remarks>
public sealed class CheckoutRateLimit(TimeProvider time) : CallerRateLimit(time);
