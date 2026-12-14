using BTCPayServer.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

/// <summary>How prompt details and payment details are written into BTCPay Server's invoice data.</summary>
public static class ExchangePayJson
{
    /// <summary>BTCPay Server's own blob serializer, the one every payment method handler uses.</summary>
    public static JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;

    public static JToken ToToken(object value) => JToken.FromObject(value, Serializer);

    /// <summary>
    /// Reads prompt details. An ExchangePay prompt always has details, but callers hand in whatever the
    /// invoice holds: nothing at all gives empty details, not an error.
    /// </summary>
    public static ExchangePayPromptDetails ParsePromptDetails(JToken? details)
    {
        if (details is null || details.Type is JTokenType.Null or JTokenType.Undefined)
            return new ExchangePayPromptDetails();
        if (details.Type is not JTokenType.Object)
            throw new FormatException("Invalid ExchangePay prompt details");
        var parsed = details.ToObject<ExchangePayPromptDetails>(Serializer) ?? new ExchangePayPromptDetails();
        parsed.Networks ??= [];
        return parsed;
    }

    public static ExchangePayPaymentDetails ParsePaymentDetails(JToken? details)
    {
        if (details is null || details.Type is JTokenType.Null or JTokenType.Undefined)
            return new ExchangePayPaymentDetails();
        if (details.Type is not JTokenType.Object)
            throw new FormatException("Invalid ExchangePay payment details");
        return details.ToObject<ExchangePayPaymentDetails>(Serializer) ?? new ExchangePayPaymentDetails();
    }
}
