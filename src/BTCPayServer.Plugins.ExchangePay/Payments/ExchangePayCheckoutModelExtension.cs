using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Reservations;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

/// <summary>Gives the checkout page what the ExchangePay component needs: the networks and the selection.</summary>
public sealed class ExchangePayCheckoutModelExtension(AssetDefinition asset) : ICheckoutModelExtension
{
    // The plugin's own mark, the drawing of docs/images/exchangepay-logo.svg, and not the logo of any exchange
    // or asset. BTCPay Server draws it next to the status of an invoice that was paid this way and in the
    // middle of the checkout's QR code. It is written into the page, so no request is made for it.
    internal const string Icon =
        "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 512 512' width='512' height='512' role='img' aria-label='ExchangePay'%3E%3Ctitle%3EExchangePay%3C/title%3E%3Cdefs%3E%3ClinearGradient id='c-bg' x1='0' y1='0' x2='1' y2='1'%3E%3Cstop offset='0' stop-color='%232C1F73'/%3E%3Cstop offset='1' stop-color='%23120B33'/%3E%3C/linearGradient%3E%3C/defs%3E%3Crect width='512' height='512' rx='112' fill='url(%23c-bg)'/%3E%3Cg fill='none' stroke='%23B9B2E8' stroke-width='24' stroke-linecap='round'%3E%3Cpath d='M150 256C262 256 252 130 366 130'/%3E%3Cpath d='M150 256H366'/%3E%3Cpath d='M150 256C262 256 252 382 366 382'/%3E%3C/g%3E%3Ccircle cx='150' cy='256' r='52' fill='%23FFFFFF'/%3E%3Ccircle cx='366' cy='130' r='38' fill='%23FFB547'/%3E%3Ccircle cx='366' cy='256' r='38' fill='%2335D69B'/%3E%3Ccircle cx='366' cy='382' r='38' fill='%235AA9FF'/%3E%3C/svg%3E";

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
