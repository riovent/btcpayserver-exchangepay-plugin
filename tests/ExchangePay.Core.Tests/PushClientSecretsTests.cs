using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Binance;
using ExchangePay.Core.Exchanges.Bitget;
using ExchangePay.Core.Exchanges.CryptoCom;
using ExchangePay.Core.Exchanges.Gate;
using ExchangePay.Core.Exchanges.Kraken;
using ExchangePay.Core.Exchanges.KuCoin;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

/// <summary>
/// What a push client keeps of a problem is shown on a page and written to a log as it is. So nothing of
/// the account's key may be in it, whatever went wrong and whatever the exchange or the framework said
/// about it: not the key, the secret or the passphrase, not the signature of the sign-in, not the token of
/// the connection, and none of them in the way JSON or an address writes it.
/// </summary>
public class PushClientSecretsTests
{
    // Each holds characters that JSON and an address write differently, so every form of it shows up.
    private const string Key = "key+123/ab&c=";
    private const string Passphrase = "pa\"ss+789/&x";
    private const string Token = "to+ken/2neAiuYvAU61ZD+XAN/Mg==";
    // Kraken decodes the secret, so it is real base64: "+/+/EjRWeJq83vAR".
    private static readonly string Secret = Convert.ToBase64String([0xfb, 0xff, 0xbf, 0x12, 0x34, 0x56, 0x78, 0x9a, 0xbc, 0xde, 0xf0, 0x11]);

    // What stays readable of a text the exchange sent, and what may never be seen of a text the framework made.
    private const string ExchangeSaid = "refused because of";
    private const string FrameworkSaid = "framework said";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static TheoryData<ExchangeKind> Exchanges() => new()
    {
        ExchangeKind.Binance, ExchangeKind.Bitget, ExchangeKind.CryptoCom, ExchangeKind.Gate,
        ExchangeKind.Kraken, ExchangeKind.KuCoin, ExchangeKind.Okx
    };

    public static TheoryData<ExchangeKind> ExchangesWithATokenCall() => new() { ExchangeKind.Kraken, ExchangeKind.KuCoin };

    /// <summary>
    /// The exchanges whose stream can report an error in words or with a code of its own. Binance only names
    /// one of two fixed events and Kraken's balances channel has no error message at all.
    /// </summary>
    public static TheoryData<ExchangeKind> ExchangesThatReportErrorsOnTheStream() => new()
    {
        ExchangeKind.Bitget, ExchangeKind.CryptoCom, ExchangeKind.Gate, ExchangeKind.KuCoin, ExchangeKind.Okx
    };

    // ---- A connection that cannot be opened -----------------------------------------------------------

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_connection_that_cannot_be_opened_leaves_nothing_of_the_key_behind(ExchangeKind exchange)
    {
        var rig = For(exchange);
        foreach (var failure in FrameworkFailures)
        {
            var connector = new FakeConnector { WaitWhenEmpty = true };
            // The framework names the address it could not reach. KuCoin's address holds the token.
            connector.Fail(uri => failure($"{FrameworkSaid}: no connection to {uri} ({uri.AbsoluteUri}) {Everything(rig, [])}"));

            var (error, hints) = await FirstProblemAsync(rig.Create(connector, rig.Rest(new FakeHttp())));

            Assert.Equal(0, hints);
            AssertSafe(error, rig, []);
            Assert.DoesNotContain(FrameworkSaid, error);
            // The address KuCoin's client connects to is a signed one: it holds the token.
            if (exchange == ExchangeKind.KuCoin)
                Assert.Contains(Uri.EscapeDataString(Token), connector.Uris[0].AbsoluteUri);
        }
    }

    [Theory]
    [MemberData(nameof(ExchangesWithATokenCall))]
    public async Task A_token_call_that_fails_leaves_nothing_of_the_key_behind(ExchangeKind exchange)
    {
        var rig = For(exchange);
        foreach (var failure in FrameworkFailures)
        {
            var connector = new FakeConnector { WaitWhenEmpty = true };
            var http = new FakeHttp().On(request =>
                throw failure($"{FrameworkSaid}: no answer from {request.RequestUri} {Everything(rig, [])}"));

            var (error, hints) = await FirstProblemAsync(rig.Create(connector, http));

            Assert.Equal(0, hints);
            Assert.Empty(connector.Uris);
            AssertSafe(error, rig, []);
            Assert.DoesNotContain(FrameworkSaid, error);
        }
    }

    [Theory]
    [MemberData(nameof(ExchangesWithATokenCall))]
    public async Task A_token_call_that_is_refused_leaves_nothing_of_the_key_behind(ExchangeKind exchange)
    {
        // The first call of a client is refused: no token was handed out yet, so the account's key is all
        // there is to keep out. That an earlier connection's token stays out is the next test.
        var rig = For(exchange) with { Token = null };
        foreach (var probe in Probes(rig, []))
        {
            var connector = new FakeConnector { WaitWhenEmpty = true };
            var http = new FakeHttp().On(rig.TokenPath!, rig.TokenRefusal!(probe), HttpStatusCode.Unauthorized);

            var (error, hints) = await FirstProblemAsync(rig.Create(connector, http));

            Assert.Equal(0, hints);
            Assert.Empty(connector.Uris);
            AssertSafe(error, rig, []);
            Assert.Contains(ExchangeSaid, error);
        }
    }

    [Theory]
    [MemberData(nameof(ExchangesWithATokenCall))]
    public async Task The_token_of_an_earlier_connection_stays_out_of_a_later_problem(ExchangeKind exchange)
    {
        var rig = For(exchange);
        var connector = new FakeConnector { WaitWhenEmpty = true };
        // The first connection gets its token, signs in and is closed by the exchange.
        var channel = connector.Answer([.. rig.SignIn, _ => null]);
        // The next token call is refused, and the refusal repeats the token that was handed out before: it
        // may still be good, a token can outlive the connection it was fetched for.
        var said = $"{ExchangeSaid} {string.Join(" ", Forms(Token).SelectMany(form => new[] { form.ToUpperInvariant(), form }))}";
        var calls = 0;
        var http = rig.Rest(new FakeHttp().On(_ => Interlocked.Increment(ref calls) == 1 ? null : rig.TokenRefusal!(said)));
        var client = rig.Create(connector, http);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var hints = 0;

        var run = client.RunAsync(_ =>
        {
            Interlocked.Increment(ref hints);
            return ValueTask.CompletedTask;
        }, cts.Token);
        await UntilAsync(() => client.LastError?.Contains(ExchangeSaid, StringComparison.Ordinal) == true || run.IsCompleted);
        var error = client.LastError;
        Assert.False(run.IsCompleted);
        cts.Cancel();
        await run;

        // One connection worked with the token, and nothing but the token call followed it.
        Assert.Equal(1, hints);
        Assert.Single(connector.Uris);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.NotNull(error);
        Assert.Contains(ExchangeSaid, error);
        AssertSafe(error, rig, channel.Sent);
    }

    // ---- A sign-in that fails -------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_sign_in_that_is_refused_leaves_nothing_of_the_key_behind(ExchangeKind exchange)
    {
        var rig = For(exchange);
        var runs = 0;
        for (var step = 0; step < rig.SignIn.Length; step++)
        {
            foreach (var refusal in rig.Refusals)
            {
                // Not every way of saying no fits every step.
                if (refusal(step, "x") is null)
                    continue;
                for (var probe = 0; probe < ProbeCount(rig); probe++)
                {
                    var at = step;
                    var number = probe;
                    string? said = null;
                    var connector = new FakeConnector { WaitWhenEmpty = true };
                    var channel = connector.Answer(
                    [
                        .. rig.SignIn.Take(at),
                        sent => refusal(at, said = Probes(rig, sent)[number])
                    ]);

                    var (error, hints) = await FirstProblemAsync(rig.Create(connector, rig.Rest(new FakeHttp())));

                    Assert.Equal(0, hints);
                    Assert.NotNull(said);
                    AssertSafe(error, rig, channel.Sent);
                    AssertStillTheExchangesWords(error, exchange, said);
                    runs++;
                }
            }
        }
        Assert.True(runs >= ProbeCount(rig));
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_sign_in_that_breaks_off_leaves_nothing_of_the_key_behind(ExchangeKind exchange)
    {
        var rig = For(exchange);
        for (var step = 0; step < rig.SignIn.Length; step++)
        {
            var at = step;
            foreach (var failure in FrameworkFailures)
            {
                var connector = new FakeConnector { WaitWhenEmpty = true };
                var channel = connector.Answer(
                [
                    .. rig.SignIn.Take(at),
                    sent => throw failure($"{FrameworkSaid}: the connection broke {Everything(rig, sent)}")
                ]);

                var (error, hints) = await FirstProblemAsync(rig.Create(connector, rig.Rest(new FakeHttp())));

                Assert.Equal(0, hints);
                AssertSafe(error, rig, channel.Sent);
                Assert.DoesNotContain(FrameworkSaid, error);
            }

            // The exchange closes the connection instead of answering.
            var closing = new FakeConnector { WaitWhenEmpty = true };
            var closed = closing.Answer([.. rig.SignIn.Take(at), _ => null]);

            var (text, counted) = await FirstProblemAsync(rig.Create(closing, rig.Rest(new FakeHttp())));

            Assert.Equal(0, counted);
            AssertSafe(text, rig, closed.Sent);
            Assert.Contains("closed the connection", text);
        }
    }

    // ---- A connection that worked and then ends ---------------------------------------------------------

    [Theory]
    [MemberData(nameof(ExchangesThatReportErrorsOnTheStream))]
    public async Task An_error_on_the_open_stream_leaves_nothing_of_the_key_behind(ExchangeKind exchange)
    {
        var rig = For(exchange);
        Assert.NotEmpty(rig.StreamErrors);
        foreach (var streamError in rig.StreamErrors)
        {
            for (var probe = 0; probe < ProbeCount(rig); probe++)
            {
                var number = probe;
                string? said = null;
                var connector = new FakeConnector { WaitWhenEmpty = true };
                var channel = connector.Answer([.. rig.SignIn, sent => streamError(said = Probes(rig, sent)[number])]);

                var (error, hints) = await FirstProblemAsync(rig.Create(connector, rig.Rest(new FakeHttp())));

                // The connection had worked: the sign-in went through and was counted.
                Assert.Equal(1, hints);
                Assert.NotNull(said);
                AssertSafe(error, rig, channel.Sent);
                AssertStillTheExchangesWords(error, exchange, said);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_connection_that_the_exchange_ends_leaves_nothing_of_the_key_behind(ExchangeKind exchange)
    {
        var rig = For(exchange);
        foreach (var failure in FrameworkFailures)
        {
            var connector = new FakeConnector { WaitWhenEmpty = true };
            var channel = connector.Answer(
            [
                .. rig.SignIn,
                sent => throw failure($"{FrameworkSaid}: the remote party closed the connection {Everything(rig, sent)}")
            ]);

            var (error, hints) = await FirstProblemAsync(rig.Create(connector, rig.Rest(new FakeHttp())));

            Assert.Equal(1, hints);
            AssertSafe(error, rig, channel.Sent);
            Assert.DoesNotContain(FrameworkSaid, error);
        }

        // A plain close.
        var closing = new FakeConnector { WaitWhenEmpty = true };
        var closed = closing.Answer([.. rig.SignIn, _ => null]);

        var (text, counted) = await FirstProblemAsync(rig.Create(closing, rig.Rest(new FakeHttp())));

        Assert.Equal(1, counted);
        AssertSafe(text, rig, closed.Sent);
        Assert.Equal("The exchange closed the connection.", text);
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task What_the_caller_s_own_code_throws_is_not_passed_on_either(ExchangeKind exchange)
    {
        var rig = For(exchange);
        var connector = new FakeConnector { WaitWhenEmpty = true };
        var channel = connector.Answer(rig.SignIn);
        var client = rig.Create(connector, rig.Rest(new FakeHttp()));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        // The hint of a new connection is handed to code that fails with a text of its own.
        var run = client.RunAsync(_ => throw new InvalidOperationException($"{FrameworkSaid} {Everything(rig, channel.Sent)}"), cts.Token);
        await UntilAsync(() => client.LastError is not null || run.IsCompleted);
        var error = client.LastError;
        cts.Cancel();
        await run;

        Assert.NotNull(error);
        AssertSafe(error, rig, channel.Sent);
        Assert.Equal("Unexpected error (InvalidOperationException).", error);
    }

    // ---- The exchanges ----------------------------------------------------------------------------------

    /// <summary>One exchange's push client and how its exchange answers.</summary>
    /// <param name="Create">Builds the client of an account with <see cref="Key"/>, <see cref="Secret"/> and <see cref="Passphrase"/>.</param>
    /// <param name="Rest">Adds the answers of the REST calls that a connection needs.</param>
    /// <param name="SignIn">The answers that confirm the sign-in, one per message the client waits for.</param>
    /// <param name="Refusals">The ways the exchange says no to the step of the sign-in with that number; null where a way does not fit the step.</param>
    /// <param name="StreamErrors">The ways the exchange reports an error on a stream that was open.</param>
    /// <param name="Signs">True when the sign-in on the socket carries a signature.</param>
    /// <param name="Token">The token the exchange hands out for a connection, if it does.</param>
    /// <param name="TokenPath">The REST call that fetches the token.</param>
    /// <param name="TokenRefusal">How the exchange refuses that call.</param>
    private sealed record Rig(
        Func<IWebSocketConnector, FakeHttp, IDepositPushClient> Create,
        Func<FakeHttp, FakeHttp> Rest,
        Func<IReadOnlyList<string>, string?>[] SignIn,
        Func<int, string, string?>[] Refusals,
        Func<string, string>[] StreamErrors,
        bool Signs,
        string? Token = null,
        string? TokenPath = null,
        Func<string, string>? TokenRefusal = null);

    private static Rig For(ExchangeKind exchange) => exchange switch
    {
        ExchangeKind.Binance => new Rig(
            (connector, http) => new BinancePushClient(Context(exchange, connector, http)),
            http => http,
            [_ => """{"id":"subscribe","status":200,"result":{"subscriptionId":0}}"""],
            [(_, said) => Json(new { id = "subscribe", status = 400, error = new { code = said, msg = said } })],
            [],
            Signs: true),

        ExchangeKind.Bitget => new Rig(
            (connector, http) => new BitgetPushClient(Context(exchange, connector, http)),
            http => http,
            [
                _ => """{"event":"login","code":"0","msg":""}""",
                _ => """{"event":"subscribe","arg":{"instType":"SPOT","channel":"account","coin":"default"}}"""
            ],
            [
                (_, said) => Json(new { @event = "error", code = said, msg = said }),
                (step, said) => Json(new { @event = step == 0 ? "login" : "subscribe", code = said, msg = said })
            ],
            [said => Json(new { @event = "error", code = said, msg = said })],
            Signs: true),

        ExchangeKind.CryptoCom => new Rig(
            (connector, http) => new CryptoComPushClient(Context(exchange, connector, http)) { ConnectPause = TimeSpan.Zero },
            http => http,
            [
                _ => """{"id":1,"method":"public/auth","code":0}""",
                _ => """{"id":2,"method":"subscribe","code":0,"channel":"user.transactions"}"""
            ],
            [(step, said) => Json(new { id = step + 1, method = step == 0 ? "public/auth" : "subscribe", code = said, message = said })],
            [said => Json(new { id = -1, method = "subscribe", code = said, message = said })],
            Signs: true),

        ExchangeKind.Gate => new Rig(
            (connector, http) => new GatePushClient(Context(exchange, connector, http)),
            http => http,
            [_ => """{"time":1797076800,"time_ms":1797076800123,"channel":"spot.balances","event":"subscribe","error":null,"result":{"status":"success"}}"""],
            [
                (_, said) => Json(new { time = 1797076800, channel = "spot.balances", @event = "subscribe", error = new { code = said, message = said } }),
                (_, said) => Json(new { time = 1797076800, channel = "spot.balances", @event = "subscribe", result = new { status = said } })
            ],
            [said => Json(new { time = 1797076800, channel = "spot.balances", @event = "update", error = new { code = said, message = said } })],
            Signs: true),

        ExchangeKind.Kraken => new Rig(
            (connector, http) => new KrakenPushClient(Context(exchange, connector, http)),
            http => http.On("/0/private/GetWebSocketsToken", Json(new { error = Array.Empty<string>(), result = new { token = Token, expires = 900 } })),
            [_ => """{"method":"subscribe","req_id":1,"result":{"channel":"balances","snapshot":false},"success":true,"time_in":"2023-09-22T10:23:42.900000Z","time_out":"2023-09-22T10:23:42.900100Z"}"""],
            [(_, said) => Json(new { method = "subscribe", req_id = 1, success = false, error = said })],
            [],
            Signs: false,
            Token,
            "/0/private/GetWebSocketsToken",
            said => Json(new { error = new[] { $"EAPI:{said}" } })),

        ExchangeKind.KuCoin => new Rig(
            (connector, http) => new KuCoinPushClient(Context(exchange, connector, http)),
            http => http.On("/api/v1/bullet-private", Json(new
            {
                code = "200000",
                data = new
                {
                    token = Token,
                    instanceServers = new[] { new { endpoint = "wss://ws-api-spot.kucoin.com/", encrypt = true, protocol = "websocket", pingInterval = 18000, pingTimeout = 10000 } }
                }
            })),
            [
                _ => """{"id":"c1","type":"welcome"}""",
                sent => Json(new { id = JsonDocument.Parse(sent[^1]).RootElement.GetProperty("id").GetString(), type = "ack" })
            ],
            [(_, said) => Json(new { id = "c1", type = "error", code = said, data = said })],
            [said => Json(new { id = "c1", type = "error", code = said, data = said })],
            Signs: false,
            Token,
            "/api/v1/bullet-private",
            said => Json(new { code = "400005", msg = said })),

        ExchangeKind.Okx => new Rig(
            (connector, http) => new OkxPushClient(Context(exchange, connector, http)),
            http => http.On("/api/v5/account/config", """{"code":"0","msg":"","data":[{"ip":"","mainUid":"289320****60975104","perm":"read_only","type":"0","uid":"289320****60975104"}]}"""),
            [
                _ => """{"event":"login","code":"0","msg":"","connId":"a4d3ae55"}""",
                _ => """{"id":"deposits","event":"subscribe","arg":{"channel":"deposit-info"},"connId":"a4d3ae55"}"""
            ],
            [
                (_, said) => Json(new { @event = "error", code = said, msg = said, connId = "a4d3ae55" }),
                (step, said) => step == 0 ? Json(new { @event = "login", code = said, msg = said, connId = "a4d3ae55" }) : null
            ],
            [said => Json(new { @event = "error", code = said, msg = said, connId = "a4d3ae55" })],
            Signs: true),

        _ => throw new ArgumentOutOfRangeException(nameof(exchange))
    };

    private static PushClientContext Context(ExchangeKind exchange, IWebSocketConnector connector, FakeHttp http) =>
        new(new ExchangeConnectionOptions { Exchange = exchange, Credentials = new ExchangeCredentials(Key, Secret, Passphrase) },
            connector, http.Client(), TimeProvider.System);

    private static string Json(object value) => JsonSerializer.Serialize(value);

    // ---- What an exchange or the framework can say ------------------------------------------------------

    /// <summary>What the framework throws, each with the text it is given.</summary>
    private static readonly Func<string, Exception>[] FrameworkFailures =
    [
        text => new WebSocketException(WebSocketError.Faulted, text),
        text => new WebSocketException(text, new HttpRequestException(text)),
        text => new HttpRequestException(text),
        text => new IOException(text),
        text => new EndOfStreamException(text),
        text => new InvalidOperationException(text),
        text => new JsonException(text),
        text => new UriFormatException(text),
        text => new TimeoutException(text),
        text => new OperationCanceledException(text),
        text => new AggregateException(text, new IOException(text)),
        text => new Exception(text)
    ];

    /// <summary>
    /// Every secret of the account and of the connection: the key, the secret and the passphrase, the
    /// connection's token, and the signature in what the client sent.
    /// </summary>
    private static List<string> Secrets(Rig rig, IReadOnlyList<string> sent)
    {
        List<string> secrets = [Key, Secret, Passphrase];
        if (rig.Token is not null)
            secrets.Add(rig.Token);
        if (SignatureIn(sent) is { } signature)
            secrets.Add(signature);
        return secrets;
    }

    /// <summary>The ways a secret is written: as it is, inside an address, and inside JSON by a strict and by a relaxed writer.</summary>
    private static IEnumerable<string> Forms(string secret) =>
        new[]
        {
            secret,
            Uri.EscapeDataString(secret),
            JsonSerializer.Serialize(secret)[1..^1],
            JsonSerializer.Serialize(secret, Relaxed)[1..^1]
        }.Distinct(StringComparer.Ordinal);

    /// <summary>The whole request back, as OKX does it with "Illegal request", and every secret in every form.</summary>
    private static string Everything(Rig rig, IReadOnlyList<string> sent) =>
        string.Join(" ", sent.Concat(Secrets(rig, sent).SelectMany(Forms)));

    /// <summary>How many texts <see cref="Probes"/> makes for the exchange, whatever was sent.</summary>
    private static int ProbeCount(Rig rig) => 1 + 4 * (3 + (rig.Token is null ? 0 : 1) + 1);

    /// <summary>
    /// The texts an exchange is made to say, each short enough to be kept whole: the request back, then one
    /// text per secret and form. The last four are for the signature; an exchange that signs nothing on the
    /// socket says the key once more instead.
    /// </summary>
    private static List<string> Probes(Rig rig, IReadOnlyList<string> sent)
    {
        List<string> probes = [$"{ExchangeSaid} an illegal request: {string.Join(" ", sent)}"];
        List<string> secrets = [Key, Secret, Passphrase];
        if (rig.Token is not null)
            secrets.Add(rig.Token);
        secrets.Add(SignatureIn(sent) ?? Key);
        foreach (var secret in secrets)
        {
            string[] forms = [secret, Uri.EscapeDataString(secret), JsonSerializer.Serialize(secret)[1..^1], JsonSerializer.Serialize(secret, Relaxed)[1..^1]];
            probes.AddRange(forms.Select(form => $"{ExchangeSaid} {form.ToUpperInvariant()} and {form}"));
        }
        Assert.Equal(ProbeCount(rig), probes.Count);
        return probes;
    }

    private static string? SignatureIn(IReadOnlyList<string> sent)
    {
        foreach (var message in sent)
        {
            if (!message.StartsWith('{'))
                continue;
            using var doc = JsonDocument.Parse(message);
            if (Find(doc.RootElement) is { } found)
                return found;
        }
        return null;

        static string? Find(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        if (property.Name is "signature" or "sign" or "sig" or "SIGN" && property.Value.ValueKind == JsonValueKind.String)
                            return property.Value.GetString();
                        if (Find(property.Value) is { } inner)
                            return inner;
                    }
                    return null;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        if (Find(item) is { } inner)
                            return inner;
                    }
                    return null;
                default:
                    return null;
            }
        }
    }

    // ---- What is asserted -------------------------------------------------------------------------------

    /// <summary>The problem the client keeps: on one line, of a sane length, and without any secret in any form.</summary>
    private static void AssertSafe(string error, Rig rig, IReadOnlyList<string> sent)
    {
        Assert.False(string.IsNullOrWhiteSpace(error));
        if (rig.Signs && sent.Count > 0)
            Assert.NotNull(SignatureIn(sent));
        foreach (var secret in Secrets(rig, sent))
        {
            foreach (var form in Forms(secret))
                Assert.DoesNotContain(form, error, StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain(error, char.IsControl);
        Assert.InRange(error.Length, 1, 303);
    }

    /// <summary>What the exchange said is still there, only the secret is not.</summary>
    private static void AssertStillTheExchangesWords(string error, ExchangeKind exchange, string said)
    {
        // Kraken's client drops a text that repeats the token altogether.
        if (exchange == ExchangeKind.Kraken && said.Contains(Token, StringComparison.Ordinal))
            Assert.Contains("rejected", error);
        else
            Assert.Contains(ExchangeSaid, error);
    }

    /// <summary>Runs the client until it has a problem to report, and stops it. Nothing but the stop ends a client.</summary>
    private static async Task<(string Error, int Hints)> FirstProblemAsync(IDepositPushClient client)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var hints = 0;
        var run = client.RunAsync(_ =>
        {
            Interlocked.Increment(ref hints);
            return ValueTask.CompletedTask;
        }, cts.Token);
        await UntilAsync(() => client.LastError is not null || run.IsCompleted);
        var error = client.LastError;
        Assert.False(run.IsCompleted);
        cts.Cancel();
        // No exception leaves the client, whatever happened inside.
        await run;
        Assert.NotNull(error);
        return (error, hints);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "The client reported no problem.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }
}
