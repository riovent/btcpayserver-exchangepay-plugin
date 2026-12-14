using System.Globalization;
using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.KuCoin;

/// <summary>
/// The classic private stream, topic /account/balance. KuCoin pushes balance changes only: asset, delta and
/// the kind of event, no network, address or deposit id. A change that may be a deposit is the signal to
/// read the history.
/// </summary>
public sealed class KuCoinPushClient(PushClientContext context)
    : WebSocketPushClient(context.Connector, context.Time, context.Options.Credentials)
{
    internal const string BalanceTopic = "/account/balance";
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private readonly KuCoinClient _rest = new(context.Http, context.Options, context.Time);
    private readonly ExchangeConnectionOptions _options = context.Options;

    // The token call tells how often to ping and how long a pong may take; these are the documented
    // values (18 s and 10 s) until it has answered.
    private TimeSpan _pingInterval = PingEvery(18_000);
    private TimeSpan _silenceTimeout = SilentAfter(PingEvery(18_000), 10_000);

    protected override TimeSpan PingInterval => _pingInterval;

    // Every ping is answered with a pong, so a healthy stream is never silent for longer than this.
    protected override TimeSpan SilenceTimeout => _silenceTimeout;

    protected override string? PingMessage => $$"""{"id":"{{NewId()}}","type":"ping"}""";

    /// <summary>
    /// KuCoin hands out a token and the server to use for every connection. The address that comes out of
    /// this holds the token, so it never goes into a log or an error message: the token is named as a secret
    /// of the connection, and what the framework says about an address it could not reach is not passed on.
    /// </summary>
    protected override async Task<Uri> GetUriAsync(CancellationToken cancellationToken)
    {
        var data = KuCoinClient.Data(await _rest.SignedAsync(HttpMethod.Post, "/api/v1/bullet-private", [], null, cancellationToken).ConfigureAwait(false));
        var token = data.Str("token");
        if (string.IsNullOrEmpty(token))
            throw new ExchangeApiException(ExchangeKind.KuCoin, null, null, "KuCoin returned no token for the private stream.");
        Secret(token);
        var server = data.Arr("instanceServers").FirstOrDefault(s => IsWss(s.Str("endpoint")));
        if (server.Long("pingInterval") is { } interval && interval > 0)
        {
            _pingInterval = PingEvery(interval);
            _silenceTimeout = SilentAfter(_pingInterval, server.Long("pingTimeout") ?? 10_000);
        }
        // An address set by hand wins; otherwise the server KuCoin named, and the region's host as a last resort.
        var endpoint = _options.WebSocketUri is not null
            ? KuCoinExchange.Descriptor.ResolveWebSocketBase(_options)
            : server.Str("endpoint") is { } named ? new Uri(named) : KuCoinExchange.Descriptor.ResolveWebSocketBase(_options);
        if (endpoint is null)
            throw new PushStreamException("KuCoin has no WebSocket address for this region.");
        return WithToken(endpoint, token, Guid.NewGuid().ToString("N"));
    }

    internal static Uri WithToken(Uri endpoint, string token, string connectId)
    {
        var builder = new UriBuilder(endpoint);
        var query = $"token={Uri.EscapeDataString(token)}&connectId={Uri.EscapeDataString(connectId)}";
        builder.Query = builder.Query.Length > 1 ? $"{builder.Query.TrimStart('?')}&{query}" : query;
        return builder.Uri;
    }

    protected override async Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HandshakeTimeout);
        try
        {
            // The connection is usable only after KuCoin's welcome message.
            await WaitForAsync(channel, "welcome", null, timeout.Token).ConfigureAwait(false);
            var id = NewId();
            await channel.SendAsync(BuildSubscribe(id), timeout.Token).ConfigureAwait(false);
            await WaitForAsync(channel, "ack", id, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PushStreamException("KuCoin did not confirm the balance subscription in time.");
        }
    }

    private static async Task WaitForAsync(IWebSocketChannel channel, string type, string? id, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false)
                          ?? throw new PushStreamException("KuCoin closed the connection before the subscription was confirmed.");
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            var received = root.Str("type");
            if (received == "error")
                throw Rejected(root);
            if (received == type && (id is null || root.Str("id") == id))
                return;
        }
    }

    /// <summary>The subscription to every balance change of the account, with an acknowledgement asked for.</summary>
    internal static string BuildSubscribe(string id) =>
        JsonSerializer.Serialize(new { id, type = "subscribe", topic = BalanceTopic, privateChannel = true, response = true });

    protected override ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Parse(message));

    internal static IReadOnlyList<DepositHint> Parse(string message)
    {
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        switch (root.Str("type"))
        {
            case "message" when root.Str("topic") == BalanceTopic:
                var data = root.Obj("data") ?? default;
                return MayBeDeposit(data) && data.Str("currency") is { Length: > 0 } asset
                    ? [new DepositHint(asset.ToUpperInvariant())]
                    : NoHints;
            case "error":
                // KuCoin reports an expired token and a dropped subscription this way: start over.
                throw Rejected(root);
            default:
                // welcome, ack and the pongs that answer our pings.
                return NoHints;
        }
    }

    /// <summary>
    /// "main.deposit" is the documented event of a deposit to the funding account. A deposit to an address
    /// on the spot side and a transfer from another KuCoin user have no event name of their own, so any
    /// other rise of a funding or spot balance that is not a trade counts as well.
    /// </summary>
    private static bool MayBeDeposit(JsonElement data)
    {
        var relation = data.Str("relationEvent") ?? "";
        if (relation.Equals("main.deposit", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!decimal.TryParse(data.Str("availableChange"), NumberStyles.Float, CultureInfo.InvariantCulture, out var change) || change <= 0)
            return false;
        return relation.Length == 0
               || relation.StartsWith("main.", StringComparison.OrdinalIgnoreCase)
               || relation.Equals("trade.transfer", StringComparison.OrdinalIgnoreCase)
               || relation.Equals("trade.other", StringComparison.OrdinalIgnoreCase)
               || relation.Equals("other", StringComparison.OrdinalIgnoreCase);
    }

    private static ExchangeApiException Rejected(JsonElement root) =>
        new(ExchangeKind.KuCoin, null, root.Str("code"), root.Str("data") ?? "The private stream reported an error.");

    private string NewId() => Time.GetUtcNow().ToUnixTimeMilliseconds().Inv();

    private static bool IsWss(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeWss;

    /// <summary>A little ahead of what KuCoin asks for, so a late timer does not cost the connection.</summary>
    private static TimeSpan PingEvery(long serverIntervalMs) =>
        TimeSpan.FromMilliseconds(Math.Clamp(serverIntervalMs - 3_000, 5_000, 30_000));

    private static TimeSpan SilentAfter(TimeSpan pingInterval, long pongTimeoutMs) =>
        pingInterval + TimeSpan.FromMilliseconds(Math.Clamp(pongTimeoutMs, 5_000, 60_000)) + TimeSpan.FromSeconds(5);
}
