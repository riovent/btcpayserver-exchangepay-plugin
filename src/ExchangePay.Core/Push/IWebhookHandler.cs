namespace ExchangePay.Core.Push;

/// <summary>An HTTP call an exchange made to the merchant's server.</summary>
/// <param name="Headers">Request headers, names compared without regard to case.</param>
/// <param name="Body">The raw body, exactly as received: signatures are computed over it.</param>
public sealed record WebhookRequest(string Method, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>What to answer and what the call means.</summary>
/// <param name="StatusCode">HTTP status to answer with. 401 when the call could not be verified.</param>
/// <param name="Body">Body the exchange expects back, if any.</param>
/// <param name="Hints">Deposits the call announces. Empty for calls about anything else.</param>
public sealed record WebhookResponse(int StatusCode, string? Body, string? ContentType, IReadOnlyList<DepositHint> Hints)
{
    public static WebhookResponse Rejected { get; } = new(401, null, null, []);
}

/// <summary>
/// Verifies and reads the webhook calls of one exchange. Like every push, a webhook only speeds things up:
/// the deposit history stays the source of truth.
/// </summary>
public interface IWebhookHandler
{
    /// <summary>How the merchant switches the webhook on at the exchange, as short steps.</summary>
    IReadOnlyList<string> SetupHints { get; }

    /// <summary>
    /// Checks that the call really comes from the exchange for this account and returns what it announces.
    /// A call that fails the check gets <see cref="WebhookResponse.Rejected"/>.
    /// </summary>
    /// <param name="webhookSecret">The secret the merchant set for webhooks at the exchange, when the exchange has one.</param>
    WebhookResponse Handle(WebhookRequest request, ExchangeCredentials credentials, string? webhookSecret);
}
