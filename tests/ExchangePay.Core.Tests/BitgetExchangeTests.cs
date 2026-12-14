using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Bitget;

namespace ExchangePay.Core.Tests;

public class BitgetExchangeTests
{
    private static readonly ExchangeDescriptor Descriptor = BitgetExchange.Descriptor;

    private static ExchangeConnectionOptions Options(string? passphrase = "passphrase") => new()
    {
        Exchange = ExchangeKind.Bitget,
        Credentials = new ExchangeCredentials("key", "c2VjcmV0", passphrase)
    };

    [Fact]
    public void Describes_bitget()
    {
        Assert.Equal(ExchangeKind.Bitget, Descriptor.Kind);
        Assert.Equal("bitget", Descriptor.Id);
        Assert.Equal("Bitget", Descriptor.DisplayName);
        Assert.True(Descriptor.RequiresPassphrase);
        // A transfer from another Bitget user is listed without a usable network.
        Assert.False(Descriptor.NetworkKnownForEveryDeposit);
        // The stream reports a new balance, not the deposit.
        Assert.Equal(PushSupport.Hint, Descriptor.Push);
        Assert.NotNull(Descriptor.CreatePushClient);
        Assert.Null(Descriptor.Webhook);
        Assert.True(Descriptor.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Equal("Bitget UID", Descriptor.InternalTransferIdLabel);
        Assert.NotEmpty(Descriptor.KeyHints);
        Assert.Same(BitgetChains.Map, Descriptor.Chains);
        Assert.Equal(Descriptor.Id, Assert.IsType<BitgetTickerSource>(Descriptor.Tickers).Id);
    }

    [Fact]
    public void Has_one_site_with_a_private_stream()
    {
        var region = Assert.Single(Descriptor.Regions);
        Assert.Equal("global", region.Id);
        Assert.Equal(new Uri("https://api.bitget.com"), region.RestBase);
        Assert.Equal(new Uri("wss://ws.bitget.com/v2/ws/private"), region.WebSocketBase);
        Assert.Same(region, Descriptor.ResolveRegion(null));
        Assert.Equal(region.RestBase, Descriptor.ResolveRestBase(Options()));
        Assert.Equal(region.WebSocketBase, Descriptor.ResolveWebSocketBase(Options()));
    }

    [Fact]
    public void Creates_its_client_and_its_push_client()
    {
        var client = Descriptor.CreateClient(new HttpClient(new FakeHttp()), Options(), TimeProvider.System);
        Assert.IsType<BitgetClient>(client);
        Assert.Equal(ExchangeKind.Bitget, client.Exchange);
        Assert.True(client.SupportsWithdrawal);

        var push = Descriptor.CreatePushClient!(new PushClientContext(Options(), new FakeConnector(), new HttpClient(new FakeHttp()), TimeProvider.System));
        Assert.IsType<BitgetPushClient>(push);
        Assert.False(push.IsConnected);
        Assert.Null(push.LastError);
    }

    [Fact]
    public void A_key_without_its_passphrase_gets_no_client()
    {
        Assert.Throws<ArgumentException>(() => Descriptor.CreateClient(new HttpClient(new FakeHttp()), Options(passphrase: null), TimeProvider.System));
    }

    [Theory]
    // The names of Bitget's own coin list, in the spellings it uses from coin to coin.
    [InlineData("ERC20", "ethereum")]
    [InlineData("erc20", "ethereum")]
    [InlineData("ETH", "ethereum")]
    [InlineData("TRC20", "tron")]
    [InlineData("TRX", "tron")]
    [InlineData("BEP20", "bsc")]
    [InlineData("ArbitrumOne", "arbitrum")]
    [InlineData("SOL", "solana")]
    [InlineData("Optimism", "optimism")]
    [InlineData("OPTIMISM", "optimism")]
    [InlineData("Polygon", "polygon")]
    [InlineData("POLYGON", "polygon")]
    [InlineData("AVAXC-Chain", "avalanche-c")]
    [InlineData("TON", "ton")]
    [InlineData("Aptos", "aptos")]
    [InlineData("Plasma", "plasma")]
    [InlineData("BASE", "base")]
    [InlineData("zkSyncEra", "zksync-era")]
    [InlineData("Starknet", "starknet")]
    [InlineData("LINEA", "linea")]
    [InlineData("SCROLL", "scroll")]
    [InlineData("SONIC", "sonic")]
    [InlineData("Monad", "monad")]
    [InlineData("BTC", "bitcoin")]
    [InlineData("LTC", "litecoin")]
    [InlineData("XRP", "xrp")]
    [InlineData("DOGE", "dogecoin")]
    [InlineData("LIGHTNING", "lightning")]
    public void Maps_its_chain_names_to_networks(string chain, string networkId)
    {
        Assert.Equal(networkId, BitgetChains.Map.Resolve("USDT", chain));
        Assert.True(NetworkCatalog.IsKnown(networkId));
    }

    [Theory]
    [InlineData("Morph", "x-morph")]
    [InlineData("SEIEVM", "x-seievm")]
    [InlineData("ARC", "x-arc")]
    [InlineData("Robinhood", "x-robinhood")]
    public void A_name_it_does_not_know_keeps_a_stable_id_of_its_own(string chain, string networkId)
    {
        Assert.Equal(networkId, BitgetChains.Map.Resolve("USDC", chain));
        Assert.True(NetworkCatalog.IsFallback(networkId));
    }
}
