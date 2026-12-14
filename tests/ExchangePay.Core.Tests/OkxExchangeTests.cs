using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

public class OkxExchangeTests
{
    private static ExchangeDescriptor Descriptor => OkxExchange.Descriptor;

    private static ExchangeConnectionOptions Options(string? region = null) => new()
    {
        Exchange = ExchangeKind.Okx,
        Credentials = new ExchangeCredentials("key123", "secret456", "Phrase!789"),
        Region = region
    };

    [Fact]
    public void Describes_okx()
    {
        Assert.Equal(ExchangeKind.Okx, Descriptor.Kind);
        Assert.Equal("okx", Descriptor.Id);
        Assert.Equal("OKX", Descriptor.DisplayName);
        Assert.True(Descriptor.RequiresPassphrase);
        Assert.False(Descriptor.NetworkKnownForEveryDeposit);
        Assert.Equal(PushSupport.Record, Descriptor.Push);
        Assert.True(Descriptor.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Equal("OKX UID", Descriptor.InternalTransferIdLabel);
        Assert.NotEmpty(Descriptor.KeyHints);
        Assert.IsType<OkxTickerSource>(Descriptor.Tickers);
        Assert.Null(Descriptor.Webhook);
    }

    [Fact]
    public void Lists_the_global_site_first_and_every_other_site_after_it()
    {
        Assert.Equal(["global", "eea", "us", "tr"], Descriptor.Regions.Select(r => r.Id));
        Assert.Equal(
            ["https://openapi.okx.com/", "https://eea.okx.com/", "https://us.okx.com/", "https://tr.okx.com/"],
            Descriptor.Regions.Select(r => r.RestBase.ToString()));
        Assert.Equal(
            ["wss://ws.okx.com/ws/v5/business", "wss://wseea.okx.com/ws/v5/business", "wss://wsus.okx.com/ws/v5/business", null],
            Descriptor.Regions.Select(r => r.WebSocketBase?.ToString()));
        Assert.Equal(new Uri("https://openapi.okx.com"), Descriptor.ResolveRestBase(Options()));
        Assert.Equal(new Uri("https://tr.okx.com"), Descriptor.ResolveRestBase(Options("TR")));
    }

    [Fact]
    public void Builds_its_clients()
    {
        var client = Descriptor.CreateClient(new FakeHttp().Client(), Options(), TimeProvider.System);
        Assert.IsType<OkxClient>(client);
        Assert.Equal(ExchangeKind.Okx, client.Exchange);
        Assert.True(client.SupportsWithdrawal);

        var push = Descriptor.CreatePushClient!(new PushClientContext(Options(), new FakeConnector(), new FakeHttp().Client(), TimeProvider.System));
        Assert.IsType<OkxPushClient>(push);
        Assert.False(push.IsConnected);
    }
}
