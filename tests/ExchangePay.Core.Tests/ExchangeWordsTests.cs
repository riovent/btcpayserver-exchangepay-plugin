using System.Net;
using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Exchanges;

namespace ExchangePay.Core.Tests;

/// <summary>
/// What an exchange says about a request it did not carry out reaches the caller as the exchange said it:
/// its code, its words, whole, and the status of its answer. Nothing is put in their place and no part of
/// them is left out.
/// </summary>
public class ExchangeWordsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    // ---- Joining what an answer spreads over several fields ---------------------------------------------

    [Fact]
    public void Several_things_said_about_one_failure_are_listed_once_each_in_their_order()
    {
        Assert.Equal("Invalid arguments:asset; Unknown asset", ExchangeWords.List(["Invalid arguments:asset", "Unknown asset"]));
        Assert.Equal("Unknown asset", ExchangeWords.List([null, "", "  ", " Unknown asset ", "unknown ASSET"]));
        // What an earlier part already says is not said again.
        Assert.Equal("Invalid arguments:asset", ExchangeWords.List(["Invalid arguments:asset", "Invalid arguments"]));
        Assert.Null(ExchangeWords.List([null, "", "   "]));
        Assert.Null(ExchangeWords.List([]));
    }

    [Fact]
    public void A_message_carries_what_the_exchange_added_in_other_fields()
    {
        Assert.Equal("Invalid key provided (The key was deleted)", ExchangeWords.WithDetail("Invalid key provided", "The key was deleted"));
        Assert.Equal("BAD_REQUEST (Invalid amount; detail code 213)", ExchangeWords.WithDetail("BAD_REQUEST", "Invalid amount", "detail code 213"));
        // A detail that only repeats the message is not said twice.
        Assert.Equal("Missing required scopes", ExchangeWords.WithDetail("Missing required scopes", "Missing required scopes"));
        Assert.Equal("Missing required scopes.", ExchangeWords.WithDetail(" Missing required scopes. ", "missing required SCOPES", null, " "));
        // Without a message the details are what was said.
        Assert.Equal("Signature mismatch", ExchangeWords.WithDetail(null, "Signature mismatch"));
        Assert.Equal("Signature mismatch; Check the clock", ExchangeWords.WithDetail("  ", "Signature mismatch", "Check the clock"));
        Assert.Null(ExchangeWords.WithDetail(null));
        Assert.Null(ExchangeWords.WithDetail("", null, " "));
    }

    // ---- An answer that is not JSON --------------------------------------------------------------------

    [Fact]
    public void A_page_is_read_as_its_words_without_markup_scripts_and_styles()
    {
        const string page = """
            <!DOCTYPE html>
            <html><head><title>403 Forbidden</title>
            <style>body { color: #c00; } h1 > span { display: none }</style>
            <script>var blocked = "<b>never shown</b>"; if (1 < 2) { track(); }</script>
            <!-- request id: <hidden> -->
            </head>
            <body><h1>Access denied</h1>
            <p>The request was blocked &amp; logged.<br/>Country&nbsp;not&nbsp;served: &quot;XX&quot;</p></body></html>
            """;

        var words = ExchangeWords.Readable(page);

        Assert.Equal("403 Forbidden Access denied The request was blocked & logged. Country not served: \"XX\"",
            words.Replace((char)0xA0, ' '));
        Assert.DoesNotContain("<", words);
        Assert.DoesNotContain("never shown", words);
        Assert.DoesNotContain("color", words);
        Assert.DoesNotContain("hidden", words);
    }

    [Theory]
    [InlineData("upstream connect error or disconnect/reset before headers", "upstream connect error or disconnect/reset before headers")]
    [InlineData("  error code: 1015\r\n", "error code: 1015")]
    [InlineData("line one\n\n\tline two", "line one line two")]
    // Text that is no page keeps its signs: nothing in it is taken for markup.
    [InlineData("amount must be < 5 and > 2", "amount must be < 5 and > 2")]
    [InlineData("", "")]
    [InlineData("   \r\n ", "")]
    [InlineData(null, "")]
    public void Text_that_is_no_page_is_kept_as_it_came_on_one_line(string? body, string expected) =>
        Assert.Equal(expected, ExchangeWords.Readable(body));

    [Theory]
    // A tag, a comment, a script or a style that never ends: what stands before it is all there is.
    [InlineData("<html><body>Blocked <b", "Blocked")]
    [InlineData("<p>Blocked</p><script>while(true){}", "Blocked")]
    [InlineData("<p>Blocked</p><!-- never closed", "Blocked")]
    [InlineData("<p>Blocked</p><STYLE>p{}", "Blocked")]
    [InlineData("<>", "")]
    public void A_broken_page_gives_what_can_be_read_and_never_fails(string body, string expected) =>
        Assert.Equal(expected, ExchangeWords.Readable(body));

    [Fact]
    public void A_long_answer_is_cut_and_a_huge_one_is_read_in_no_time()
    {
        var longText = new string('x', 5000);
        Assert.Equal(ExchangeWords.MaxLength, ExchangeWords.Readable(longText).Length);

        // Two megabytes of tags that open and never close, the worst a page can do to a reader.
        var hostile = "<html>" + string.Concat(Enumerable.Repeat("<a <b <c ", 250_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var words = ExchangeWords.Readable(hostile);
        watch.Stop();

        Assert.True(words.Length <= ExchangeWords.MaxLength);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Reading took {watch.Elapsed}.");
    }

    [Fact]
    public void A_byte_order_mark_and_control_characters_do_not_reach_the_text()
    {
        var page = (char)0xFEFF + "<html><body>Blocked" + (char)0 + (char)7 + " here</body></html>";

        Assert.Equal("Blocked here", ExchangeWords.Readable(page));
    }

    // ---- Every exchange, with an answer in its own shape -------------------------------------------------

    /// <summary>An error answer as the exchange's documentation shows it, and what has to arrive of it.</summary>
    public static TheoryData<ExchangeKind, int, string, string?, string> Answers => new()
    {
        { ExchangeKind.Binance, 400, """{"code":-1121,"msg":"Invalid symbol."}""", "-1121", "Invalid symbol." },
        { ExchangeKind.Binance, 401, """{"code":-2015,"msg":"Invalid API-key, IP, or permissions for action."}""", "-2015", "Invalid API-key, IP, or permissions for action." },
        { ExchangeKind.Okx, 401, """{"msg":"Invalid OK-ACCESS-KEY","code":"50111"}""", "50111", "Invalid OK-ACCESS-KEY" },
        { ExchangeKind.Okx, 200, """{"code":"50011","msg":"Too Many Requests","data":[]}""", "50011", "Too Many Requests" },
        { ExchangeKind.Okx, 200, """{"code":"1","msg":"Operation failed","data":[{"sCode":"58350","sMsg":"Insufficient balance"}]}""", "58350", "Insufficient balance" },
        { ExchangeKind.Bybit, 200, """{"retCode":10003,"retMsg":"API key is invalid.","result":{},"retExtInfo":{},"time":1797411600000}""", "10003", "API key is invalid." },
        { ExchangeKind.Bybit, 403, """{"retCode":10024,"retMsg":"Compliance rules triggered","result":{},"retExtInfo":{},"time":1797411600000}""", "10024", "Compliance rules triggered" },
        { ExchangeKind.Gate, 400, """{"label":"INVALID_PARAM_VALUE","message":"Invalid request parameter `currency` value"}""", "INVALID_PARAM_VALUE", "Invalid request parameter `currency` value" },
        { ExchangeKind.Gate, 401, """{"label":"INVALID_SIGNATURE","detail":"Signature mismatch"}""", "INVALID_SIGNATURE", "Signature mismatch" },
        { ExchangeKind.Gate, 403, """{"label":"FORBIDDEN","message":"Request forbidden","detail":"The key has no permission for wallet"}""", "FORBIDDEN", "Request forbidden (The key has no permission for wallet)" },
        { ExchangeKind.KuCoin, 401, """{"code":"400003","msg":"KC-API-KEY not exists"}""", "400003", "KC-API-KEY not exists" },
        { ExchangeKind.KuCoin, 200, """{"code":"400100","msg":"Invalid Parameter."}""", "400100", "Invalid Parameter." },
        { ExchangeKind.Kraken, 200, """{"error":["EAPI:Invalid key"]}""", "EAPI:Invalid key", "Invalid key" },
        { ExchangeKind.Kraken, 200, """{"error":["EGeneral:Invalid arguments:asset","EQuery:Unknown asset"]}""", "EGeneral:Invalid arguments:asset", "Invalid arguments:asset; Unknown asset" },
        { ExchangeKind.Kraken, 200, """{"error":["WDeposit:Limits exceeded","EFunding:Unknown asset"]}""", "EFunding:Unknown asset", "Unknown asset" },
        { ExchangeKind.Coinbase, 401, """{"errors":[{"id":"authentication_error","message":"invalid api key"}]}""", "authentication_error", "invalid api key" },
        { ExchangeKind.Coinbase, 400, """{"errors":[{"id":"validation_error","message":"Please enter a valid amount","field":"amount"},{"id":"validation_error","message":"Currency is required"}]}""", "validation_error", "Please enter a valid amount; Currency is required" },
        { ExchangeKind.Coinbase, 403, """{"error":"PERMISSION_DENIED","error_details":"Missing required scopes","message":"Missing required scopes"}""", "PERMISSION_DENIED", "Missing required scopes" },
        { ExchangeKind.Coinbase, 400, """{"error":"INVALID_ARGUMENT","error_details":"account id is not a uuid","message":"Invalid argument"}""", "INVALID_ARGUMENT", "Invalid argument (account id is not a uuid)" },
        { ExchangeKind.CryptoCom, 400, """{"id":1,"method":"private/user-balance","code":10004,"message":"BAD_REQUEST"}""", "10004", "BAD_REQUEST" },
        { ExchangeKind.CryptoCom, 400, """{"id":1,"method":"private/user-balance","code":10004,"message":"BAD_REQUEST","detail_code":"213","detail_message":"Invalid amount"}""", "10004", "BAD_REQUEST (Invalid amount; detail code 213)" },
        { ExchangeKind.CryptoCom, 200, """{"id":1,"method":"private/user-balance","code":40101,"message":"UNAUTHORIZED"}""", "40101", "UNAUTHORIZED" },
        { ExchangeKind.WhiteBit, 422, """{"code":0,"message":"Validation failed","errors":{"ticker":["The selected ticker is invalid."],"amount":["The amount must be a number.","The amount must be at least 1."]}}""", "0", "Validation failed (ticker: The selected ticker is invalid.; amount: The amount must be a number.; The amount must be at least 1.)" },
        { ExchangeKind.WhiteBit, 401, """{"code":30,"message":"This action is unauthorized."}""", "30", "This action is unauthorized." },
        { ExchangeKind.Bitstamp, 403, """{"status":"error","reason":"Invalid signature","code":"API0005"}""", "API0005", "Invalid signature" },
        { ExchangeKind.Bitstamp, 400, """{"status":"error","reason":{"amount":["Enter a number."],"__all__":["Minimum withdrawal amount is 20 USDC."]},"code":"API0020"}""", "API0020", "amount: Enter a number.; Minimum withdrawal amount is 20 USDC." },
        { ExchangeKind.Bitget, 400, """{"code":"40037","msg":"Apikey does not exist","requestTime":1797411600000,"data":null}""", "40037", "Apikey does not exist" },
        { ExchangeKind.Bitget, 200, """{"code":"40014","msg":"Incorrect permissions","requestTime":1797411600000,"data":null}""", "40014", "Incorrect permissions" },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task What_the_exchange_answered_arrives_as_its_code_and_its_words(ExchangeKind exchange, int status, string body, string? code, string words)
    {
        var ex = await FailAsync(exchange, body, (HttpStatusCode)status);

        Assert.Equal(exchange, ex.Exchange);
        Assert.Equal(code, ex.Code);
        Assert.Equal(words, ex.ExchangeMessage);
        Assert.Equal((HttpStatusCode)status, ex.AnsweredWith);

        // The text a person reads: the exchange by its name, its words, its code, and the status of its
        // answer where that is not a success. A status this library read from the code is never shown.
        var shown = $"{ExchangeRegistry.Get(exchange).DisplayName}: {words} (code {code})" + (status is >= 200 and < 300 ? "" : $" [HTTP {status}]");
        Assert.Equal(shown, ex.Message);
    }

    public static TheoryData<ExchangeKind> Exchanges => [.. Enum.GetValues<ExchangeKind>()];

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_page_instead_of_an_answer_arrives_as_the_words_of_the_page(ExchangeKind exchange)
    {
        const string page = "<html><head><title>403 Forbidden</title></head><body><center><h1>403 Forbidden</h1></center><hr><center>This region is not served &amp; the request was blocked.</center></body></html>";

        var ex = await FailAsync(exchange, page, HttpStatusCode.Forbidden, "text/html");

        Assert.Null(ex.Code);
        Assert.Equal("403 Forbidden 403 Forbidden This region is not served & the request was blocked.", ex.ExchangeMessage);
        Assert.Equal(HttpStatusCode.Forbidden, ex.HttpStatus);
        Assert.Equal($"{ExchangeRegistry.Get(exchange).DisplayName}: {ex.ExchangeMessage} [HTTP 403]", ex.Message);
        // A plain no.
        Assert.False(ex.OutcomeUnknown);
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task An_answer_without_a_word_says_so_with_the_status_line_of_the_answer(ExchangeKind exchange)
    {
        var ex = await FailAsync(exchange, "", HttpStatusCode.BadGateway);

        Assert.Null(ex.Code);
        // The status line of the answer is all the exchange's side said.
        Assert.Equal("Bad Gateway", ex.ExchangeMessage);
        Assert.Equal($"{ExchangeRegistry.Get(exchange).DisplayName}: Bad Gateway [HTTP 502]", ex.Message);
        // A fault on the way says nothing about what became of the request.
        Assert.True(ex.OutcomeUnknown);
    }

    /// <summary>An error with a code and no words, in each exchange's shape.</summary>
    public static TheoryData<ExchangeKind, string, string> Wordless => new()
    {
        { ExchangeKind.Binance, """{"code":-1000}""", "-1000" },
        { ExchangeKind.Okx, """{"code":"58305","msg":""}""", "58305" },
        { ExchangeKind.Bybit, """{"retCode":10016,"retMsg":""}""", "10016" },
        { ExchangeKind.Gate, """{"label":"SERVER_ERROR"}""", "SERVER_ERROR" },
        { ExchangeKind.KuCoin, """{"code":"400000","msg":""}""", "400000" },
        { ExchangeKind.Coinbase, """{"error":"UNKNOWN"}""", "UNKNOWN" },
        { ExchangeKind.CryptoCom, """{"id":1,"method":"private/user-balance","code":10001}""", "10001" },
        { ExchangeKind.WhiteBit, """{"code":10,"message":""}""", "10" },
        { ExchangeKind.Bitstamp, """{"status":"error","code":"API0001"}""", "API0001" },
        { ExchangeKind.Bitget, """{"code":"40001","msg":""}""", "40001" },
    };

    [Theory]
    [MemberData(nameof(Wordless))]
    public async Task A_code_without_words_is_passed_on_and_nobody_s_words_are_put_in_their_place(ExchangeKind exchange, string body, string code)
    {
        var ex = await FailAsync(exchange, body, HttpStatusCode.BadRequest);

        Assert.Equal(code, ex.Code);
        Assert.Equal(ExchangeWords.NoMessage, ex.ExchangeMessage);
        Assert.Equal($"{ExchangeRegistry.Get(exchange).DisplayName}: {ExchangeWords.NoMessage} (code {code}) [HTTP 400]", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task No_part_of_the_key_arrives_with_the_exchange_s_words(ExchangeKind exchange)
    {
        var credentials = CredentialsOf(exchange);
        var echo = $"Key {credentials.ApiKey} is not allowed";
        // A page is the one shape every adapter reads alike.
        var ex = await FailAsync(exchange, $"<html><body>{echo}</body></html>", HttpStatusCode.Forbidden, "text/html");

        Assert.DoesNotContain(credentials.ApiKey, ex.Message);
        Assert.Equal("Key *** is not allowed", ex.ExchangeMessage);
    }

    // ---- The text of the error itself --------------------------------------------------------------------

    [Theory]
    [InlineData(ExchangeKind.Okx, "OKX")]
    [InlineData(ExchangeKind.WhiteBit, "WhiteBIT")]
    [InlineData(ExchangeKind.CryptoCom, "Crypto.com Exchange")]
    [InlineData(ExchangeKind.KuCoin, "KuCoin")]
    public void An_error_names_the_exchange_as_people_know_it(ExchangeKind exchange, string name) =>
        Assert.Equal($"{name}: No. (code 7) [HTTP 400]", new ExchangeApiException(exchange, HttpStatusCode.BadRequest, "7", "No.").Message);

    [Fact]
    public void Every_exchange_has_a_name_for_its_errors()
    {
        foreach (var exchange in Enum.GetValues<ExchangeKind>())
            Assert.StartsWith(ExchangeRegistry.Get(exchange).DisplayName + ": ", new ExchangeApiException(exchange, null, null, "No.").Message);
    }

    [Fact]
    public void The_status_shown_is_the_one_the_exchange_answered_with()
    {
        // The exchange answered 200 and put the error in the body; the adapter read "the key was refused" from the code.
        var read = new ExchangeApiException(ExchangeKind.Kraken, HttpStatusCode.Unauthorized, "EAPI:Invalid key", "Invalid key", outcomeUnknown: false, answeredWith: HttpStatusCode.OK);

        Assert.True(read.IsAuthenticationError);
        Assert.Equal(HttpStatusCode.Unauthorized, read.HttpStatus);
        Assert.Equal(HttpStatusCode.OK, read.AnsweredWith);
        Assert.Equal("Kraken: Invalid key (code EAPI:Invalid key)", read.Message);

        // An answer with an error status shows it, also where the adapter reads another meaning from the code.
        var both = new ExchangeApiException(ExchangeKind.Bybit, HttpStatusCode.TooManyRequests, "10006", "Too many visits.", outcomeUnknown: false, answeredWith: HttpStatusCode.Forbidden);
        Assert.True(both.IsRateLimited);
        Assert.Equal("Bybit: Too many visits. (code 10006) [HTTP 403]", both.Message);

        // No answer at all: no status.
        Assert.Equal("Gate: Nothing came back.", new ExchangeApiException(ExchangeKind.Gate, null, null, "Nothing came back.").Message);
        // Without a status of its own the answer's status is the one given.
        Assert.Equal(HttpStatusCode.BadRequest, new ExchangeApiException(ExchangeKind.Gate, HttpStatusCode.BadRequest, null, "No.").AnsweredWith);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_error_given_other_words_keeps_everything_else(bool outcomeUnknown)
    {
        var first = new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.Unauthorized, "50111", "Invalid OK-ACCESS-KEY", outcomeUnknown, HttpStatusCode.OK);

        var second = first.WithMessage("Nothing was sent: Invalid OK-ACCESS-KEY");

        Assert.Equal("Nothing was sent: Invalid OK-ACCESS-KEY", second.ExchangeMessage);
        Assert.Equal(first.Exchange, second.Exchange);
        Assert.Equal(first.Code, second.Code);
        Assert.Equal(first.HttpStatus, second.HttpStatus);
        Assert.Equal(first.AnsweredWith, second.AnsweredWith);
        Assert.Equal(outcomeUnknown, second.OutcomeUnknown);
        Assert.Equal("OKX: Nothing was sent: Invalid OK-ACCESS-KEY (code 50111)", second.Message);
        // What became of the request can be said anew with the words.
        Assert.Equal(!outcomeUnknown, first.WithMessage("x", !outcomeUnknown).OutcomeUnknown);
    }

    // ---- Support ---------------------------------------------------------------------------------------

    private static ExchangeCredentials CredentialsOf(ExchangeKind exchange) => exchange switch
    {
        // A secret Kraken can sign with has to be base64.
        ExchangeKind.Kraken => new ExchangeCredentials("key-4f1c9a77", Convert.ToBase64String(Encoding.ASCII.GetBytes("a secret of sixty-four bytes, as the exchange gives them out....")), null),
        // Coinbase signs with an elliptic-curve key; one is made for the test and used nowhere else.
        ExchangeKind.Coinbase => new ExchangeCredentials("organizations/3e1a7c52-org/apiKeys/9b0d4f11-key", CoinbaseKey.Value, null),
        _ => new ExchangeCredentials("key-4f1c9a77", "s3cr3t-0a1b2c", "open-sesame-77")
    };

    private static readonly Lazy<string> CoinbaseKey = new(() =>
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportECPrivateKeyPem();
    });

    /// <summary>Asks the exchange for the account behind the key and returns the error it answers with.</summary>
    private static async Task<ExchangeApiException> FailAsync(ExchangeKind exchange, string body, HttpStatusCode status, string mediaType = "application/json")
    {
        var http = new AnswerEverything(body, status, mediaType);
        var client = ExchangeRegistry.CreateClient(new HttpClient(http), new ExchangeConnectionOptions
        {
            Exchange = exchange,
            Credentials = CredentialsOf(exchange)
        }, new FixedTime(Now));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.True(http.Calls >= 1);
        return ex;
    }

    /// <summary>Answers every request with the same body and status. No network access.</summary>
    private sealed class AnswerEverything(string body, HttpStatusCode status, string mediaType) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
        }
    }
}
