using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Push;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What to answer an exchange's webhook call with.</summary>
public sealed record WebhookAnswer(int StatusCode, string? Body, string? ContentType)
{
    /// <summary>Unknown account and wrong token look the same from outside.</summary>
    public static WebhookAnswer NotFound { get; } = new(404, null, null);
}

/// <summary>
/// A webhook call whose address was right: the account it is for and what the account's exchange needs to
/// check and read the call. Made by <see cref="WebhookService.CheckAddressAsync"/> and good for that one call.
/// </summary>
public sealed class WebhookCall
{
    internal WebhookCall(string accountId, string accountKey, IWebhookHandler handler, ExchangeCredentials credentials, string? webhookSecret)
    {
        AccountId = accountId;
        AccountKey = accountKey;
        Handler = handler;
        Credentials = credentials;
        WebhookSecret = webhookSecret;
    }

    internal string AccountId { get; }
    internal string AccountKey { get; }
    internal IWebhookHandler Handler { get; }
    internal ExchangeCredentials Credentials { get; }
    internal string? WebhookSecret { get; }
}

/// <summary>
/// Takes the calls exchanges make to the server about new deposits. A call only makes the watcher read the
/// account sooner; nothing is credited from what a call says.
/// </summary>
/// <remarks>
/// A call is taken in two steps so that whoever receives it can check the address before reading anything
/// the caller sends with it: <see cref="CheckAddressAsync"/> needs the address alone, <see cref="Handle"/>
/// the headers and the body.
/// </remarks>
public sealed class WebhookService(
    AccountService accounts,
    SecretProtector secrets,
    DepositWatcher watcher,
    ILogger<WebhookService> logger)
{
    public const int MaxBodyBytes = 64 * 1024;

    // Compared against when there is no token to compare with, so that case takes as long as a wrong token.
    private static readonly byte[] NoToken = Encoding.UTF8.GetBytes(SecretProtector.NewToken());

    /// <summary>
    /// A token nobody was given, in the form tokens are stored in. It stands in for the stored token of an
    /// account that does not exist or has no webhook address, so that refusing such a call takes the same
    /// steps as refusing a wrong token: a stored token is unprotected, then compared.
    /// </summary>
    private readonly string _nobodysToken = secrets.Protect(SecretProtector.NewToken());

    /// <summary>True when the token given in the address is the account's token. Takes the same time either way.</summary>
    public static bool TokenMatches(string? given, string? expected)
    {
        var a = Encoding.UTF8.GetBytes(given ?? "");
        var b = expected is null ? NoToken : Encoding.UTF8.GetBytes(expected);
        var equal = CryptographicOperations.FixedTimeEquals(SHA256.HashData(a), SHA256.HashData(b));
        return equal && expected is { Length: > 0 };
    }

    /// <summary>
    /// True for text an account's id can consist of. Anything else in the address (a control character the
    /// database refuses, a text of any length) is answered like an unknown account without asking the database.
    /// </summary>
    internal static bool CanBeAccountId(string? accountId)
    {
        if (accountId is not { Length: > 0 and <= 64 })
            return false;
        foreach (var c in accountId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                return false;
        }
        return true;
    }

    /// <summary>
    /// The call the address stands for, or null when it is not the webhook address of an account. Needs
    /// nothing but the address, so it comes before any header or body is read.
    /// </summary>
    public async Task<WebhookCall?> CheckAddressAsync(string accountId, string token, CancellationToken cancellationToken = default)
    {
        // Only something that can be an account's id is looked up at all: the address comes from anyone.
        // Whether it is looked up depends on the caller's own text alone, so it says nothing about any account.
        var stored = CanBeAccountId(accountId) ? await accounts.FindWebhookTokenAsync(accountId, cancellationToken) : null;
        // No such account, an account without a webhook address and a wrong token must not differ, in the
        // answer or in the work behind it: each is one read that returns at most the stored token, one
        // stored token unprotected and one comparison.
        var readable = secrets.TryUnprotect(stored ?? _nobodysToken, out var expected);
        if (!TokenMatches(token, readable ? expected : null) || stored is null)
            return null;

        // The address was right: only now is the account itself read.
        if (await accounts.FindAsync(accountId, cancellationToken) is not { } account ||
            ExchangeRegistry.Find(account.Exchange)?.Webhook is not { } handler ||
            !secrets.TryUnprotectCredentials(account.Credentials, out var credentials))
            return null;

        string? webhookSecret = null;
        if (secrets.TryUnprotect(account.WebhookSecret, out var secret))
            webhookSecret = secret;
        return new WebhookCall(account.Id, account.AccountKey, handler, credentials, webhookSecret);
    }

    /// <summary>Checks what was sent to a right address and, when it announces a deposit, has the account read.</summary>
    public WebhookAnswer Handle(WebhookCall call, WebhookRequest request)
    {
        WebhookResponse response;
        try
        {
            response = call.Handler.Handle(request, call.Credentials, call.WebhookSecret);
        }
        catch (Exception ex)
        {
            // The body comes from outside and is never logged.
            logger.LogWarning("Account {AccountId}: a webhook call could not be read ({Error})", call.AccountId, ex.GetType().Name);
            return new WebhookAnswer(400, null, null);
        }
        if (response.Hints.Count > 0)
        {
            watcher.RequestRead(call.AccountKey, TimeSpan.Zero);
            watcher.RequestRead(call.AccountKey, PushHub.FollowUpDelay);
        }
        return new WebhookAnswer(response.StatusCode, response.Body, response.ContentType);
    }
}
