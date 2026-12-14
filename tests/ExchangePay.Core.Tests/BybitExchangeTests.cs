using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Bybit;

namespace ExchangePay.Core.Tests;

public class BybitExchangeTests
{
    private static readonly ExchangeDescriptor Descriptor = BybitExchange.Descriptor;

    private static ExchangeConnectionOptions Options(string? region = null) => new()
    {
        Exchange = ExchangeKind.Bybit,
        Credentials = new ExchangeCredentials("key", "c2VjcmV0"),
        Region = region
    };

    [Fact]
    public void Describes_bybit()
    {
        Assert.Equal(ExchangeKind.Bybit, Descriptor.Kind);
        Assert.Equal("bybit", Descriptor.Id);
        Assert.Equal("Bybit", Descriptor.DisplayName);
        Assert.False(Descriptor.RequiresPassphrase);
        // A transfer from another Bybit user is listed without a network.
        Assert.False(Descriptor.NetworkKnownForEveryDeposit);
        // No stream reports a deposit to the Funding wallet, and there is no webhook.
        Assert.Equal(PushSupport.None, Descriptor.Push);
        Assert.Null(Descriptor.CreatePushClient);
        Assert.Null(Descriptor.Webhook);
        Assert.True(Descriptor.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Equal("Bybit UID", Descriptor.InternalTransferIdLabel);
        Assert.NotEmpty(Descriptor.KeyHints);
        Assert.Same(BybitChains.Map, Descriptor.Chains);
        Assert.Equal(Descriptor.Id, Assert.IsType<BybitTickerSource>(Descriptor.Tickers).Id);
    }

    [Fact]
    public void The_global_site_comes_first_and_every_site_has_a_host_of_its_own()
    {
        var regions = Descriptor.Regions;
        Assert.Equal("global", regions[0].Id);
        Assert.Equal(new Uri("https://api.bybit.com"), regions[0].RestBase);
        Assert.Same(regions[0], Descriptor.ResolveRegion(null));
        Assert.Equal(regions.Count, regions.Select(r => r.Id).Distinct().Count());
        Assert.Equal(regions.Count, regions.Select(r => r.RestBase.Host).Distinct().Count());
        Assert.All(regions, r =>
        {
            Assert.Equal(r.Id.ToLowerInvariant(), r.Id);
            Assert.NotEmpty(r.DisplayName);
            Assert.Equal(Uri.UriSchemeHttps, r.RestBase.Scheme);
            Assert.Equal("/", r.RestBase.AbsolutePath);
            Assert.Null(r.WebSocketBase);
        });
    }

    [Theory]
    [InlineData("global", "api.bybit.com")]
    [InlineData("bytick", "api.bytick.com")]
    [InlineData("eu", "api.bybit.eu")]
    [InlineData("tr", "api.bybit.tr")]
    [InlineData("TR", "api.bybit.tr")]
    [InlineData("kz", "api.bybit.kz")]
    [InlineData("ge", "api.bybitgeorgia.ge")]
    [InlineData("ae", "api.bybit.ae")]
    [InlineData("id", "api.bybit.id")]
    [InlineData("jp", "api.manepa.jp")]
    [InlineData("hk", "api.spark-fintech.com")]
    public void Each_regional_site_resolves_to_its_documented_host(string region, string host)
    {
        Assert.Equal(host, Descriptor.ResolveRestBase(Options(region)).Host);
        Assert.Null(Descriptor.ResolveWebSocketBase(Options(region)));
    }

    [Fact]
    public void Creates_its_client_for_any_region_and_refuses_an_unknown_one()
    {
        foreach (var region in Descriptor.Regions)
        {
            var client = Descriptor.CreateClient(new HttpClient(new FakeHttp()), Options(region.Id), TimeProvider.System);
            Assert.IsType<BybitClient>(client);
            Assert.Equal(ExchangeKind.Bybit, client.Exchange);
            Assert.True(client.SupportsWithdrawal);
        }
        Assert.Throws<ArgumentException>(() => Descriptor.CreateClient(new HttpClient(new FakeHttp()), Options("mars"), TimeProvider.System));
    }

    [Theory]
    // Codes from Bybit's own examples.
    [InlineData("TRX", "tron")]
    [InlineData("ETH", "ethereum")]
    [InlineData("SOL", "solana")]
    [InlineData("MANTLE", "mantle")]
    // Codes other sources give for the coin list.
    [InlineData("BSC", "bsc")]
    [InlineData("ARBI", "arbitrum")]
    [InlineData("MATIC", "polygon")]
    [InlineData("OP", "optimism")]
    [InlineData("BASE", "base")]
    [InlineData("TON", "ton")]
    [InlineData("CAVAX", "avalanche-c")]
    [InlineData("APTOS", "aptos")]
    [InlineData("PLASMA", "plasma")]
    [InlineData("BTC", "bitcoin")]
    [InlineData("LTC", "litecoin")]
    [InlineData("XRP", "xrp")]
    [InlineData("DOGE", "dogecoin")]
    [InlineData("trx", "tron")]
    public void Maps_its_chain_codes_to_networks(string chain, string networkId)
    {
        Assert.Equal(networkId, BybitChains.Map.Resolve("USDT", chain));
        Assert.True(NetworkCatalog.IsKnown(networkId));
    }

    [Fact]
    public void A_code_it_does_not_know_keeps_a_stable_id_of_its_own()
    {
        var id = BybitChains.Map.Resolve("USDT", "SOMENEWCHAIN");
        Assert.Equal("x-somenewchain", id);
        Assert.True(NetworkCatalog.IsFallback(id));
        Assert.Null(BybitChains.Map.ResolveOrNull("USDT", ""));
    }
}
