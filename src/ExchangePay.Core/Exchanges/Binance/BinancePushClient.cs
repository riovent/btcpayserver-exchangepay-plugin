using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.Binance;

/// <summary>
/// The account's user data stream on the WebSocket API. Binance pushes balance changes only: asset and
/// delta, no network, address or deposit id. A positive change is the signal to read the history.
/// </summary>
public sealed class BinancePushClient(PushClientContext context)
    : WebSocketPushClient(context.Connector, context.Time, context.Options.Credentials)
{
    private const string SubscribeId = "subscribe";
    private static readonly TimeSpan SubscribeTimeout = TimeSpan.FromSeconds(15);

    private readonly Uri _uri = BinanceExchange.Descriptor.ResolveWebSocketBase(context.Options)
                                ?? throw new InvalidOperationException("Binance has no WebSocket address for this region.");
    private readonly ExchangeCredentials _credentials = context.Options.Credentials;

    protected override Task<Uri> GetUriAsync(CancellationToken cancellationToken) => Task.FromResult(_uri);

    // The server pings with WebSocket ping frames, which the socket answers by itself. Binance may be silent
    // for a long time on a quiet account, so the stream is only replaced after a longer silence.
    protected override TimeSpan SilenceTimeout => TimeSpan.FromMinutes(30);

    protected override async Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        var subscribe = BuildSubscribe(_credentials, Time.GetUtcNow().ToUnixTimeMilliseconds(), out var signature);
        // An answer that repeats the request must not put the signature into the last problem.
        Secret(signature);
        await channel.SendAsync(subscribe, cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SubscribeTimeout);
        try
        {
            while (true)
            {
                var message = await channel.ReceiveAsync(timeout.Token).ConfigureAwait(false)
                              ?? throw new PushStreamException("Binance closed the connection before the subscription was confirmed.");
                using var doc = JsonDocument.Parse(message);
                var root = doc.RootElement;
                if (root.Str("id") != SubscribeId)
                    continue;
                if (root.Long("status") == 200)
                    return;
                var error = root.Obj("error");
                throw new ExchangeApiException(ExchangeKind.Binance, null, error?.Str("code"),
                    error?.Str("msg") ?? "The user data stream subscription was rejected.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PushStreamException("Binance did not confirm the subscription in time.");
        }
    }

    /// <summary>Signed subscription: the parameters sorted by name, joined as a query string, HMAC-SHA256 in hex.</summary>
    /// <param name="signature">The signature inside the message, for the caller to keep out of error texts.</param>
    internal static string BuildSubscribe(ExchangeCredentials credentials, long timestampMs, out string signature)
    {
        var payload = RequestSigner.BuildQuery(
        [
            new("apiKey", credentials.ApiKey),
            new("timestamp", timestampMs.Inv())
        ]);
        signature = RequestSigner.Binance(credentials.ApiSecret, payload);
        return JsonSerializer.Serialize(new
        {
            id = SubscribeId,
            method = "userDataStream.subscribe.signature",
            @params = new { apiKey = credentials.ApiKey, timestamp = timestampMs, signature }
        });
    }

    protected override ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Parse(message));

    internal static IReadOnlyList<DepositHint> Parse(string message)
    {
        using var doc = JsonDocument.Parse(message);
        var payload = doc.RootElement.Obj("event") ?? doc.RootElement;
        switch (payload.Str("e"))
        {
            case "balanceUpdate":
                return payload.Dec("d") is > 0 && payload.Str("a") is { Length: > 0 } asset
                    ? [new DepositHint(asset.ToUpperInvariant())]
                    : NoHints;
            case "eventStreamTerminated":
            case "serverShutdown":
                throw new PushStreamException($"Binance ended the stream ({payload.Str("e")}).");
            default:
                return NoHints;
        }
    }
}
