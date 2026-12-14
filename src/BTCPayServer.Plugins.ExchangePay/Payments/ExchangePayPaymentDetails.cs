using ExchangePay.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

/// <summary>What is kept with a BTCPay payment that came from an exchange deposit.</summary>
public sealed class ExchangePayPaymentDetails
{
    /// <summary>Descriptor id of the exchange.</summary>
    public string? Exchange { get; set; }
    public string? AccountId { get; set; }
    public string? AccountLabel { get; set; }
    public string? NetworkId { get; set; }
    public string? NetworkName { get; set; }
    /// <summary>The exchange's id of the deposit.</summary>
    public string? DepositId { get; set; }
    /// <summary>Blockchain transaction id. Empty for transfers inside the exchange.</summary>
    public string? TxId { get; set; }
    public string? Sender { get; set; }
    /// <summary>True for a transfer between two accounts of the same exchange.</summary>
    public bool IsInternal { get; set; }
    [JsonConverter(typeof(StringEnumConverter))]
    public DepositState State { get; set; }
    /// <summary>The exchange's own status text.</summary>
    public string? RawStatus { get; set; }
    /// <summary>True when the deposit arrived after the invoice had given its claim back.</summary>
    public bool Late { get; set; }
    /// <summary>True when a person assigned the deposit to the invoice.</summary>
    public bool AssignedManually { get; set; }
}
