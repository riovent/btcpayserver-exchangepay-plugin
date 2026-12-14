using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.WhiteBit;

/// <summary>
/// WhiteBIT calls one web address per account about deposits, withdrawals and codes. A deposit call says
/// that the history is worth reading now; it is not turned into a record, because it lacks the id the
/// history gives the same deposit.
/// </summary>
public sealed class WhiteBitWebhook : IWebhookHandler
{
    public IReadOnlyList<string> SetupHints { get; } =
    [
        "In WhiteBIT open the API keys page, go to the web-hook settings and enter this server's webhook address. WhiteBIT only calls HTTPS addresses on port 443.",
        "Press \"Generate a new key\" and store the secret here. WhiteBIT shows it only once.",
        "Prove that the domain is yours the way WhiteBIT asks: a DNS TXT record with the webhook's public key, or a file whiteBIT-verification.txt with that key in the root of the domain.",
        "Switch the webhook on. An account has one webhook, so a second server cannot share the account.",
        "WhiteBIT does not repeat a call that was missed for a day, so payments are still looked up on a timer."
    ];

    public WebhookResponse Handle(WebhookRequest request, ExchangeCredentials credentials, string? webhookSecret)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(credentials);
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
            return WebhookResponse.Rejected;
        var signature = Header(request, "X-TXC-SIGNATURE")?.Trim();
        if (string.IsNullOrEmpty(signature))
            return WebhookResponse.Rejected;
        // The webhook has a key pair of its own. WhiteBIT's description of the signature only says
        // "api_secret", so a call signed with the API key's secret is accepted as well: only WhiteBIT and
        // the account owner know either.
        var content = Verified(request, signature, webhookSecret) ?? Verified(request, signature, credentials.ApiSecret);
        if (content is null)
            return WebhookResponse.Rejected;
        // WhiteBIT wants a 200 for every call it made, whatever the call was about.
        return new WebhookResponse(200, null, null, Parse(content));
    }

    /// <summary>Returns the JSON the signature vouches for, or null when the signature does not fit.</summary>
    private static string? Verified(WebhookRequest request, string signature, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
            return null;
        var payload = Header(request, "X-TXC-PAYLOAD")?.Trim();
        var decoded = Decode(payload);
        // As in the private API: the signature covers the base64 text of the payload header. The JSON to
        // trust is then what that header holds, not the body next to it.
        if (payload is not null && decoded is not null && Matches(secret, Encoding.UTF8.GetBytes(payload), signature))
            return Encoding.UTF8.GetString(decoded);
        // WhiteBIT does not spell out what is signed. The body itself is the other reading of its text.
        var body = request.Body ?? "";
        if (body.Length > 0 && Matches(secret, Encoding.UTF8.GetBytes(body), signature))
            return body;
        if (decoded is not null && Matches(secret, decoded, signature))
            return Encoding.UTF8.GetString(decoded);
        return null;
    }

    private static bool Matches(string secret, ReadOnlySpan<byte> signed, string signature)
    {
        var expected = Encoding.ASCII.GetBytes(WhiteBitSigner.Sign(secret, signed));
        var given = Encoding.ASCII.GetBytes(signature.ToLowerInvariant());
        // Compared in fixed time so the answer time tells nothing about how much of a forged signature was right.
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    private static byte[]? Decode(string? base64)
    {
        if (string.IsNullOrEmpty(base64))
            return null;
        var buffer = new byte[base64.Length];
        return Convert.TryFromBase64String(base64, buffer, out var written) ? buffer[..written] : null;
    }

    private static string? Header(WebhookRequest request, string name)
    {
        if (request.Headers.TryGetValue(name, out var value))
            return value;
        // The caller is asked for a dictionary that ignores case; this covers one that does not.
        foreach (var header in request.Headers)
            if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                return header.Value;
        return null;
    }

    /// <summary>
    /// Reads a verified call: {"method":"deposit.processed","params":{...},"id":"..."}. Every change of a
    /// deposit is worth a look at the history: accepted, updated, processed, canceled, frozen.
    /// </summary>
    internal static IReadOnlyList<DepositHint> Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.Str("method") is not { } method || !method.StartsWith("deposit.", StringComparison.Ordinal))
                return [];
            // Calls about withdrawals and codes are not deposits, and a deposit call always names its ticker.
            if (root.Obj("params") is not { } parameters || parameters.Str("ticker") is not { Length: > 0 } ticker)
                return [];
            return [new DepositHint(Asset(ticker))];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The asset of a hint, or null when the ticker is not a plain asset code. WhiteBIT's own example of a
    /// deposit call shows "USDT_ETH"; rather than guess what such a ticker means, the hint goes out without an asset.
    /// </summary>
    private static string? Asset(string ticker)
    {
        ticker = ticker.Trim();
        return ticker.Length > 0 && ticker.All(char.IsAsciiLetterOrDigit) ? ticker.ToUpperInvariant() : null;
    }
}
