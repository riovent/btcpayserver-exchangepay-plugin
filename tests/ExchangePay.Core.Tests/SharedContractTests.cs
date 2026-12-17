using System.Net;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Binance;

namespace ExchangePay.Core.Tests;

/// <summary>The rules every adapter inherits: what an error says about the outcome, and how amounts are cut.</summary>
public class SharedContractTests
{
    private sealed class ProbeClient(HttpClient http, ExchangeCredentials? credentials = null) : ExchangeClientBase(BinanceExchange.Descriptor, http,
        new ExchangeConnectionOptions { Exchange = ExchangeKind.Binance, Credentials = credentials ?? new ExchangeCredentials("key", "secret") }, null)
    {
        public Task<JsonElement> Get(string path) => SendAsync(new HttpRequestMessage(HttpMethod.Get, MakeUri(path)), CancellationToken.None);
        public ExchangeApiException CannotTell() => UnknownOutcome("The history was cut off.");
        public static decimal Cut(decimal amount, SpotMarket market) => CutToStep(amount, market);
        public static decimal? PositiveOf(decimal? value) => Positive(value);
        public static decimal? SmallerOf(decimal? a, decimal? b) => Smaller(a, b);
        public static bool HeaderValue(string value) => IsHeaderValue(value);
        public static bool Transient(ExchangeApiException ex) => IsTransient(ex);
        public static bool UnreadableSuccess(ExchangeApiException ex) => IsUnreadableSuccess(ex);
        public static string? TextOrNull(string? text) => NullIfEmpty(text);
        public Task<T> Before<T>(Func<Task<T>> read, CancellationToken cancellationToken) => BeforeSendingAsync(read, cancellationToken);
        public T Listed<T>(Func<T> read, string what) => ReadListed(read, what);

        /// <summary>One read of a list that asks for this many pages of this size.</summary>
        public void ReadList(int pageSize, int pages)
        {
            var budget = Pages(pageSize);
            for (var page = 0; page < pages; page++)
                budget.Next();
        }

        public override Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        protected override (string? Code, string Message) ReadError(JsonElement root) =>
            (root.TryGetProperty("code", out var code) ? code.ToString() : null,
                root.TryGetProperty("msg", out var message) ? message.GetString() ?? "" : "");

        protected override (string? Code, string Message, HttpStatusCode? Status)? ReadBodyError(JsonElement root) =>
            root.TryGetProperty("error", out var error) ? (error.GetString(), "The body carries an error.", null) : null;

        protected override bool IsOutcomeUnknown(HttpStatusCode status, string? code) =>
            base.IsOutcomeUnknown(status, code) || code == "TIMEOUT";
    }

    private static async Task<ExchangeApiException> Fail(string body, HttpStatusCode status)
    {
        var http = new FakeHttp().On("/probe", body, status);
        var client = new ProbeClient(http.Client());
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.Get("/probe"));
        Assert.Single(http.Requests);
        return ex;
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task A_server_error_leaves_the_outcome_open(HttpStatusCode status)
    {
        var ex = await Fail("""{"code":-1001,"msg":"Internal error"}""", status);
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(status, ex.HttpStatus);
    }

    [Fact]
    public async Task A_server_error_without_a_readable_body_leaves_the_outcome_open()
    {
        var ex = await Fail("<html>Bad gateway</html>", HttpStatusCode.BadGateway);
        Assert.True(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_client_error_is_a_refusal(HttpStatusCode status)
    {
        var ex = await Fail("""{"code":-2010,"msg":"Refused"}""", status);
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal("-2010", ex.Code);
    }

    [Fact]
    public async Task A_client_error_without_a_readable_body_is_a_refusal()
    {
        var ex = await Fail("<html>Forbidden</html>", HttpStatusCode.Forbidden);
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ex.IsAuthenticationError);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("OK")]
    [InlineData("{\"cut\":")]
    public async Task A_success_code_with_an_unreadable_body_leaves_the_outcome_open(string body)
    {
        var ex = await Fail(body, HttpStatusCode.OK);
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
    }

    [Fact]
    public async Task An_error_code_in_a_successful_answer_is_a_refusal_unless_the_adapter_says_otherwise()
    {
        var refused = await Fail("""{"error":"NO_FUNDS"}""", HttpStatusCode.OK);
        Assert.False(refused.OutcomeUnknown);
        Assert.Equal("NO_FUNDS", refused.Code);

        var open = await Fail("""{"error":"TIMEOUT"}""", HttpStatusCode.OK);
        Assert.True(open.OutcomeUnknown);

        var openWithStatus = await Fail("""{"code":"TIMEOUT","msg":"Status unknown"}""", HttpStatusCode.BadRequest);
        Assert.True(openWithStatus.OutcomeUnknown);
    }

    [Theory]
    // In the error text of an error status, in a body that can't be read, and behind a success status.
    [InlineData("""{"code":-2015,"msg":"API-key key-4f1c9a77 with secret s3cr3t-0a1b2c and phrase open-sesame-77 is not allowed."}""", HttpStatusCode.Unauthorized)]
    [InlineData("Rejected: key-4f1c9a77 / s3cr3t-0a1b2c / open-sesame-77", HttpStatusCode.BadGateway)]
    [InlineData("""{"error":"X","note":"ignored"}""", HttpStatusCode.OK)]
    public async Task An_error_never_carries_the_key_the_secret_or_the_passphrase(string body, HttpStatusCode status)
    {
        var credentials = new ExchangeCredentials("key-4f1c9a77", "s3cr3t-0a1b2c", "open-sesame-77");
        var client = new ProbeClient(new FakeHttp().On("/probe", body, status).Client(), credentials);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.Get("/probe"));
        foreach (var part in new[] { credentials.ApiKey, credentials.ApiSecret, credentials.Passphrase! })
        {
            Assert.DoesNotContain(part, ex.Message);
            Assert.DoesNotContain(part, ex.ExchangeMessage);
            Assert.DoesNotContain(part, ex.ToString());
        }
    }

    [Fact]
    public void Redacting_takes_out_every_part_of_the_key_and_nothing_else()
    {
        var credentials = new ExchangeCredentials("key-4f1c9a77", "s3cr3t-0a1b2c", "open-sesame-77");
        Assert.Equal("a *** b *** c *** d ***", credentials.Redact("a key-4f1c9a77 b s3cr3t-0a1b2c c open-sesame-77 d key-4f1c9a77"));
        Assert.Equal("Invalid API-key, IP, or permissions for action.", credentials.Redact("Invalid API-key, IP, or permissions for action."));
        // Too short to be a key: left alone, or ordinary words would be cut out of the text.
        Assert.Equal("the key is abc", new ExchangeCredentials("abc", "the", null).Redact("the key is abc"));
        Assert.Equal("", credentials.Redact(""));
    }

    /// <summary>
    /// An exchange, or a gateway in front of it, repeats what was sent the way it stood in the request: in
    /// the address with its escapes, in a JSON body with JSON's, and in whatever letter case it likes.
    /// </summary>
    [Fact]
    public void Redacting_takes_a_part_of_the_key_out_the_way_an_address_and_json_write_it_and_in_any_letter_case()
    {
        var credentials = new ExchangeCredentials("key+123/ab&c=", "secret+456/de==", "pa\"ss+789/&x");

        Assert.Equal("GET /api?key=***&sign=1 was refused",
            credentials.Redact($"GET /api?key={Uri.EscapeDataString(credentials.ApiKey)}&sign=1 was refused"));
        Assert.Equal("GET /api?key=*** was refused",
            credentials.Redact($"GET /api?key={Uri.EscapeDataString(credentials.ApiKey).ToLowerInvariant()} was refused"));
        Assert.Equal("""Illegal request: {"apiKey":"***","passphrase":"***"}""",
            credentials.Redact("Illegal request: " + System.Text.Json.JsonSerializer.Serialize(new { apiKey = credentials.ApiKey, passphrase = credentials.Passphrase })));
        Assert.Equal("""Illegal request: {"passphrase":"***"}""",
            credentials.Redact("Illegal request: " + System.Text.Json.JsonSerializer.Serialize(new { passphrase = credentials.Passphrase },
                new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
        Assert.Equal("signed with ***", credentials.Redact("signed with SECRET+456/DE=="));
    }

    [Fact]
    public void Redacting_takes_out_what_else_is_secret_about_one_connection()
    {
        var credentials = new ExchangeCredentials("key-4f1c9a77", "s3cr3t-0a1b2c");

        Assert.Equal("token *** of key *** was refused, xy was not",
            credentials.Redact("token to+ken/abc== of key key-4f1c9a77 was refused, xy was not", ["to+ken/abc==", null, "", "xy"]));
        Assert.Equal("address wss://host/?token=***", credentials.Redact("address wss://host/?token=to%2Bken%2Fabc%3D%3D", ["to+ken/abc=="]));
    }

    [Fact]
    public void A_secret_inside_a_longer_one_does_not_leave_the_rest_of_the_longer_one_standing()
    {
        var credentials = new ExchangeCredentials("abcd", "xx-abcd-yy-long-secret", "abcd-yy");

        Assert.Equal("secret ***, passphrase ***, key ***", credentials.Redact("secret xx-abcd-yy-long-secret, passphrase abcd-yy, key abcd"));
    }

    [Fact]
    public void Only_a_refusal_from_the_exchange_proves_that_nothing_happened()
    {
        Assert.True(ExchangeApiException.IsRefusal(new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.BadRequest, "51008", "Insufficient balance")));
        Assert.False(ExchangeApiException.IsRefusal(new ExchangeApiException(ExchangeKind.Okx, null, null, "Unreadable", outcomeUnknown: true)));
        Assert.False(ExchangeApiException.IsRefusal(new HttpRequestException("Connection reset")));
        Assert.False(ExchangeApiException.IsRefusal(new TaskCanceledException()));
        Assert.False(ExchangeApiException.IsRefusal(new FormatException()));
        Assert.False(ExchangeApiException.IsRefusal(new InvalidOperationException()));
    }

    [Fact]
    public void A_lookup_that_cannot_tell_says_so()
    {
        var ex = new ProbeClient(new FakeHttp().Client()).CannotTell();
        Assert.True(ex.OutcomeUnknown);
        Assert.Null(ex.HttpStatus);
        Assert.Equal(ExchangeKind.Binance, ex.Exchange);
        Assert.Contains("cut off", ex.Message);
    }

    [Theory]
    [InlineData(25, 4000)]
    [InlineData(50, 2000)]
    [InlineData(100, 1000)]
    [InlineData(200, 500)]
    [InlineData(500, 200)]
    [InlineData(1000, 100)]
    // A size that does not divide the limit: the last page may go over it, no page is left out below it.
    [InlineData(3, 33334)]
    [InlineData(1, 100000)]
    [InlineData(100000, 1)]
    [InlineData(200000, 1)]
    public void One_read_of_a_list_takes_a_hundred_thousand_rows_whatever_the_size_of_a_page(int pageSize, int pages)
    {
        Assert.Equal(100_000, ExchangeClientBase.MaxRowsPerList);
        Assert.Equal(pages, ExchangeClientBase.MaxPagesOf(pageSize));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_page_without_a_row_is_no_page_size(int pageSize) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ExchangeClientBase.MaxPagesOf(pageSize));

    [Fact]
    public void The_page_after_the_last_one_allowed_is_not_asked_for_and_the_outcome_stays_open()
    {
        var client = new ProbeClient(new FakeHttp().Client());

        // Every page up to the limit may be asked for, and each read counts for itself.
        client.ReadList(100, 1000);
        client.ReadList(100, 1000);
        client.ReadList(25, 4000);

        var ex = Assert.Throws<ExchangeApiException>(() => client.ReadList(100, 1001));
        Assert.Equal("Binance: The list did not end within 1000 pages, so it could not be read to its end.", ex.Message);
        Assert.Equal(ExchangeKind.Binance, ex.Exchange);
        // A list that was cut short proves nothing about what is not on it.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Null(ex.HttpStatus);
        Assert.Null(ex.Code);
    }

    /// <summary>Answers every request with what it is given and counts the requests.</summary>
    private sealed class Answering(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(answer());
        }
    }

    /// <summary>A body that does not say how long it is, as one that is sent in pieces.</summary>
    private sealed class OfUnknownLength(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static byte[] BodyOf(int bytes)
    {
        const string start = "{\"rows\":\"", end = "\"}";
        return Encoding.ASCII.GetBytes(start + new string('x', bytes - start.Length - end.Length) + end);
    }

    private static HttpContent Body(int bytes, bool saysItsLength) =>
        saysItsLength ? new ByteArrayContent(BodyOf(bytes)) : new OfUnknownLength(BodyOf(bytes));

    [Theory]
    [InlineData(1025, true)]
    [InlineData(1025, false)]
    [InlineData(5000, true)]
    [InlineData(5000, false)]
    public async Task An_answer_above_what_the_HTTP_client_takes_is_not_read_and_leaves_the_outcome_open(int bytes, bool saysItsLength)
    {
        var handler = new Answering(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = Body(bytes, saysItsLength) });
        using var http = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 };

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => new ProbeClient(http).Get("/probe"));

        Assert.Equal("Binance: The answer is larger than this server takes from an exchange, so it was not read.", ex.Message);
        Assert.Equal(ExchangeKind.Binance, ex.Exchange);
        // The request went out and the exchange answered: only the answer is not known.
        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
        Assert.Null(ex.HttpStatus);
        Assert.Null(ex.Code);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_of_exactly_what_the_HTTP_client_takes_is_read(bool saysItsLength)
    {
        var handler = new Answering(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = Body(1024, saysItsLength) });
        using var http = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 };

        var root = await new ProbeClient(http).Get("/probe");

        Assert.Equal(1024 - 11, root.GetProperty("rows").GetString()!.Length);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task An_error_status_with_an_answer_above_the_limit_leaves_the_outcome_open_too()
    {
        // The body would have said what the refusal was. Without it, a refusal cannot be told from anything else.
        var handler = new Answering(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = Body(5000, true) });
        using var http = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 };

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => new ProbeClient(http).Get("/probe"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Null(ex.HttpStatus);
        Assert.EndsWith("so it was not read.", ex.Message);
    }

    public static TheoryData<HttpRequestException> OtherFailuresOfARequest() =>
    [
        new HttpRequestException("Connection reset"),
        new HttpRequestException(HttpRequestError.ConnectionError, "No route to host"),
        new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely."),
        new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established.")
    ];

    [Theory]
    [MemberData(nameof(OtherFailuresOfARequest))]
    public async Task Any_other_failure_of_the_request_stays_what_it_was(HttpRequestException failure)
    {
        var handler = new Answering(() => throw failure);
        using var http = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 };

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => new ProbeClient(http).Get("/probe"));

        Assert.Same(failure, thrown);
        Assert.Equal(1, handler.Requests);
    }

    private static SpotMarket Market(decimal? step = null, int? decimals = null) =>
        new() { Symbol = "BTCUSDT", Base = "BTC", Quote = "USDT", AmountStep = step, AmountDecimals = decimals };

    [Theory]
    [InlineData("1.23456", "0.001", "1.234")]
    [InlineData("1.999999", "0.00001", "1.99999")]
    [InlineData("0.3", "0.1", "0.3")]
    [InlineData("0.29999999", "0.1", "0.2")]
    [InlineData("0.0009", "0.001", "0")]
    [InlineData("25", "10", "20")]
    [InlineData("79228162514264337593543950335", "1", "79228162514264337593543950335")]
    public void Cuts_down_to_the_step(string amount, string step, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            Market(step: decimal.Parse(step, System.Globalization.CultureInfo.InvariantCulture))
                .CutToStep(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("1.999", 2, "1.99")]
    [InlineData("1.999", 0, "1")]
    [InlineData("0.123456789", 8, "0.12345678")]
    [InlineData("0.1234567890123456789012345678", 40, "0.1234567890123456789012345678")]
    [InlineData("12345678901234567890.123456789", 8, "12345678901234567890.12345678")]
    public void Cuts_down_to_the_decimals(string amount, int decimals, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            Market(decimals: decimals).CutToStep(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Cutting_never_rounds_up_and_never_goes_below_zero()
    {
        Assert.Equal(0m, Market(step: 0.01m).CutToStep(0m));
        Assert.Equal(0m, Market(step: 0.01m).CutToStep(-5m));
        Assert.Equal(0m, Market(decimals: 2).CutToStep(-0.001m));
        Assert.Equal(1.23456789m, Market().CutToStep(1.23456789m));
        // The step wins when both are published.
        Assert.Equal(1.2m, Market(step: 0.1m, decimals: 4).CutToStep(1.2999m));
        // A step of zero is no step.
        Assert.Equal(1.29m, Market(step: 0m, decimals: 2).CutToStep(1.2999m));
        // The helper the adapters call is the same rule.
        Assert.Equal(1.234m, ProbeClient.Cut(1.2345m, Market(step: 0.001m)));
        foreach (var amount in new[] { 0.00000001m, 0.5m, 1.23456789m, 99999.99999999m })
        {
            Assert.True(Market(step: 0.0003m).CutToStep(amount) <= amount);
            Assert.True(Market(decimals: 3).CutToStep(amount) <= amount);
        }
    }

    [Fact]
    public void The_lookup_window_is_one_day()
    {
        Assert.Equal(TimeSpan.FromDays(1), ExchangeLookup.ClientIdWindow);
    }

    // ---- The small readings every adapter shares ------------------------------------------------------

    [Theory]
    [InlineData(null, null)]
    [InlineData("0", null)]
    [InlineData("0.000", null)]
    [InlineData("-1", null)]
    [InlineData("-0.00000001", null)]
    [InlineData("0.00000001", "0.00000001")]
    [InlineData("5", "5")]
    public void A_limit_or_a_step_of_zero_or_less_says_nothing(string? given, string? kept) =>
        Assert.Equal(Number(kept), ProbeClient.PositiveOf(Number(given)));

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("3", null, "3")]
    [InlineData(null, "4", "4")]
    [InlineData("3", "4", "3")]
    [InlineData("4", "3", "3")]
    [InlineData("3", "3", "3")]
    [InlineData("0", "3", "0")]
    public void The_stricter_of_two_upper_limits_holds_and_a_missing_one_does_not_count(string? a, string? b, string? stricter) =>
        Assert.Equal(Number(stricter), ProbeClient.SmallerOf(Number(a), Number(b)));

    private static decimal? Number(string? text) =>
        text is null ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("abc", true)]
    [InlineData("A1b2-C3_d4.e5=", true)]
    [InlineData("!~{}|", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("a b", false)]
    [InlineData(" key", false)]
    [InlineData("key ", false)]
    [InlineData("a\tb", false)]
    [InlineData("key\n", false)]
    [InlineData("key\r\nX-Injected: 1", false)]
    [InlineData("key\0", false)]
    [InlineData("k\u007f", false)]
    [InlineData("k\u00e9y", false)]
    [InlineData("\u043a\u043b\u044e\u0447", false)]
    [InlineData("key\u200b", false)]
    public void A_key_that_goes_into_a_header_is_printable_ascii_without_spaces(string value, bool fits) =>
        Assert.Equal(fits, ProbeClient.HeaderValue(value));

    [Theory]
    [InlineData(429, true)]
    [InlineData(418, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    [InlineData(599, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(200, false)]
    [InlineData(null, false)]
    public void A_rate_limit_and_a_server_fault_pass_and_a_refusal_does_not(int? status, bool passes) =>
        Assert.Equal(passes, ProbeClient.Transient(new ExchangeApiException(ExchangeKind.Binance, (HttpStatusCode?)status, "1", "No.")));

    [Theory]
    [InlineData(200, null, true)]
    [InlineData(201, null, true)]
    [InlineData(204, null, true)]
    [InlineData(299, null, true)]
    [InlineData(200, "40001", false)]
    [InlineData(199, null, false)]
    [InlineData(300, null, false)]
    [InlineData(400, null, false)]
    [InlineData(500, null, false)]
    [InlineData(null, null, false)]
    public void Only_a_success_status_without_a_readable_body_leaves_open_what_the_exchange_did(int? status, string? code, bool unreadable) =>
        Assert.Equal(unreadable, ProbeClient.UnreadableSuccess(new ExchangeApiException(ExchangeKind.Binance, (HttpStatusCode?)status, code, "Unreadable.")));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("\t\r\n", null)]
    [InlineData("a", "a")]
    [InlineData(" a ", " a ")]
    [InlineData("0", "0")]
    public void A_text_that_is_missing_empty_or_only_white_space_is_no_text(string? given, string? kept)
    {
        Assert.Equal(kept, ProbeClient.TextOrNull(given));
        // The readers of pushed messages are no clients, and read a text the same way.
        Assert.Equal(kept, ExchangePay.Core.Internal.Strings.NullIfEmpty(given));
    }

    // ---- A read that goes before a request that moves money ----

    private static ProbeClient Probe() => new(new FakeHttp().Client());

    [Fact]
    public async Task A_read_before_a_request_gives_what_it_read()
    {
        Assert.Equal(7, await Probe().Before(() => Task.FromResult(7), CancellationToken.None));
        Assert.Null(await Probe().Before(() => Task.FromResult<string?>(null), CancellationToken.None));
    }

    [Theory]
    // A refusal stays a refusal.
    [InlineData(400, "-1100", false)]
    [InlineData(429, "-1003", false)]
    // What would leave a request open leaves nothing open here: the request was never sent.
    [InlineData(500, null, true)]
    [InlineData(503, "TIMEOUT", true)]
    [InlineData(200, null, true)]
    [InlineData(null, null, true)]
    public async Task A_read_before_a_request_that_the_exchange_fails_means_nothing_was_sent(int? status, string? code, bool open)
    {
        var failed = new ExchangeApiException(ExchangeKind.Binance, (HttpStatusCode?)status, code, "The list is closed.", outcomeUnknown: open);

        var told = await Assert.ThrowsAsync<ExchangeApiException>(() => Probe().Before<int>(() => throw failed, CancellationToken.None));

        Assert.False(told.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(told));
        Assert.Equal("Nothing was sent, a read before the request failed: The list is closed.", told.ExchangeMessage);
        // Whose answer it was, and what it carried, stays with it.
        Assert.Equal((failed.Exchange, failed.HttpStatus, failed.Code, failed.IsRateLimited), (told.Exchange, told.HttpStatus, told.Code, told.IsRateLimited));
    }

    public static TheoryData<Exception, string> TransportFaults => new()
    {
        { new HttpRequestException("Connection refused (203.0.113.7:443)"), "HttpRequestException" },
        { new IOException("The response ended prematurely."), "IOException" },
        // A timeout: nobody cancelled, the request ran out of time.
        { new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing."), "TaskCanceledException" },
        { new OperationCanceledException(), "OperationCanceledException" },
        { new JsonException("'<' is an invalid start of a value."), "JsonException" },
        { new FormatException("The input string 'x' was not in a correct format."), "FormatException" },
        { new InvalidOperationException("The requested operation requires an element of type 'Object'."), "InvalidOperationException" }
    };

    [Theory]
    [MemberData(nameof(TransportFaults))]
    public async Task A_read_before_a_request_that_fails_any_other_way_means_nothing_was_sent_too(Exception fault, string kind)
    {
        var told = await Assert.ThrowsAsync<ExchangeApiException>(() => Probe().Before<int>(() => throw fault, CancellationToken.None));

        Assert.False(told.OutcomeUnknown);
        Assert.Equal((ExchangeKind.Binance, (HttpStatusCode?)null, (string?)null), (told.Exchange, told.HttpStatus, told.Code));
        // The kind of the fault and nothing of its text: that is not written for a merchant, and may name a host.
        Assert.Equal($"Nothing was sent, a read before the request failed ({kind}).", told.ExchangeMessage);
        Assert.DoesNotContain(fault.Message, told.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_caller_who_stops_waiting_for_a_read_before_a_request_gets_the_cancellation_back()
    {
        using var stop = new CancellationTokenSource();
        var read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = Probe().Before(() => read.Task.WaitAsync(stop.Token), stop.Token);
        Assert.False(asked.IsCompleted);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        // The same cancellation, once the caller has stopped, however it is thrown.
        await Assert.ThrowsAsync<OperationCanceledException>(() => Probe().Before<int>(() => throw new OperationCanceledException(), stop.Token));
        await Assert.ThrowsAsync<TaskCanceledException>(() => Probe().Before<int>(() => throw new TaskCanceledException(), stop.Token));
        // An exchange's own answer is still told as the exchange's.
        var told = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Probe().Before<int>(() => throw new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.BadRequest, "1", "No."), stop.Token));
        Assert.Equal("Nothing was sent, a read before the request failed: No.", told.ExchangeMessage);
    }

    // ---- The entry a lookup found ----

    [Fact]
    public void A_listed_entry_that_can_be_read_is_given_as_it_was_read()
    {
        Assert.Equal(12.5m, Probe().Listed(() => 12.5m, "withdrawal"));
        Assert.Null(Probe().Listed<string?>(() => null, "order"));
    }

    public static TheoryData<Exception> UnreadableEntries => [new FormatException("Not a number: 'abc'."), new OverflowException("Value was either too large or too small for a Decimal.")];

    [Theory]
    [MemberData(nameof(UnreadableEntries))]
    public void A_listed_entry_that_cannot_be_read_does_not_tell_where_the_request_stands(Exception unreadable)
    {
        foreach (var what in new[] { "withdrawal", "order", "transfer" })
        {
            var told = Assert.Throws<ExchangeApiException>(() => Probe().Listed<int>(() => throw unreadable, what));
            // Listed, so neither missing nor refused: nobody may send it again on this answer.
            Assert.True(told.OutcomeUnknown);
            Assert.False(ExchangeApiException.IsRefusal(told));
            Assert.Equal($"The {what} is listed, but its entry could not be read.", told.ExchangeMessage);
            Assert.Equal((ExchangeKind.Binance, (HttpStatusCode?)null, (string?)null), (told.Exchange, told.HttpStatus, told.Code));
        }
    }

    [Fact]
    public void Any_other_fault_while_reading_a_listed_entry_is_not_made_into_an_answer()
    {
        // A fault of the reading code is not "the entry is unreadable": it goes on as what it is.
        Assert.Throws<InvalidOperationException>(() => Probe().Listed<int>(() => throw new InvalidOperationException("No such field."), "order"));
        Assert.Throws<KeyNotFoundException>(() => Probe().Listed<int>(() => throw new KeyNotFoundException(), "order"));
        var own = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.BadRequest, "1", "No.");
        Assert.Same(own, Assert.Throws<ExchangeApiException>(() => Probe().Listed<int>(() => throw own, "order")));
    }
}
