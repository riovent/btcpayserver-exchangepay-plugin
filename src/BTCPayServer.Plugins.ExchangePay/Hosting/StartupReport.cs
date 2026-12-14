using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Rates;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Says in the server log what the plugin decided while the services were being registered, when there was
/// no log to write to yet.
/// </summary>
public sealed class StartupReport(ExchangePayAssets assets, ExchangePayDefaultRules.Plan rates, PayoutSupport payouts, ILogger<StartupReport> logger) : IStartupTask
{
    public Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        if (assets.ConfigurationError is { } error)
            logger.LogWarning("ExchangePay: {Error}", error);
        if (assets.LeftOut.Count > 0)
        {
            logger.LogWarning(
                "ExchangePay: {Assets} can't be offered: BTCPay Server uses the code for a national currency and would price the asset as that currency.",
                string.Join(", ", assets.LeftOut));
        }
        if (rates.LeftOut.Count > 0)
        {
            logger.LogWarning(
                "ExchangePay: no default rate rule could be added for {Assets}. Set a rate rule for them in the store's rate settings.",
                string.Join(", ", rates.LeftOut));
        }
        if (payouts.Failure is { } failure)
        {
            logger.LogError(
                "ExchangePay: payouts from exchange accounts are not offered, because BTCPay Server's network object could not be built: {Failure}",
                failure);
        }
        logger.LogInformation("ExchangePay: {Count} asset(s) available as payment methods", assets.All.Count);
        return Task.CompletedTask;
    }
}
