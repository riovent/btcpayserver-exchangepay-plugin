using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Reservations;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

/// <summary>Gives the checkout page what the ExchangePay component needs: the networks and the selection.</summary>
public sealed class ExchangePayCheckoutModelExtension(AssetDefinition asset) : ICheckoutModelExtension
{
    // A neutral icon (a coin with two arrows), not the logo of any exchange or asset.
    internal const string Icon =
        "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'%3E%3Ccircle cx='32' cy='32' r='32' fill='%23019493'/%3E%3Cpath d='M20 25h20l-5-5m9 19H24l5 5' stroke='white' stroke-width='4' fill='none' stroke-linecap='round' stroke-linejoin='round'/%3E%3C/svg%3E";

    public PaymentMethodId PaymentMethodId { get; } = ExchangePayAssets.GetPaymentMethodId(asset.Code);
    public string Image => Icon;
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context.Handler is not ExchangePayPaymentMethodHandler handler || handler.PaymentMethodId != PaymentMethodId)
            return;
        var details = handler.ParsePaymentPromptDetails(context.Prompt.Details);
        var model = context.Model;
        model.CheckoutBodyComponentName = ExchangePayConstants.CheckoutComponentName;
        model.ShowPayInWalletButton = false;
        model.PaymentMethodCurrency = asset.Code;
        model.Address = details.Address ?? "";
        // A plain address is the safest QR code: wallets that read amounts from QR codes may round them,
        // and no payment URI means the same on every network.
        model.InvoiceBitcoinUrl = details.Address ?? "";
        model.InvoiceBitcoinUrlQR = details.Address ?? "";
        model.AdditionalData[ExchangePayConstants.CheckoutDataKey] = BuildData(context.InvoiceEntity.Id, details);
    }

    /// <summary>The data of the checkout component. Holds nothing about the merchant's accounts.</summary>
    internal JObject BuildData(string invoiceId, ExchangePayPromptDetails details)
    {
        var data = new JObject
        {
            ["asset"] = asset.Code,
            ["assetName"] = asset.Name,
            // Relative to the server's root path, which the page knows.
            ["selectPath"] = $"i/{Uri.EscapeDataString(invoiceId)}/exchangepay/{Uri.EscapeDataString(PaymentMethodId.ToString())}/network",
            ["networks"] = new JArray(details.Networks.Select(n => new JObject
            {
                ["id"] = n.Id,
                ["name"] = n.Name,
                ["minDeposit"] = n.MinDeposit is { } min ? Plain(min) : null,
                ["memoRequired"] = n.MemoRequired
            }))
        };
        if (!details.HasSelection)
            return data;
        var network = details.Networks.FirstOrDefault(n => n.Id == details.NetworkId);
        data["selected"] = new JObject
        {
            ["networkId"] = details.NetworkId,
            ["networkName"] = details.NetworkName ?? network?.Name ?? details.NetworkId,
            ["address"] = details.Address,
            ["memo"] = string.IsNullOrEmpty(details.Memo) ? null : details.Memo,
            // The exchange asks for a memo on this network but gave none: say so rather than show nothing.
            ["memoRequired"] = network?.MemoRequired ?? false,
            ["minDeposit"] = (details.MinDeposit ?? network?.MinDeposit) is { } min ? Plain(min) : null,
            ["exactAmount"] = details.Mode == MatchMode.ExactAmount
        };
        return data;
    }

    private static string Plain(decimal value) => value.ToString("0.##################", System.Globalization.CultureInfo.InvariantCulture);
}
