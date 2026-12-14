using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.CryptoCom;

/// <summary>
/// The user.transactions channel of the user WebSocket. Crypto.com pushes the account's journal entries:
/// asset and amount, no network, address or deposit id. A deposit entry is the signal to read the history.
/// </summary>
public sealed class CryptoComPushClient(PushClientContext context)
    : WebSocketPushClient(context.Connector, context.Time, context.Options.Credentials)
{
    internal const string Channel = "user.transactions";
    private const long AuthId = 1;
    private const long SubscribeId = 2;
    private const string Heartbeat = "public/heartbeat";
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private readonly Uri _uri = CryptoComExchange.Descriptor.ResolveWebSocketBase(context.Options)
                                ?? throw new InvalidOperationException("Crypto.com has no WebSocket address for this region.");
    private readonly ExchangeCredentials _credentials = context.Options.Credentials;

    /// <summary>
    /// Time to wait between connecting and the first request. The request limit of a new connection is
    /// cut down to what is left of the second it was opened in, and Crypto.com asks for a one second pause.
    /// </summary>
    internal TimeSpan ConnectPause { get; init; } = TimeSpan.FromSeconds(1);

    protected override Task<Uri> GetUriAsync(CancellationToken cancellationToken) => Task.FromResult(_uri);

    // The server sends a heartbeat every 30 seconds and expects an answer; the client sends none of its own.
    // Two heartbeats in a row that did not arrive mean the connection is dead.
    protected override TimeSpan SilenceTimeout => TimeSpan.FromSeconds(75);

    protected override async Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        if (ConnectPause > TimeSpan.Zero)
            await Task.Delay(ConnectPause, Time, cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HandshakeTimeout);
        try
        {
            var auth = BuildAuth(_credentials, AuthId, Time.GetUtcNow().ToUnixTimeMilliseconds(), out var signature);
            // An answer that repeats the login must not put the signature into the last problem.
            Secret(signature);
            await channel.SendAsync(auth, timeout.Token).ConfigureAwait(false);
            await WaitForAsync(channel, AuthId, "The login was rejected.", timeout.Token).ConfigureAwait(false);
            await channel.SendAsync(BuildSubscribe(SubscribeId, Time.GetUtcNow().ToUnixTimeMilliseconds()), timeout.Token).ConfigureAwait(false);
            await WaitForAsync(channel, SubscribeId, "The subscription was rejected.", timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PushStreamException("Crypto.com did not confirm the login and the subscription in time.");
        }
    }

    /// <summary>Reads until the answer to the request arrives. Heartbeats that come in between are answered.</summary>
    private static async Task WaitForAsync(IWebSocketChannel channel, long id, string failure, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false)
                          ?? throw new PushStreamException("Crypto.com closed the connection before the subscription was confirmed.");
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (HeartbeatAnswer(root) is { } answer)
            {
                await channel.SendAsync(answer, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (root.Str("id") != id.Inv())
                continue;
            var code = root.Str("code");
            if (code is null or "0")
                return;
            throw new ExchangeApiException(ExchangeKind.CryptoCom, null, code, root.Str("message") ?? failure);
        }
    }

    /// <summary>Login: the REST signature over the method, the id, the key and the nonce, without parameters.</summary>
    /// <param name="signature">The signature inside the message, for the caller to keep out of error texts.</param>
    internal static string BuildAuth(ExchangeCredentials credentials, long id, long nonce, out string signature)
    {
        var sig = signature = CryptoComSigner.Sign(credentials.ApiSecret, "public/auth", id, credentials.ApiKey, [], nonce);
        return JsonSerializer.Serialize(new
        {
            id,
            method = "public/auth",
            api_key = credentials.ApiKey,
            sig,
            nonce
        });
    }

    internal static string BuildSubscribe(long id, long nonce) =>
        JsonSerializer.Serialize(new
        {
            id,
            method = "subscribe",
            @params = new { channels = new[] { Channel } },
            nonce
        });

    /// <summary>The answer the server expects to its heartbeat: the same id back. Null for any other message.</summary>
    internal static string? HeartbeatAnswer(JsonElement root)
    {
        if (root.Str("method") != Heartbeat || !root.TryGetProperty("id", out var id))
            return null;
        return $$"""{"id":{{id.GetRawText()}},"method":"public/respond-heartbeat"}""";
    }

    protected override async ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(message);
        if (HeartbeatAnswer(doc.RootElement) is { } answer)
        {
            await channel.SendAsync(answer, cancellationToken).ConfigureAwait(false);
            return NoHints;
        }
        return Parse(doc.RootElement);
    }

    internal static IReadOnlyList<DepositHint> Parse(string message)
    {
        using var doc = JsonDocument.Parse(message);
        return Parse(doc.RootElement);
    }

    private static IReadOnlyList<DepositHint> Parse(JsonElement root)
    {
        if (root.Str("method") != "subscribe")
            return NoHints;
        // An error on the channel after it was confirmed: start over with a fresh connection.
        if (root.Str("code") is { } code and not "0")
            throw new PushStreamException($"Crypto.com reported an error on the transactions channel (code {code}).");
        if (root.Obj("result") is not { } result || (result.Str("channel") ?? result.Str("subscription")) != Channel)
            return NoHints;
        var hints = new List<DepositHint>();
        foreach (var entry in result.Arr("data"))
        {
            // ONCHAIN_DEPOSIT is the documented type. Any other type with "deposit" in its name is treated
            // the same way: a hint only makes the history be read, so one too many costs nothing.
            var type = entry.Str("journal_type") ?? "";
            if (!type.Contains("DEPOSIT", StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry.Dec("transaction_qty") is <= 0)
                continue;
            if (entry.Str("instrument_name") is { Length: > 0 } asset)
                hints.Add(new DepositHint(asset.ToUpperInvariant()));
        }
        return hints;
    }
}
