using ExchangePay.Core.Exchanges;

namespace ExchangePay.Core.Tests;

/// <summary>
/// A key or a passphrase that travels in a header and holds what a header cannot carry is turned down
/// before anything is built from it, by every client alike: in the same words, which do not repeat it, and
/// as a refusal, because nothing was sent.
/// </summary>
public class KeyInHeaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static (IExchangeClient Client, FakeHttp Http) Create(ExchangeKind exchange, string key, string? passphrase)
    {
        // Whatever is asked would be answered: a request that left would be seen.
        var http = new FakeHttp().On(_ => "{}");
        var client = ExchangeRegistry.CreateClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = exchange,
            Credentials = new ExchangeCredentials(key, "secret456", passphrase)
        }, new FixedTime(Now));
        return (client, http);
    }

    private static Func<Task>[] Reads(IExchangeClient client) =>
    [
        () => client.GetAccountAsync(),
        () => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }),
        () => client.GetDepositAddressAsync("USDT", "TRX")
    ];

    /// <summary>
    /// Everything the error says, without the lines of its stack trace: those name files and line numbers,
    /// which are not the error's words, and a line number can hold the very digits that are looked for.
    /// </summary>
    private static string Said(Exception ex) =>
        ex.StackTrace is { Length: > 0 } trace ? ex.ToString().Replace(trace, "", StringComparison.Ordinal) : ex.ToString();

    public static TheoryData<ExchangeKind, string?, string> KeysNoHeaderCarries()
    {
        var data = new TheoryData<ExchangeKind, string?, string>();
        // Every exchange whose key travels in a header: all but the two that send it inside the body or a token.
        (ExchangeKind Exchange, string? Passphrase)[] exchanges =
        [
            (ExchangeKind.Binance, null), (ExchangeKind.Okx, "pass789"), (ExchangeKind.Bybit, null), (ExchangeKind.KuCoin, "pass789"),
            (ExchangeKind.Bitget, "pass789"), (ExchangeKind.Gate, null), (ExchangeKind.Kraken, null), (ExchangeKind.WhiteBit, null),
            (ExchangeKind.Bitstamp, null)
        ];
        foreach (var (exchange, passphrase) in exchanges)
        {
            foreach (var key in new[] { "key\n123", "key\r\nX-Injected: 1", "key 123", "kéy123", "key\u0000123" })
                data.Add(exchange, passphrase, key);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(KeysNoHeaderCarries))]
    public async Task A_key_no_header_carries_is_refused_before_anything_is_sent_and_is_not_repeated(ExchangeKind exchange, string? passphrase, string key)
    {
        var (client, http) = Create(exchange, key, passphrase);
        var name = ExchangeRegistry.Get(exchange).DisplayName;

        foreach (var read in Reads(client))
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(read);

            Assert.Equal($"The API key holds characters that cannot be sent to {name}. Nothing was sent.", ex.ExchangeMessage);
            // Nothing left this machine, so this is a refusal.
            Assert.True(ExchangeApiException.IsRefusal(ex));
            Assert.DoesNotContain("123", Said(ex));
            Assert.DoesNotContain("Injected", Said(ex));
        }
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData(ExchangeKind.Okx, "pass\n789")]
    [InlineData(ExchangeKind.Okx, "pass\r\nX-Injected: 1")]
    [InlineData(ExchangeKind.Okx, "päss789")]
    [InlineData(ExchangeKind.Okx, "pass\u0000789")]
    [InlineData(ExchangeKind.Bitget, "pass\n789")]
    [InlineData(ExchangeKind.Bitget, "pass\r\nX-Injected: 1")]
    [InlineData(ExchangeKind.Bitget, "päss789")]
    [InlineData(ExchangeKind.Bitget, "pass\u0000789")]
    public async Task A_passphrase_no_header_carries_is_refused_the_same_way(ExchangeKind exchange, string passphrase)
    {
        var (client, http) = Create(exchange, "key123", passphrase);
        var name = ExchangeRegistry.Get(exchange).DisplayName;

        foreach (var read in Reads(client))
        {
            var ex = await Assert.ThrowsAsync<ExchangeApiException>(read);

            Assert.Equal($"The passphrase holds characters that cannot be sent to {name}. Nothing was sent.", ex.ExchangeMessage);
            Assert.True(ExchangeApiException.IsRefusal(ex));
            Assert.DoesNotContain("789", Said(ex));
            Assert.DoesNotContain("Injected", Said(ex));
        }
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData(ExchangeKind.Okx, "OK-ACCESS-PASSPHRASE")]
    [InlineData(ExchangeKind.Bitget, "ACCESS-PASSPHRASE")]
    public async Task A_passphrase_with_a_space_inside_is_sent_as_it_is(ExchangeKind exchange, string header)
    {
        // People choose a passphrase themselves, and a header carries a space inside a value.
        var (client, http) = Create(exchange, "key123", "open sesame 77!");

        // What the pretend exchange answers is no account, and that is not what is looked at here.
        await Record.ExceptionAsync(() => client.GetAccountAsync());

        Assert.NotEmpty(http.Requests);
        Assert.All(http.Requests, r => Assert.Equal("open sesame 77!", r.Headers[header]));
    }

    [Fact]
    public async Task KuCoin_sends_its_passphrase_as_a_signature_so_any_passphrase_can_travel()
    {
        var (client, http) = Create(ExchangeKind.KuCoin, "key123", "päss\n789");

        await Record.ExceptionAsync(() => client.GetAccountAsync());

        var request = Assert.Single(http.Requests);
        Assert.Equal(RequestSigner.KuCoinPassphrase("secret456", "päss\n789"), request.Headers["KC-API-PASSPHRASE"]);
    }
}
