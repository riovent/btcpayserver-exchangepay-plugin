using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

public class WhiteBitExchangeTests
{
    private static ExchangeDescriptor Descriptor => WhiteBitExchange.Descriptor;

    private static ExchangeConnectionOptions Options(string? region = null) => new()
    {
        Exchange = ExchangeKind.WhiteBit,
        Credentials = new ExchangeCredentials("key123", "secret456"),
        Region = region
    };

    [Fact]
    public void Describes_whitebit()
    {
        Assert.Equal(ExchangeKind.WhiteBit, Descriptor.Kind);
        Assert.Equal("whitebit", Descriptor.Id);
        Assert.Equal("WhiteBIT", Descriptor.DisplayName);
        Assert.False(Descriptor.RequiresPassphrase);
        Assert.False(Descriptor.NetworkKnownForEveryDeposit);
        Assert.True(Descriptor.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Null(Descriptor.InternalTransferIdLabel);
        Assert.NotEmpty(Descriptor.KeyHints);
        Assert.IsType<WhiteBitTickerSource>(Descriptor.Tickers);
    }

    [Fact]
    public void Pushes_through_a_webhook_not_a_stream()
    {
        Assert.Equal(PushSupport.None, Descriptor.Push);
        Assert.Null(Descriptor.CreatePushClient);
        Assert.IsType<WhiteBitWebhook>(Descriptor.Webhook);
        Assert.All(Descriptor.Regions, r => Assert.Null(r.WebSocketBase));
    }

    [Fact]
    public void Lists_the_global_site_first_and_every_other_site_after_it()
    {
        Assert.Equal(["global", "eu", "tr", "ge"], Descriptor.Regions.Select(r => r.Id));
        Assert.Equal(
            ["https://whitebit.com/", "https://whitebit.eu/", "https://whitebit.tr/", "https://whitebit.ge/"],
            Descriptor.Regions.Select(r => r.RestBase.ToString()));
        Assert.Equal(new Uri("https://whitebit.com"), Descriptor.ResolveRestBase(Options()));
        Assert.Equal(new Uri("https://whitebit.tr"), Descriptor.ResolveRestBase(Options("tr")));
    }

    [Fact]
    public void Builds_its_client()
    {
        var client = Descriptor.CreateClient(new FakeHttp().Client(), Options(), TimeProvider.System);
        Assert.IsType<WhiteBitClient>(client);
        Assert.Equal(ExchangeKind.WhiteBit, client.Exchange);
        Assert.True(client.SupportsWithdrawal);
    }

    [Fact]
    public void A_key_without_a_secret_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Descriptor.CreateClient(new FakeHttp().Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.WhiteBit,
            Credentials = new ExchangeCredentials("key123", "")
        }, TimeProvider.System));
    }
}
