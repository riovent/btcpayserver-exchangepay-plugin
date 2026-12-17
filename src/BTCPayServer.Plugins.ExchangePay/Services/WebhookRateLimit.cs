namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// How often one caller may call the webhook address. An exchange calls a few times per deposit, for all
/// accounts of this server from the same few addresses.
/// </summary>
/// <remarks>
/// A webhook call only makes an account be read sooner, and the watcher reads every account an invoice
/// waits on at the store's interval whether a call came or not: a call that is refused delays nothing for
/// longer than that.
/// </remarks>
public sealed class WebhookRateLimit(TimeProvider time) : CallerRateLimit(time);
