using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.Okx;

/// <summary>
/// The deposit-info channel of OKX's business WebSocket. OKX pushes the deposit record itself, with the
/// same fields as the deposit history, from the moment it first sees the deposit.
/// </summary>
public sealed class OkxPushClient(PushClientContext context)
    : WebSocketPushClient(context.Connector, context.Time, context.Options.Credentials)
{
    internal const string Channel = "deposit-info";
    private const string SubscribeId = "deposits";
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(15);

    private readonly Uri _uri = OkxExchange.Descriptor.ResolveWebSocketBase(context.Options)
                                ?? throw new InvalidOperationException("OKX has no WebSocket address for this region.");
    private readonly ExchangeCredentials _credentials =
        string.IsNullOrWhiteSpace(context.Options.Credentials.Passphrase)
            ? throw new ArgumentException("OKX needs the API key passphrase.", nameof(context))
            : context.Options.Credentials;
    private string? _accountId;

    // OKX closes a connection that carried nothing for 30 seconds and answers the text "ping" with "pong".
    protected override string? PingMessage => "ping";
    protected override TimeSpan PingInterval => TimeSpan.FromSeconds(20);

    // With a pong every 20 seconds, a minute of silence means the connection is dead.
    protected override TimeSpan SilenceTimeout => TimeSpan.FromSeconds(60);

    protected override async Task<Uri> GetUriAsync(CancellationToken cancellationToken)
    {
        // A main account also hears about the deposits of its sub-accounts. The account's own id tells them
        // apart; it never changes, so it is asked for once.
        if (_accountId is null)
        {
            try
            {
                var account = await new OkxClient(context.Http, context.Options, Time).GetAccountAsync(cancellationToken).ConfigureAwait(false);
                _accountId = account.AccountId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The stream works without it; records that could belong to a sub-account then come as plain hints.
            }
        }
        return _uri;
    }

    protected override async Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OpenTimeout);
        try
        {
            var login = BuildLogin(_credentials, Time.GetUtcNow(), out var signature);
            // OKX answers a request it cannot read with the request itself. The key and the passphrase are
            // kept out of the last problem anyway; the signature is named here so that it is too.
            Secret(signature);
            await channel.SendAsync(login, timeout.Token).ConfigureAwait(false);
            await WaitForAsync(channel, "login", timeout.Token).ConfigureAwait(false);
            await channel.SendAsync(BuildSubscribe(), timeout.Token).ConfigureAwait(false);
            await WaitForAsync(channel, "subscribe", timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PushStreamException("OKX did not confirm the login and the subscription in time.");
        }
    }

    /// <summary>
    /// Login: the signature is the REST one over a fixed request, timestamp (Unix seconds) + "GET" + "/users/self/verify".
    /// </summary>
    /// <param name="signature">The signature inside the message, for the caller to keep out of error texts.</param>
    internal static string BuildLogin(ExchangeCredentials credentials, DateTimeOffset now, out string signature)
    {
        var timestamp = now.ToUnixTimeSeconds().Inv();
        var sign = signature = RequestSigner.Okx(credentials.ApiSecret, timestamp, "GET", "/users/self/verify");
        return JsonSerializer.Serialize(new
        {
            op = "login",
            args = new[] { new { apiKey = credentials.ApiKey, passphrase = credentials.Passphrase, timestamp, sign } }
        });
    }

    internal static string BuildSubscribe() =>
        JsonSerializer.Serialize(new { id = SubscribeId, op = "subscribe", args = new[] { new { channel = Channel } } });

    /// <summary>Reads until OKX confirms the login or the subscription. An error answer ends the connection.</summary>
    private static async Task WaitForAsync(IWebSocketChannel channel, string expectedEvent, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false)
                          ?? throw new PushStreamException($"OKX closed the connection before the {expectedEvent} was confirmed.");
            if (!IsJsonObject(message))
                continue;
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            var name = root.Str("event");
            if (name == "error")
                throw new ExchangeApiException(ExchangeKind.Okx, null, root.Str("code"), root.Str("msg") ?? $"The {expectedEvent} was rejected.");
            if (name != expectedEvent)
                continue;
            // The login answer carries a code, "0" for success. The subscribe answer names the channel.
            if (expectedEvent == "login" && root.Str("code") is { } code && code != "0")
                throw new ExchangeApiException(ExchangeKind.Okx, null, code, root.Str("msg") ?? "The login was rejected.");
            if (expectedEvent == "subscribe" && root.Obj("arg")?.Str("channel") is { } channelName && channelName != Channel)
                continue;
            return;
        }
    }

    protected override ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Parse(message, OkxExchange.Descriptor.Chains, _accountId));

    /// <param name="accountId">The uid of the account that subscribed, when it is known.</param>
    internal static IReadOnlyList<DepositHint> Parse(string message, ChainMap chains, string? accountId)
    {
        // "pong" and anything else that is not a JSON object carries no news.
        if (!IsJsonObject(message))
            return NoHints;
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        switch (root.Str("event"))
        {
            case "error":
                throw new ExchangeApiException(ExchangeKind.Okx, null, root.Str("code"), root.Str("msg") ?? "OKX reported an error on the stream.");
            case "notice":
                // Sent about a minute before OKX closes connections for an upgrade. Reconnecting now loses nothing.
                throw new PushStreamException("OKX announced that it will close the connection.");
            case "channel-conn-count-error":
                throw new PushStreamException("OKX dropped the subscription because too many connections use the channel.");
        }

        if (root.Obj("arg")?.Str("channel") != Channel)
            return NoHints;
        var hints = new List<DepositHint>();
        foreach (var item in root.Arr("data"))
        {
            var asset = NullIfEmpty(item.Str("ccy")?.ToUpperInvariant());
            switch (Owner(item, accountId))
            {
                case Ownership.Other:
                    // Credited to a sub-account, which is a different account for the plugin.
                    continue;
                case Ownership.Unknown:
                    hints.Add(new DepositHint(asset));
                    continue;
            }
            try
            {
                var record = OkxClient.ParseDeposit(item, chains);
                hints.Add(new DepositHint(record.Asset, record));
            }
            catch (FormatException)
            {
                // A record that cannot be read still says that something arrived; the history will tell what.
                hints.Add(new DepositHint(asset));
            }
        }
        return hints;
    }

    private enum Ownership { Own, Other, Unknown }

    /// <summary>
    /// Whose deposit a pushed record is. Its uid is the account that received it; subAcct is that account's
    /// name when it is a sub-account and empty when it is a main account.
    /// </summary>
    private static Ownership Owner(JsonElement item, string? accountId)
    {
        var receiver = NullIfEmpty(item.Str("uid"));
        if (accountId is not null && receiver is not null)
            return accountId == receiver ? Ownership.Own : Ownership.Other;
        // Without the ids: a sub-account never hears about its main account, so a record without a
        // sub-account name is the subscriber's own. A named sub-account can be this account or one below it.
        return NullIfEmpty(item.Str("subAcct")) is null ? Ownership.Own : Ownership.Unknown;
    }

    private static bool IsJsonObject(string message) => message.AsSpan().TrimStart().StartsWith("{");

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
