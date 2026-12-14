using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.Bitget;

/// <summary>
/// The spot "account" channel of the private stream of a classic account. Bitget pushes the new balance of
/// a coin when a deposit is credited: coin and amounts held, no network, address or deposit id. A balance
/// that went up is the signal to read the deposit list.
/// </summary>
public sealed class BitgetPushClient(PushClientContext context)
    : WebSocketPushClient(context.Connector, context.Time, context.Options.Credentials)
{
    internal const string SubscribeMessage = """{"op":"subscribe","args":[{"instType":"SPOT","channel":"account","coin":"default"}]}""";
    private const string Channel = "account";
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(15);

    private readonly Uri _uri = BitgetExchange.Descriptor.ResolveWebSocketBase(context.Options)
                                ?? throw new InvalidOperationException("Bitget has no WebSocket address for this region.");
    private readonly ExchangeCredentials _credentials = context.Options.Credentials;

    // What each coin held when it was last pushed on this connection. A push carries balances, not changes.
    private readonly Dictionary<string, decimal> _held = new(StringComparer.Ordinal);

    protected override Task<Uri> GetUriAsync(CancellationToken cancellationToken) => Task.FromResult(_uri);

    // Bitget wants the text "ping" every 30 seconds, answers "pong" and cuts a connection that sent none
    // for two minutes. With a pong due every 30 seconds, a longer silence means the connection is dead.
    protected override string? PingMessage => "ping";
    protected override TimeSpan PingInterval => TimeSpan.FromSeconds(30);
    protected override TimeSpan SilenceTimeout => TimeSpan.FromSeconds(75);

    protected override async Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        _held.Clear();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OpenTimeout);
        try
        {
            var login = BuildLogin(_credentials, Time.GetUtcNow(), out var signature);
            // An answer that repeats the login must not put the signature into the last problem.
            Secret(signature);
            await channel.SendAsync(login, timeout.Token).ConfigureAwait(false);
            await WaitForAsync(channel, "login", timeout.Token).ConfigureAwait(false);
            await channel.SendAsync(SubscribeMessage, timeout.Token).ConfigureAwait(false);
            await WaitForAsync(channel, "subscribe", timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PushStreamException("Bitget did not confirm the login and the subscription in time.");
        }
    }

    /// <summary>
    /// The login message: base64 HMAC-SHA256 of timestamp + "GET" + "/user/verify". The timestamp is in
    /// seconds, as in Bitget's own samples, although the field's description speaks of milliseconds.
    /// </summary>
    /// <param name="signature">The signature inside the message, for the caller to keep out of error texts.</param>
    internal static string BuildLogin(ExchangeCredentials credentials, DateTimeOffset now, out string signature)
    {
        var timestamp = now.ToUnixTimeSeconds();
        var sign = signature = RequestSigner.Bitget(credentials.ApiSecret, timestamp, "GET", "/user/verify", "");
        var buffer = new ArrayBufferWriter<byte>();
        // The relaxed encoder keeps the "+" of a base64 signature as it is.
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("op", "login");
            w.WriteStartArray("args");
            w.WriteStartObject();
            w.WriteString("apiKey", credentials.ApiKey);
            w.WriteString("passphrase", credentials.Passphrase ?? "");
            w.WriteString("timestamp", timestamp.Inv());
            w.WriteString("sign", sign);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Reads until Bitget confirms the step. An error event means it was refused.</summary>
    private async Task WaitForAsync(IWebSocketChannel channel, string step, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false)
                          ?? throw new PushStreamException($"Bitget closed the connection before the {step} was confirmed.");
            if (!IsJson(message))
                continue;
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            var name = root.Str("event");
            var code = root.Str("code");
            if (name == "error" || (name == step && code is not (null or "0")))
            {
                // The login carries the key, the passphrase and a signature. No known answer repeats them, and
                // none of them, however an answer writes it, gets into the last problem: see PushError.
                throw new ExchangeApiException(ExchangeKind.Bitget, null, code,
                    _credentials.Redact(NullIfEmpty(root.Str("msg")) ?? $"The {step} was rejected."));
            }
            if (name != step)
                continue;
            // Only the confirmation of the account channel counts as subscribed.
            if (step == "subscribe" && root.Obj("arg")?.Str("channel") != Channel)
                continue;
            return;
        }
    }

    protected override async ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        // Not documented for this direction, but cheap to answer should the server ever ask.
        if (message == "ping")
        {
            await channel.SendAsync("pong", cancellationToken).ConfigureAwait(false);
            return NoHints;
        }
        return Parse(message);
    }

    /// <summary>
    /// A hint for every coin that holds more than at its last push, or that shows up for the first time
    /// with something in it. The first push after subscribing lists what the account already holds, which
    /// cannot be told apart from a deposit into an empty account; those hints cost one extra read.
    /// </summary>
    internal IReadOnlyList<DepositHint> Parse(string message)
    {
        // "pong" and anything else that is not an object.
        if (!IsJson(message))
            return NoHints;
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        if (root.Str("event") == "error")
            throw new PushStreamException($"Bitget reported an error on the stream (code {root.Str("code")}).");
        if (root.Obj("arg")?.Str("channel") != Channel)
            return NoHints;
        List<DepositHint>? hints = null;
        foreach (var item in root.Arr("data"))
        {
            var coin = item.Str("coin")?.ToUpperInvariant();
            if (string.IsNullOrEmpty(coin))
                continue;
            // Everything of the coin that is in the account, so that an order that locks or frees funds
            // does not look like a deposit.
            var held = (item.Dec("available") ?? 0m) + (item.Dec("frozen") ?? 0m) + (item.Dec("locked") ?? 0m);
            var more = _held.TryGetValue(coin, out var before) ? held > before : held > 0;
            _held[coin] = held;
            if (more)
                (hints ??= []).Add(new DepositHint(coin));
        }
        return (IReadOnlyList<DepositHint>?)hints ?? NoHints;
    }

    private static bool IsJson(string message) => message.AsSpan().TrimStart().StartsWith("{");

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
