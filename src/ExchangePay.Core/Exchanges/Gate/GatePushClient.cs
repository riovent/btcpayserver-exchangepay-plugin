using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Internal;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Exchanges.Gate;

/// <summary>
/// The private channel spot.balances. Gate pushes balance changes only: asset, delta and the kind of change,
/// no network, address or deposit id. A change that may be a deposit is the signal to read the history.
/// </summary>
public sealed class GatePushClient(PushClientContext context)
    : WebSocketPushClient(context.Connector, context.Time, context.Options.Credentials)
{
    internal const string BalancesChannel = "spot.balances";
    private static readonly TimeSpan SubscribeTimeout = TimeSpan.FromSeconds(15);

    // Changes that are the account's own doing. Everything else that raises a balance may be a deposit,
    // "other" included: how a transfer from another Gate user is labelled is not documented.
    private static readonly HashSet<string> OwnActivity = new(StringComparer.OrdinalIgnoreCase)
    {
        "withdraw", "trade-fee-deduct", "order-create", "order-match", "order-update",
        "margin-transfer", "future-transfer", "cross-margin-transfer"
    };

    private readonly ExchangeConnectionOptions _options = context.Options;
    private readonly ExchangeCredentials _credentials = context.Options.Credentials;

    protected override Task<Uri> GetUriAsync(CancellationToken cancellationToken) =>
        GateExchange.Descriptor.ResolveWebSocketBase(_options) is { } uri
            ? Task.FromResult(uri)
            : Task.FromException<Uri>(new PushStreamException("Gate has no WebSocket address for this region."));

    // Gate keeps the connection alive with WebSocket ping frames, which the socket answers by itself, and
    // sends nothing else on a quiet account. The channel's own ping gets an answer every time, which is what
    // tells a dead connection from a quiet one.
    protected override string? PingMessage => $$"""{"time":{{Time.GetUtcNow().ToUnixTimeSeconds().Inv()}},"channel":"spot.ping"}""";
    protected override TimeSpan PingInterval => TimeSpan.FromSeconds(20);
    protected override TimeSpan SilenceTimeout => TimeSpan.FromSeconds(70);

    protected override async Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SubscribeTimeout);
        try
        {
            var subscribe = BuildSubscribe(_credentials, Time.GetUtcNow().ToUnixTimeSeconds(), out var signature);
            // An answer that repeats the request must not put the signature into the last problem.
            Secret(signature);
            await channel.SendAsync(subscribe, timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var message = await channel.ReceiveAsync(timeout.Token).ConfigureAwait(false)
                              ?? throw new PushStreamException("Gate closed the connection before the subscription was confirmed.");
                using var doc = JsonDocument.Parse(message);
                var root = doc.RootElement;
                if (root.Str("channel") != BalancesChannel || root.Str("event") != "subscribe")
                    continue;
                if (Error(root) is { } error)
                    throw error;
                // A confirmed subscription carries {"status":"success"}.
                if ((root.Obj("result") ?? default).Str("status") is { } status && status != "success")
                    throw new ExchangeApiException(ExchangeKind.Gate, null, null, $"The balance subscription was answered with status '{status}'.");
                return;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PushStreamException("Gate did not confirm the balance subscription in time.");
        }
    }

    /// <summary>
    /// The signed subscription. One subscription without a payload covers every asset. The signature is the
    /// hex HMAC-SHA512 of "channel=...&amp;event=...&amp;time=..." and the time must be within a minute of Gate's.
    /// </summary>
    /// <param name="signature">The signature inside the message, for the caller to keep out of error texts.</param>
    internal static string BuildSubscribe(ExchangeCredentials credentials, long timeSeconds, out string signature)
    {
        var sign = signature = Sign(credentials.ApiSecret, BalancesChannel, "subscribe", timeSeconds);
        return JsonSerializer.Serialize(new
        {
            time = timeSeconds,
            channel = BalancesChannel,
            @event = "subscribe",
            auth = new
            {
                method = "api_key",
                KEY = credentials.ApiKey,
                SIGN = sign
            }
        });
    }

    internal static string Sign(string secret, string channel, string eventName, long timeSeconds) =>
        Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"channel={channel}&event={eventName}&time={timeSeconds.Inv()}")));

    protected override ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Parse(message));

    internal static IReadOnlyList<DepositHint> Parse(string message)
    {
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        // Everything else is an answer to a ping or to the subscription.
        if (root.Str("channel") != BalancesChannel)
            return NoHints;
        // An error on the channel after it was open: the subscription is gone, start over.
        if (Error(root) is { } error)
            throw error;
        if (root.Str("event") != "update")
            return NoHints;
        var assets = new List<string>();
        foreach (var change in root.Arr("result"))
        {
            if (MayBeDeposit(change) && change.Str("currency")?.ToUpperInvariant() is { Length: > 0 } asset && !assets.Contains(asset))
                assets.Add(asset);
        }
        return assets.Count == 0 ? NoHints : assets.Select(a => new DepositHint(a)).ToArray();
    }

    private static bool MayBeDeposit(JsonElement change)
    {
        var type = change.Str("change_type");
        if (string.Equals(type, "deposit", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!decimal.TryParse(change.Str("change"), NumberStyles.Float, CultureInfo.InvariantCulture, out var delta) || delta <= 0)
            return false;
        // Older messages carry no change type at all.
        return string.IsNullOrEmpty(type) || !OwnActivity.Contains(type);
    }

    private static ExchangeApiException? Error(JsonElement root) =>
        root.Obj("error") is { ValueKind: JsonValueKind.Object } error
            ? new ExchangeApiException(ExchangeKind.Gate, null, error.Str("code"), error.Str("message") ?? "The balance channel reported an error.")
            : null;
}
