using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Reflection;
using System.Text;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Rates;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The <see cref="HttpClient"/> the plugin hands to the exchange clients sends every request once. An
/// exchange client decides itself what to do after a failure, because a request can move money; nothing
/// between the client and the wire may send it again: no handler that retries, no redirect that is followed.
/// The second client, the one the exchanges' public prices are read through, has nothing of an account and
/// reads a price only from the address the plugin names. Neither keeps a cookie.
/// The requests of these tests end in memory, not on a network.
/// </summary>
public sealed class ExchangeHttpClientTests
{
    private static readonly string[] HandlersOfTheFactory =
    [
        "Microsoft.Extensions.Http.LifetimeTrackingHttpMessageHandler",
        "Microsoft.Extensions.Http.Logging.LoggingScopeHttpMessageHandler",
        "Microsoft.Extensions.Http.Logging.LoggingHttpMessageHandler"
    ];

    /// <summary>One of the plugin's clients as the plugin registers it, with what lies between it and the wire.</summary>
    private sealed class Wired : IDisposable
    {
        private readonly ServiceProvider _services;

        public Wired(string client = ExchangePayConstants.ExchangeHttpClient)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            ExchangePayPlugin.AddServices(services, ExchangePayAssets.FromConfiguration(null));
            _services = services.BuildServiceProvider();
            Factory = _services.GetRequiredService<IHttpClientFactory>();
            Client = Factory.CreateClient(client);
            var handler = (HttpMessageHandler?)typeof(HttpMessageInvoker)
                .GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Client);
            while (handler is DelegatingHandler delegating)
            {
                Between.Add(delegating);
                handler = delegating.InnerHandler;
            }
            Transport = handler!;
        }

        public IHttpClientFactory Factory { get; }
        public HttpClient Client { get; }
        /// <summary>Every handler a request passes before the one that talks to the network.</summary>
        public List<DelegatingHandler> Between { get; } = [];
        /// <summary>The handler that talks to the network.</summary>
        public HttpMessageHandler Transport { get; }

        /// <summary>Lets the requests end at a pretend exchange in memory. Changes nothing else about the client.</summary>
        public PretendExchange Connect(params string[] answers)
        {
            var exchange = new PretendExchange(answers);
            var sockets = Assert.IsType<SocketsHttpHandler>(Transport);
            sockets.ConnectCallback = (_, _) => new ValueTask<Stream>(exchange.Accept());
            return exchange;
        }

        public void Dispose() => _services.Dispose();
    }

    /// <summary>
    /// The other end of the connection: reads whole requests, answers each with the next scripted answer and
    /// keeps what it received. An answer of "close" ends the connection without a word.
    /// </summary>
    private sealed class PretendExchange(string[] answers)
    {
        private readonly Queue<string> _answers = new(answers);
        private readonly List<string> _requests = [];
        private int _connections;

        public int Connections => Volatile.Read(ref _connections);

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_requests)
                    return _requests.ToArray();
            }
        }

        public Stream Accept()
        {
            Interlocked.Increment(ref _connections);
            var toServer = new Pipe();
            var toClient = new Pipe();
            _ = Task.Run(() => ServeAsync(toServer.Reader, toClient.Writer));
            return new Duplex(toClient.Reader.AsStream(), toServer.Writer.AsStream());
        }

        private async Task ServeAsync(PipeReader reader, PipeWriter writer)
        {
            try
            {
                while (await ReadRequestAsync(reader) is { } request)
                {
                    string answer;
                    lock (_requests)
                    {
                        _requests.Add(request);
                        answer = _answers.Count > 0 ? _answers.Dequeue() : "close";
                    }
                    if (answer == "close")
                        break;
                    await writer.WriteAsync(Encoding.ASCII.GetBytes(answer));
                }
            }
            finally
            {
                await writer.CompleteAsync();
                await reader.CompleteAsync();
            }
        }

        private static async Task<string?> ReadRequestAsync(PipeReader reader)
        {
            while (true)
            {
                var result = await reader.ReadAsync();
                var text = Encoding.ASCII.GetString(result.Buffer.ToArray());
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0)
                {
                    var length = 0;
                    foreach (var line in text[..end].Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            length = int.Parse(line["Content-Length:".Length..].Trim());
                    }
                    var total = end + 4 + length;
                    if (text.Length >= total)
                    {
                        reader.AdvanceTo(result.Buffer.GetPosition(total));
                        return text[..total];
                    }
                }
                reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
                if (result.IsCompleted)
                    return null;
            }
        }

        private sealed class Duplex(Stream read, Stream write) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => write.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => read.ReadAsync(buffer, offset, count, cancellationToken);
            public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => write.WriteAsync(buffer, cancellationToken);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => write.WriteAsync(buffer, offset, count, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    read.Dispose();
                    write.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }

    private static string Answer(int status, string reason, string body = "{}", string? location = null, string? setCookie = null) =>
        $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n" +
        (location is null ? "" : $"Location: {location}\r\n") +
        (setCookie is null ? "" : $"Set-Cookie: {setCookie}\r\n") + "\r\n" + body;

    /// <summary>A request that moves money, the way an adapter sends one: signed, with what to do in the body.</summary>
    private static HttpRequestMessage Withdrawal(bool withBody = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "http://exchange.invalid/api/v1/withdraw?amount=100&address=TAddr&id=w-1");
        request.Headers.Add("X-API-KEY", "key");
        request.Headers.Add("X-SIGNATURE", "signature");
        if (withBody)
            request.Content = new StringContent("{\"amount\":\"100\",\"address\":\"TAddr\",\"clientId\":\"w-1\"}", Encoding.UTF8, "application/json");
        return request;
    }

    // ---- What lies between the exchange client and the wire -----------------------------------------

    [Fact]
    public void Nothing_between_the_client_and_the_wire_can_send_a_request_again()
    {
        using var wired = new Wired();

        // Only what the HTTP client factory always puts there (keeping the handler alive, and logging) and the
        // plugin's own handler that stops the transport's second try. A handler that retries, hedges, breaks
        // a circuit or does anything else would show up here.
        var unknown = wired.Between.Where(h => h is not SendOnceHandler).Select(h => h.GetType().FullName!)
            .Where(name => !HandlersOfTheFactory.Contains(name)).ToList();
        Assert.True(unknown.Count == 0,
            "The exchange HttpClient has a handler that is not known to send every request exactly once: " + string.Join(", ", unknown));
        Assert.Contains(wired.Between, h => h.GetType().FullName == HandlersOfTheFactory[0]);
        Assert.Single(wired.Between.OfType<SendOnceHandler>());

        var transport = Assert.IsType<SocketsHttpHandler>(wired.Transport);
        Assert.False(transport.AllowAutoRedirect);
        Assert.Equal(ExchangeClientFactory.RequestTimeout, wired.Client.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(20), ExchangeClientFactory.RequestTimeout);
    }

    [Fact]
    public void The_exchange_clients_and_the_push_clients_are_given_exactly_this_client()
    {
        using var wired = new Wired();
        var asked = new Recording(wired.Factory);
        var options = new ExchangeConnectionOptions { Exchange = ExchangeKind.Binance, Credentials = new ExchangeCredentials("key", "secret") };

        foreach (var descriptor in ExchangeRegistry.All)
        {
            var client = new ExchangeClientFactory(asked, TimeProvider.System).Create(descriptor,
                options with { Exchange = descriptor.Kind, Credentials = new ExchangeCredentials("key", "secret", "passphrase") });
            Assert.NotNull(client);
            (client as IDisposable)?.Dispose();
            (new PushClientFactory(asked, TimeProvider.System).Create(descriptor,
                options with { Exchange = descriptor.Kind, Credentials = new ExchangeCredentials("key", "secret", "passphrase") }) as IDisposable)?.Dispose();
        }

        Assert.True(asked.Names.Count >= ExchangeRegistry.All.Count);
        Assert.All(asked.Names, name => Assert.Equal(ExchangePayConstants.ExchangeHttpClient, name));
    }

    private sealed class Recording(IHttpClientFactory inner) : IHttpClientFactory
    {
        public List<string> Names { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return inner.CreateClient(name);
        }
    }

    // ---- What happens on the wire -------------------------------------------------------------------

    [Theory]
    [InlineData(301, "Moved Permanently")]
    [InlineData(302, "Found")]
    [InlineData(303, "See Other")]
    [InlineData(307, "Temporary Redirect")]
    [InlineData(308, "Permanent Redirect")]
    public async Task A_redirect_is_handed_to_the_exchange_client_and_never_followed(int status, string reason)
    {
        using var wired = new Wired();
        // Whatever it is told to go to would answer with success: a second request would be taken for one.
        var exchange = wired.Connect(Answer(status, reason, location: "http://exchange.invalid/api/v2/withdraw"), Answer(200, "OK"), Answer(200, "OK"));

        using var response = await wired.Client.SendAsync(Withdrawal());

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        var sent = Assert.Single(exchange.Requests);
        Assert.StartsWith("POST ", sent);
        Assert.Contains("/api/v1/withdraw", sent);
        Assert.EndsWith("\"clientId\":\"w-1\"}", sent);
    }

    [Theory]
    [InlineData(500, "Internal Server Error")]
    [InlineData(502, "Bad Gateway")]
    [InlineData(503, "Service Unavailable")]
    [InlineData(504, "Gateway Timeout")]
    [InlineData(408, "Request Timeout")]
    [InlineData(429, "Too Many Requests")]
    public async Task A_failure_answer_is_handed_to_the_exchange_client_and_the_request_is_not_sent_again(int status, string reason)
    {
        using var wired = new Wired();
        var exchange = wired.Connect(Answer(status, reason) .Replace("\r\n\r\n", "\r\nRetry-After: 0\r\n\r\n"), Answer(200, "OK"), Answer(200, "OK"));

        using var response = await wired.Client.SendAsync(Withdrawal());

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Single(exchange.Requests);
        Assert.Equal(1, exchange.Connections);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_that_ends_without_an_answer_is_an_error_for_the_exchange_client_and_not_a_second_try(bool withBody)
    {
        using var wired = new Wired();
        var exchange = wired.Connect("close", Answer(200, "OK"), Answer(200, "OK"));

        await Assert.ThrowsAsync<HttpRequestException>(() => wired.Client.SendAsync(Withdrawal(withBody)));

        Assert.Single(exchange.Requests);
        Assert.Equal(1, exchange.Connections);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    public async Task A_request_without_a_body_is_sent_once_and_as_it_was(string method)
    {
        using var wired = new Wired();
        var exchange = wired.Connect("close", Answer(200, "OK"), Answer(200, "OK"));
        using var request = Withdrawal(withBody: false);
        request.Method = new HttpMethod(method);

        await Assert.ThrowsAsync<HttpRequestException>(() => wired.Client.SendAsync(request));

        // The transport sends a request again by itself while it has sent no body: not this one.
        var sent = Assert.Single(exchange.Requests);
        Assert.Equal(1, exchange.Connections);
        // On the wire it is the request the exchange client made: its target, its headers, no body.
        Assert.StartsWith(method + " ", sent);
        Assert.Contains("/api/v1/withdraw?amount=100&address=TAddr&id=w-1 HTTP/1.1\r\n", sent);
        Assert.Contains("\r\nX-API-KEY: key\r\n", sent);
        Assert.Contains("\r\nX-SIGNATURE: signature\r\n", sent);
        Assert.Contains("\r\nContent-Length: 0\r\n", sent);
        Assert.DoesNotContain("Content-Type", sent);
        Assert.EndsWith("\r\n\r\n", sent);
    }

    [Fact]
    public async Task A_read_is_not_changed()
    {
        using var wired = new Wired();
        var exchange = wired.Connect(Answer(200, "OK", "{\"serverTime\":1}"));

        Assert.Equal("{\"serverTime\":1}", await wired.Client.GetStringAsync("http://exchange.invalid/api/v1/time?x=1"));

        var sent = Assert.Single(exchange.Requests);
        Assert.StartsWith("GET ", sent);
        Assert.DoesNotContain("Content-Length", sent);
    }

    /// <summary>
    /// One transport serves every account of every store, and a transport that keeps cookies keeps them in
    /// one place for all of them. What the answer to one account's request sets must never travel with the
    /// request of another account.
    /// </summary>
    [Fact]
    public async Task A_cookie_an_answer_sets_is_not_sent_with_any_later_request()
    {
        using var wired = new Wired();
        var exchange = wired.Connect(Answer(200, "OK", setCookie: "session=account-a; Path=/"), Answer(200, "OK"), Answer(200, "OK"));

        using (var first = await wired.Client.GetAsync("http://exchange.invalid/api/v1/account"))
        {
            // The exchange client is still handed the header: only the transport keeps nothing of it.
            Assert.Equal(["session=account-a; Path=/"], first.Headers.GetValues("Set-Cookie"));
        }
        // The client of another account: the factory hands out the same transport.
        using var other = wired.Factory.CreateClient(ExchangePayConstants.ExchangeHttpClient);
        using (var second = await other.SendAsync(Withdrawal()))
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using (var third = await wired.Client.GetAsync("http://exchange.invalid/api/v1/account"))
            Assert.Equal(HttpStatusCode.OK, third.StatusCode);

        Assert.Equal(3, exchange.Requests.Count);
        Assert.All(exchange.Requests, request => Assert.DoesNotContain("cookie", request, StringComparison.OrdinalIgnoreCase));
        Assert.False(Assert.IsType<SocketsHttpHandler>(wired.Transport).UseCookies);
    }

    [Fact]
    public async Task A_request_with_a_body_on_a_connection_used_before_is_not_sent_again_when_the_connection_ends()
    {
        using var wired = new Wired();
        var exchange = wired.Connect(Answer(200, "OK"), "close", Answer(200, "OK"), Answer(200, "OK"));
        using (var first = await wired.Client.GetAsync("http://exchange.invalid/api/v1/time"))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        await Assert.ThrowsAsync<HttpRequestException>(() => wired.Client.SendAsync(Withdrawal()));

        Assert.Equal(2, exchange.Requests.Count);
        Assert.Single(exchange.Requests, r => r.StartsWith("POST ", StringComparison.Ordinal));
        Assert.Equal(1, exchange.Connections);
    }

    // ---- The client for the exchanges' public prices ------------------------------------------------

    [Fact]
    public void Nothing_between_the_client_for_public_prices_and_the_wire_follows_a_redirect_keeps_a_cookie_or_adds_a_header()
    {
        using var wired = new Wired(ExchangePayConstants.TickerHttpClient);

        var unknown = wired.Between.Select(h => h.GetType().FullName!).Where(name => !HandlersOfTheFactory.Contains(name)).ToList();
        Assert.True(unknown.Count == 0, "The HttpClient for public prices has a handler nobody looked at: " + string.Join(", ", unknown));
        var transport = Assert.IsType<SocketsHttpHandler>(wired.Transport);
        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseCookies);
        Assert.Empty(wired.Client.DefaultRequestHeaders);
        Assert.Equal(TickerCache.RequestTimeout, wired.Client.Timeout);
    }

    /// <summary>
    /// A price read is public and unsigned, and its client has nothing of an account, so nothing of one could
    /// travel with a redirect. It is not followed all the same: a price decides how much a payer is asked
    /// for, and it is read from the address the plugin names or not at all.
    /// </summary>
    [Theory]
    [InlineData(301, "Moved Permanently")]
    [InlineData(302, "Found")]
    [InlineData(303, "See Other")]
    [InlineData(307, "Temporary Redirect")]
    [InlineData(308, "Permanent Redirect")]
    public async Task A_redirect_of_a_price_read_is_handed_back_and_nothing_is_sent_to_where_it_points(int status, string reason)
    {
        using var wired = new Wired(ExchangePayConstants.TickerHttpClient);
        // Whatever it is told to go to would answer with a list of prices: a second request would be taken for one.
        var exchange = wired.Connect(Answer(status, reason, location: "http://elsewhere.invalid/tickers"), Answer(200, "OK", "[]"), Answer(200, "OK", "[]"));

        using var response = await wired.Client.GetAsync("http://prices.invalid/tickers");

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        // A price read carries its address and nothing else.
        Assert.Equal("GET /tickers HTTP/1.1\r\nHost: prices.invalid\r\n\r\n", Assert.Single(exchange.Requests));
    }

    [Fact]
    public async Task A_cookie_the_answer_to_a_price_read_sets_is_not_sent_with_the_next_one()
    {
        using var wired = new Wired(ExchangePayConstants.TickerHttpClient);
        var exchange = wired.Connect(Answer(200, "OK", "[]", setCookie: "seen=before; Path=/"), Answer(200, "OK", "[]"), Answer(200, "OK", "[]"));

        using (var first = await wired.Client.GetAsync("http://prices.invalid/tickers"))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var next = wired.Factory.CreateClient(ExchangePayConstants.TickerHttpClient);
        using (var second = await next.GetAsync("http://prices.invalid/tickers"))
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        Assert.Equal(2, exchange.Requests.Count);
        Assert.All(exchange.Requests, request => Assert.Equal("GET /tickers HTTP/1.1\r\nHost: prices.invalid\r\n\r\n", request));
    }

    [Fact]
    public async Task An_exchange_whose_price_list_answers_with_a_redirect_gives_no_prices_after_one_request_and_says_why()
    {
        using var wired = new Wired(ExchangePayConstants.TickerHttpClient);
        var exchange = wired.Connect(Answer(302, "Found", location: "http://elsewhere.invalid/tickers"), Answer(200, "OK", "[]"), Answer(200, "OK", "[]"));
        var cache = new TickerCache(wired.Factory, TimeProvider.System);

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => cache.GetAsync(new ReadsLikeTheRealSources(), TestContext.Current.CancellationToken));

        Assert.Equal("Pretend answered the price request with a redirect (302), which is not followed: " +
                     "its prices are only read from the address the plugin names.", failure.Message);
        Assert.Equal(HttpStatusCode.Found, failure.StatusCode);
        Assert.Single(exchange.Requests);
    }

    /// <summary>Reads its list the way every real price source does: one GET, and an answer that is no success is a failure.</summary>
    private sealed class ReadsLikeTheRealSources : ITickerSource
    {
        public string Id => "pretend";
        public string DisplayName => "Pretend";
        public string Url => "http://prices.invalid/tickers";

        public async Task<IReadOnlyList<Ticker>> GetTickersAsync(HttpClient http, CancellationToken cancellationToken = default)
        {
            using var response = await http.GetAsync(Url, cancellationToken);
            response.EnsureSuccessStatusCode();
            return [];
        }
    }
}
