using System.Globalization;
using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.Kraken;

/// <summary>
/// The "balances" channel of Kraken's authenticated WebSocket (v2). Every ledger entry of the account is
/// pushed with its type, asset and amount, but without network, address or transaction id, so an incoming
/// entry is the signal to read the deposit history.
/// </summary>
public sealed class KrakenPushClient : WebSocketPushClient
{
    private const int SubscribeRequestId = 1;
    private static readonly TimeSpan SubscribeTimeout = TimeSpan.FromSeconds(15);

    private readonly Uri _uri;
    private readonly KrakenClient _rest;

    public KrakenPushClient(PushClientContext context) : base(context.Connector, context.Time, context.Options.Credentials)
    {
        _uri = KrakenExchange.Descriptor.ResolveWebSocketBase(context.Options)
               ?? throw new InvalidOperationException("Kraken has no WebSocket address for this region.");
        _rest = new KrakenClient(context.Http, context.Options, context.Time);
    }

    // The token of the connection that is being opened. It is not a credential to keep: Kraken wants a new
    // one for every connection. While that connection lives it is as good as the key, so it is named as a
    // secret of the connection and never gets into the last problem.
    private string? _token;

    protected override async Task<Uri> GetUriAsync(CancellationToken cancellationToken)
    {
        // A token has to be used within 15 minutes and stays valid for as long as its subscription lives,
        // so it is fetched right before connecting, every time.
        _token = Secret(await _rest.GetWebSocketsTokenAsync(cancellationToken).ConfigureAwait(false));
        return _uri;
    }

    protected override string? PingMessage => """{"method":"ping"}""";

    // A subscribed connection gets a heartbeat about every second, and every ping is answered, so a minute
    // without a single message means the connection is dead.
    protected override TimeSpan SilenceTimeout => TimeSpan.FromSeconds(60);

    protected override async Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        var token = _token ?? throw new PushStreamException("The WebSocket token was not fetched.");
        _token = null;
        await channel.SendAsync(BuildSubscribe(token), cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SubscribeTimeout);
        try
        {
            while (true)
            {
                var message = await channel.ReceiveAsync(timeout.Token).ConfigureAwait(false)
                              ?? throw new PushStreamException("Kraken closed the connection before the subscription was confirmed.");
                using var doc = JsonDocument.Parse(message);
                var root = doc.RootElement;
                // Status and heartbeat messages may come first.
                if (root.Str("method") != "subscribe")
                    continue;
                if (root.Bool("success") == true)
                    return;
                // Kraken's own error text ("EGeneral:Permission denied"...), unless it would repeat the token.
                var error = root.Str("error");
                if (string.IsNullOrWhiteSpace(error) || error.Contains(token, StringComparison.Ordinal))
                    error = "The balances subscription was rejected.";
                throw new ExchangeApiException(ExchangeKind.Kraken, null, null, error);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PushStreamException("Kraken did not confirm the balances subscription in time.");
        }
    }

    /// <summary>
    /// The subscription. The snapshot is switched off: it lists every balance of the account, and a full
    /// read of the history follows every (re)connect anyway.
    /// </summary>
    internal static string BuildSubscribe(string token) =>
        JsonSerializer.Serialize(new
        {
            method = "subscribe",
            @params = new { channel = "balances", token, snapshot = false },
            req_id = SubscribeRequestId
        });

    protected override ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Parse(message));

    internal static IReadOnlyList<DepositHint> Parse(string message)
    {
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        // Heartbeats, pongs, status messages and snapshots say nothing about a new deposit.
        if (root.Str("channel") != "balances" || root.Str("type") != "update")
            return NoHints;

        var assets = new List<string>();
        foreach (var entry in root.Arr("data"))
        {
            if (!MayBeDeposit(entry) || entry.Str("asset") is not { Length: > 0 } asset)
                continue;
            var canonical = KrakenAssets.ToCanonical(asset);
            if (!assets.Contains(canonical))
                assets.Add(canonical);
        }
        return assets.Count == 0 ? NoHints : assets.Select(a => new DepositHint(a)).ToArray();
    }

    /// <summary>
    /// True for a ledger entry that adds funds from outside the account: a deposit, or a transfer that names
    /// no internal move. Trades, rewards and moves between the account's own wallets are left out.
    /// </summary>
    private static bool MayBeDeposit(JsonElement entry)
    {
        if (!decimal.TryParse(entry.Str("amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            return false;
        return entry.Str("type") switch
        {
            "deposit" => true,
            // Transfers carry a subtype when they move funds between the spot and futures wallets.
            "transfer" => string.IsNullOrEmpty(entry.Str("subtype")),
            _ => false
        };
    }
}
