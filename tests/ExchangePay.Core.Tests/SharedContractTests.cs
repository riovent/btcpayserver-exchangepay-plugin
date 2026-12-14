using System.Net;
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
}
