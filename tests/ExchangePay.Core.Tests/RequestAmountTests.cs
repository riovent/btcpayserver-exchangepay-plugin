using System.Globalization;
using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

/// <summary>
/// The amount of a request that moves money is written without a zero it does not need, whatever it was made
/// from, and a destination OKX's API could read in two ways is never asked of OKX.
/// </summary>
public class RequestAmountTests
{
    private static decimal D(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static string Text(decimal amount) => amount.ToString(CultureInfo.InvariantCulture);

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly SpotMarket Market = new() { Symbol = "ETHUSDT", Base = "ETH", Quote = "USDT" };

    [Theory]
    [InlineData("13.0", "13")]
    [InlineData("25.000000", "25")]
    [InlineData("0.10", "0.1")]
    [InlineData("0.10000000", "0.1")]
    [InlineData("1500", "1500")]
    [InlineData("100", "100")]
    [InlineData("1000000.00", "1000000")]
    [InlineData("0.123456789012", "0.123456789012")]
    [InlineData("0.0000001", "0.0000001")]
    [InlineData("0.00000001000", "0.00000001")]
    [InlineData("0.00", "0")]
    [InlineData("0", "0")]
    [InlineData("-1.50", "-1.5")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001")]
    [InlineData("7922816251426433759354395.0335", "7922816251426433759354395.0335")]
    [InlineData("7922816251426433759354395.0330", "7922816251426433759354395.033")]
    public void The_plain_amount_is_the_same_amount_written_without_a_zero_it_does_not_need(string given, string written)
    {
        var amount = D(given);

        var plain = RequestAmount.Plain(amount);

        Assert.Equal(amount, plain);
        Assert.Equal(written, Text(plain));
        // Made plain twice is made plain once.
        Assert.Equal(written, Text(RequestAmount.Plain(plain)));
    }

    [Fact]
    public void Whatever_an_amount_was_made_from_it_stays_the_amount_and_loses_only_zeros_at_its_end()
    {
        // A fixed seed: the same two thousand amounts every run, of every size and with up to 18 decimals.
        var random = new Random(20261216);
        for (var i = 0; i < 2000; i++)
        {
            var scale = random.Next(0, 19);
            var units = (decimal)random.NextInt64(0, 1_000_000_000_000_000L);
            var amount = units / (decimal)Math.Pow(10, scale);
            // Written the way a database column of that scale gives it back, and with zeros added on top.
            var padded = D(amount.ToString("F" + (scale + random.Next(0, 6)), CultureInfo.InvariantCulture));

            var text = Text(RequestAmount.Plain(padded));

            Assert.Equal(amount, D(text));
            Assert.DoesNotContain("E", text, StringComparison.OrdinalIgnoreCase);
            if (text.Contains('.'))
                Assert.False(text.EndsWith('0') || text.EndsWith('.'), $"{padded} was written as {text}");
        }
    }

    [Theory]
    [InlineData("25.000000", "25")]
    [InlineData("13.0", "13")]
    [InlineData("0.10", "0.1")]
    [InlineData("12.5", "12.5")]
    public void Every_request_that_moves_money_holds_its_amount_plain_however_it_is_made(string given, string held)
    {
        var amount = D(given);

        var withdrawal = new WithdrawalRequest { Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = amount, ClientId = "bpx1" };
        var sale = new SpotSellRequest { Market = Market, Amount = amount, ClientId = "bpx2" };
        var transfer = new WalletTransferRequest { Asset = "USDT", Amount = amount, From = WalletKind.Funding, To = WalletKind.Trading, ClientId = "bpx3" };

        Assert.Equal(held, Text(withdrawal.Amount));
        Assert.Equal(held, Text(sale.Amount));
        Assert.Equal(held, Text(transfer.Amount));
        // A copy with another amount goes through the same door.
        Assert.Equal(held, Text((withdrawal with { Amount = 1m } with { Amount = amount }).Amount));
        Assert.Equal(held, Text((sale with { Amount = 1m } with { Amount = amount }).Amount));
        Assert.Equal(held, Text((transfer with { Amount = 1m } with { Amount = amount }).Amount));
        // The amount itself is untouched: two requests of one amount are one request.
        Assert.Equal(amount, withdrawal.Amount);
        Assert.Equal(withdrawal, withdrawal with { Amount = D(given + (given.Contains('.') ? "0" : ".0")) });
    }

    // ---- On the wire ------------------------------------------------------------------------------

    [Theory]
    [InlineData("25.000000", "25")]
    [InlineData("13.0", "13")]
    [InlineData("150.50", "150.5")]
    public async Task OKX_is_asked_for_the_amount_without_zeros_at_its_end(string given, string sent)
    {
        var http = new FakeHttp().On("/api/v5/asset/withdrawal",
            """{"code":"0","msg":"","data":[{"amt":"1","wdId":"67485","ccy":"USDT","clientId":"bpx1abc","chain":"USDT-TRC20"}]}""");
        var client = new OkxClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Okx, Credentials = new ExchangeCredentials("key123", "secret456", "Phrase!789")
        }, new FixedTime(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero)));

        await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT-TRC20", Address = "TXdest", Amount = D(given), ClientId = "bpx1abc"
        });

        Assert.Equal(sent, Json(Assert.Single(http.Requests).Body).GetProperty("amt").GetString());
    }

    [Theory]
    [InlineData("25.000000", "25")]
    [InlineData("13.0", "13")]
    [InlineData("150.50", "150.5")]
    public async Task WhiteBIT_is_asked_for_the_amount_without_zeros_at_its_end(string given, string sent)
    {
        var http = new FakeHttp().On("/api/v4/main-account/withdraw", "[]", HttpStatusCode.Created);
        var client = new WhiteBitClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.WhiteBit, Credentials = new ExchangeCredentials("key123", "secret456")
        }, new FixedTime(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero)));

        await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "TRC20", Address = "TXdest", Amount = D(given), ClientId = "bpx1abc"
        });

        Assert.Equal(sent, Json(Assert.Single(http.Requests).Body).GetProperty("amount").GetString());
    }

    // ---- An address and a memo that OKX takes as one text -------------------------------------------

    [Theory]
    // Without a memo the address goes as it is, whatever it holds.
    [InlineData("TXdest", null, false)]
    [InlineData("TXdest", "", false)]
    [InlineData("kaspa:qqexample", null, false)]
    [InlineData("bitcoincash:qpexample", "", false)]
    // With a memo there is one colon in the text, the one between the two.
    [InlineData("EQdest", "123456", false)]
    [InlineData("EQdest", "memo with spaces", false)]
    // A colon inside either part leaves more than one place to divide the text at.
    [InlineData("EQdest", "12:34", true)]
    [InlineData("EQdest", ":1234", true)]
    [InlineData("EQdest", "1234:", true)]
    [InlineData("kaspa:qqexample", "1234", true)]
    [InlineData("a:b", "c:d", true)]
    public void OKX_is_not_asked_for_a_destination_it_could_divide_at_more_than_one_place(string address, string? memo, bool refused)
    {
        var problem = OkxClient.DestinationProblem(address, memo);

        Assert.Equal(refused ? OkxClient.DividedDestinationText : null, problem);
        // The descriptor gives the planners the same answer the adapter goes by.
        Assert.Equal(problem, OkxExchange.Descriptor.WithdrawalDestinationProblem!(address, memo));

        var request = new WithdrawalRequest { Asset = "TON", Chain = "TON-TON", Address = address, Memo = memo, Amount = 20m, ClientId = "bpx2" };
        if (refused)
        {
            var e = Assert.Throws<ArgumentException>(() => OkxClient.WithdrawBody(request));
            Assert.StartsWith(OkxClient.DividedDestinationText, e.Message, StringComparison.Ordinal);
        }
        else
        {
            var expected = string.IsNullOrEmpty(memo) ? address : $"{address}:{memo}";
            Assert.Equal(expected, Json(OkxClient.WithdrawBody(request)).GetProperty("toAddr").GetString());
        }
    }

    [Fact]
    public async Task A_destination_OKX_could_divide_elsewhere_never_leaves_for_OKX()
    {
        var http = new FakeHttp().On("/api/v5/asset/withdrawal", """{"code":"0","msg":"","data":[{"wdId":"1"}]}""");
        var client = new OkxClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Okx, Credentials = new ExchangeCredentials("key123", "secret456", "Phrase!789")
        }, new FixedTime(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero)));

        var e = await Assert.ThrowsAsync<ArgumentException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "TON", Chain = "TON-TON", Address = "EQdest", Memo = "12:34", Amount = 20m, ClientId = "bpx2"
        }));

        // Refused here and not by OKX: nothing was sent, so nothing can have happened.
        Assert.StartsWith(OkxClient.DividedDestinationText, e.Message, StringComparison.Ordinal);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void Only_OKX_has_a_rule_about_destinations()
    {
        // Read from the registry: every other exchange's API takes the address and the memo apart, so
        // every pair of them can be asked of it. An exchange added later that joins the two has to say so.
        var withRule = ExchangeRegistry.All.Where(d => d.WithdrawalDestinationProblem is not null).Select(d => d.Kind).ToArray();

        Assert.Equal(new[] { ExchangeKind.Okx }, withRule);
        Assert.Equal(11, ExchangeRegistry.All.Count);
    }
}
