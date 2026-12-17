using System.Net;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Rates;

namespace ExchangePay.Core.Tests;

/// <summary>
/// The one way a source of prices asks: a public address, and the answer read as JSON. Every exchange's
/// source goes through it, so what holds here holds for all of them.
/// </summary>
public class PublicAnswerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_answer_is_read_while_it_is_open_and_one_request_is_sent()
    {
        var http = new FakeHttp().On("/prices", """{"a":7,"b":"x"}""");
        var read = await PublicAnswer.ReadAsync(http.Client(), "https://exchange.test/prices?kind=spot",
            root => (root.GetProperty("a").GetInt32(), root.GetProperty("b").GetString()), Token);
        Assert.Equal((7, "x"), read);
        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://exchange.test/prices?kind=spot", request.Uri.ToString());
        Assert.Equal("", request.Body);
        Assert.DoesNotContain(request.Headers.Keys, name => name.Contains("key", StringComparison.OrdinalIgnoreCase)
            || name.Contains("sign", StringComparison.OrdinalIgnoreCase) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation)]
    public async Task The_status_the_answer_came_with_is_handed_over(HttpStatusCode status)
    {
        var http = new FakeHttp().On("/prices", """{"ok":true}""", status);
        var seen = await PublicAnswer.ReadAsync(http.Client(), "https://exchange.test/prices", (root, came) => (root.GetProperty("ok").GetBoolean(), came), Token);
        Assert.Equal((true, status), seen);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task An_error_status_is_an_error_and_its_body_is_not_read(HttpStatusCode status)
    {
        var http = new FakeHttp().On("/prices", """{"prices":[]}""", status);
        var read = false;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => PublicAnswer.ReadAsync(http.Client(), "https://exchange.test/prices", root =>
        {
            read = true;
            return 1;
        }, Token));
        Assert.Equal(status, ex.StatusCode);
        Assert.False(read);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html><body>Maintenance</body></html>")]
    [InlineData("""{"cut":""")]
    [InlineData("""{"a":1} trailing""")]
    public async Task An_answer_that_is_no_json_is_an_error_and_is_not_read(string body)
    {
        var http = new FakeHttp().On("/prices", body);
        var read = false;
        await Assert.ThrowsAnyAsync<JsonException>(() => PublicAnswer.ReadAsync(http.Client(), "https://exchange.test/prices", root =>
        {
            read = true;
            return 1;
        }, Token));
        Assert.False(read);
    }

    [Fact]
    public async Task What_the_reading_refuses_reaches_the_caller_as_it_is()
    {
        var http = new FakeHttp().On("/prices", """{"code":"51000","msg":"Busy"}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => PublicAnswer.ReadAsync<int>(http.Client(), "https://exchange.test/prices",
            (root, status) => throw new ExchangeApiException(ExchangeKind.Okx, status, root.GetProperty("code").GetString(), root.GetProperty("msg").GetString()!), Token));
        Assert.Equal("51000", ex.Code);
        Assert.Equal("Busy", ex.ExchangeMessage);
        Assert.Equal(HttpStatusCode.OK, ex.HttpStatus);
    }

    [Fact]
    public async Task A_request_of_the_source_s_own_is_sent_as_it_was_made()
    {
        var http = new FakeHttp().On("/prices", "[1,2,3]");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://exchange.test/prices");
        request.Headers.Add("Accept", "application/json");
        var count = await PublicAnswer.ReadAsync(http.Client(), request, (root, _) => root.GetArrayLength(), Token);
        Assert.Equal(3, count);
        var sent = Assert.Single(http.Requests);
        Assert.Equal("application/json", sent.Headers["Accept"]);
    }

    [Fact]
    public async Task The_limit_the_caller_s_client_sets_on_an_answer_holds()
    {
        // The plugin's client for prices refuses an answer above its limit. That only holds while the
        // answer is taken in whole before it is read.
        var big = "[" + string.Join(",", Enumerable.Repeat("1", 2000)) + "]";
        var http = new FakeHttp().On("/prices", big);
        using var client = http.Client();
        client.MaxResponseContentBufferSize = 512;
        var read = false;
        await Assert.ThrowsAsync<HttpRequestException>(() => PublicAnswer.ReadAsync(client, "https://exchange.test/prices", root =>
        {
            read = true;
            return 1;
        }, Token));
        Assert.False(read);

        using var roomy = http.Client();
        roomy.MaxResponseContentBufferSize = 64 * 1024;
        Assert.Equal(2000, await PublicAnswer.ReadAsync(roomy, "https://exchange.test/prices", root => root.GetArrayLength(), Token));
    }

    [Fact]
    public async Task Whoever_stops_waiting_ends_the_request()
    {
        // The exchange never answers. The request ends when its caller stops waiting, and not later.
        var handler = new Silent();
        using var client = new HttpClient(handler);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var asked = PublicAnswer.ReadAsync(client, "https://exchange.test/prices", root => 1, patience.Token);
        await handler.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.False(asked.IsCompleted);
        await patience.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(TimeSpan.FromSeconds(30), Token));
    }

    /// <summary>An exchange that takes the request and never answers it.</summary>
    private sealed class Silent : HttpMessageHandler
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Not reached.");
        }
    }

    // ---- Every exchange's source ----------------------------------------------------------------------

    public static TheoryData<string> Sources()
    {
        var data = new TheoryData<string>();
        foreach (var exchange in ExchangeRegistry.All.Where(exchange => exchange.Tickers is not null))
            data.Add(exchange.Id);
        return data;
    }

    private static ITickerSource SourceOf(string exchange) => ExchangeRegistry.Find(exchange)!.Tickers!;

    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string[] Headers)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Select(header => header.Key).ToArray()));
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void Every_exchange_has_a_source_of_prices() =>
        Assert.Equal(ExchangeRegistry.All.Count, Sources().Count);

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_source_asks_its_own_public_address_once_and_sends_no_key(string exchange)
    {
        var source = SourceOf(exchange);
        // Neither shape is a price list of any exchange. A source may read it as "no markets" or refuse
        // it; what is asked here is only what it sent.
        foreach (var body in new[] { "{}", "[]" })
        {
            var handler = new Answering(_ => Json(body));
            using var client = new HttpClient(handler);
            try
            {
                Assert.Empty(await source.GetTickersAsync(client, Token));
            }
            catch (Exception e) when (e is ExchangeApiException or HttpRequestException or FormatException or InvalidOperationException or KeyNotFoundException)
            {
            }
            var (method, uri, headers) = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Get, method);
            Assert.Equal(new Uri(source.Url), uri);
            Assert.Equal("https", uri.Scheme);
            Assert.DoesNotContain(headers, name => name.Contains("key", StringComparison.OrdinalIgnoreCase) || name.Contains("sign", StringComparison.OrdinalIgnoreCase)
                || name.Contains("pass", StringComparison.OrdinalIgnoreCase) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_source_whose_exchange_answers_with_an_error_status_has_no_prices(string exchange)
    {
        foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable, HttpStatusCode.Forbidden })
        {
            // The body would read as an empty list: the status alone must stop it.
            var handler = new Answering(_ => Json("[]", status));
            using var client = new HttpClient(handler);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => SourceOf(exchange).GetTickersAsync(client, Token));
            Assert.Equal(status, ex.StatusCode);
            Assert.Single(handler.Requests);
        }
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_source_whose_exchange_answers_with_a_page_of_text_has_no_prices(string exchange)
    {
        var handler = new Answering(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Maintenance</html>", Encoding.UTF8, "text/html") });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<JsonException>(() => SourceOf(exchange).GetTickersAsync(client, Token));
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_source_keeps_to_the_limit_its_caller_sets_on_an_answer(string exchange)
    {
        var handler = new Answering(_ => Json("[" + string.Join(",", Enumerable.Repeat("1", 4000)) + "]"));
        using var client = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 };
        await Assert.ThrowsAsync<HttpRequestException>(() => SourceOf(exchange).GetTickersAsync(client, Token));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task A_source_stops_when_its_caller_stops_waiting(string exchange)
    {
        var handler = new Silent();
        using var client = new HttpClient(handler);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var asked = SourceOf(exchange).GetTickersAsync(client, patience.Token);
        await handler.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.False(asked.IsCompleted);
        await patience.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(TimeSpan.FromSeconds(30), Token));
    }
}
