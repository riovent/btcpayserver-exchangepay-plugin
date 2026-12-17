using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;

namespace ExchangePay.Core.Tests;

public class CatalogTests
{
    [Fact]
    public void Built_in_assets_are_valid_and_unique()
    {
        var catalog = new AssetCatalog();
        Assert.Equal(AssetCatalog.BuiltIn.Count, catalog.All.Count);
        Assert.All(catalog.All, a =>
        {
            Assert.InRange(a.Code.Length, 1, AssetCatalog.MaxCodeLength);
            Assert.True(char.IsAsciiLetterUpper(a.Code[0]), a.Code);
            Assert.InRange(a.ExactDecimals, 0, a.Decimals);
        });
        Assert.NotNull(catalog.Find("usdt"));
        Assert.True(catalog.Find("USDT")!.UsdPegged);
    }

    [Fact]
    public void Extra_assets_are_read_from_configuration()
    {
        var extra = AssetCatalog.ParseExtra("arkm, PENDLE:8:2; MYCOIN:6:1:My Coin");
        Assert.Equal(["ARKM", "PENDLE", "MYCOIN"], extra.Select(a => a.Code));
        Assert.Equal(new AssetDefinition("MYCOIN", "My Coin", 6, 1), extra[2]);
        var catalog = new AssetCatalog(extra);
        Assert.True(catalog.Contains("ARKM"));
        // A built-in asset is never replaced.
        Assert.Equal(6, new AssetCatalog(AssetCatalog.ParseExtra("USDT:2:1")).Find("USDT")!.Decimals);
    }

    [Fact]
    public void Codes_the_host_uses_for_something_else_are_left_out()
    {
        var catalog = new AssetCatalog(AssetCatalog.ParseExtra("TRY:2:2, ARKM"), ["mnt", "TRY", "EUR"]);
        Assert.False(catalog.Contains("MNT"));
        Assert.False(catalog.Contains("TRY"));
        Assert.True(catalog.Contains("ARKM"));
        Assert.True(catalog.Contains("USDT"));
        Assert.Equal(["MNT", "TRY"], catalog.Excluded);
        Assert.Equal(AssetCatalog.BuiltIn.Count, catalog.All.Count);
        Assert.Empty(new AssetCatalog().Excluded);
        Assert.True(new AssetCatalog().Contains("MNT"));
    }

    [Theory]
    [InlineData("1INCH")]
    [InlineData("TOO-LONG-CODE")]
    [InlineData("A B")]
    [InlineData("ABC:3:5")]
    [InlineData("X")]
    [InlineData("x:8:2")]
    public void Bad_extra_assets_are_rejected(string value) =>
        Assert.Throws<FormatException>(() => AssetCatalog.ParseExtra(value));

    [Fact]
    public void Network_ids_are_unique_and_lower_case()
    {
        var ids = NetworkCatalog.All.Select(n => n.Id).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Equal(id.ToLowerInvariant(), id));
        Assert.All(ids, id => Assert.False(NetworkCatalog.IsFallback(id)));
    }

    [Fact]
    public void Networks_are_found_by_id_and_common_name()
    {
        Assert.Equal("tron", NetworkCatalog.Find("TRC20")!.Id);
        Assert.Equal("bsc", NetworkCatalog.Find("bep20")!.Id);
        Assert.Equal("ethereum", NetworkCatalog.Find("ethereum")!.Id);
        Assert.Null(NetworkCatalog.Find("no-such-chain"));
        Assert.True(NetworkCatalog.Find("xrp")!.HasMemo);
    }

    [Fact]
    public void Unknown_codes_get_a_stable_id_of_their_own()
    {
        Assert.Equal("x-newchain-2", NetworkCatalog.FallbackId("NewChain (2)"));
        Assert.True(NetworkCatalog.IsFallback("x-newchain-2"));
        Assert.Equal("Brand New", NetworkCatalog.DisplayName("x-newchain-2", "Brand New"));
        Assert.Equal("NEWCHAIN-2", NetworkCatalog.DisplayName("x-newchain-2"));
    }

    [Fact]
    public void Chain_map_uses_aliases_then_the_catalog_then_a_fallback()
    {
        var map = new ChainMap(new Dictionary<string, string> { ["TRX"] = "tron" },
            (asset, chain) => chain.StartsWith(asset + "-", StringComparison.OrdinalIgnoreCase) ? chain[(asset.Length + 1)..] : chain);
        Assert.Equal("tron", map.Resolve("USDT", "trx"));
        Assert.Equal("tron", map.Resolve("USDT", "USDT-TRX"));
        Assert.Equal("tron", map.Resolve("USDT", "USDT-TRC20"));
        Assert.Equal("x-brandnew", map.Resolve("USDT", "BrandNew"));
        Assert.Null(map.ResolveOrNull("USDT", ""));
        Assert.Throws<ArgumentException>(() => new ChainMap(new Dictionary<string, string> { ["A"] = "not-a-network" }));
    }

    [Fact]
    public void Every_exchange_is_registered_once_with_a_working_descriptor()
    {
        Assert.Equal(ExchangeRegistry.All.Count, ExchangeRegistry.All.Select(d => d.Id).Distinct().Count());
        Assert.Equal(ExchangeRegistry.All.Count, ExchangeRegistry.All.Select(d => d.Kind).Distinct().Count());
        Assert.All(ExchangeRegistry.All, d =>
        {
            Assert.Equal(d.Id.ToLowerInvariant(), d.Id);
            Assert.NotEmpty(d.Regions);
            Assert.All(d.Regions, r => Assert.Equal(Uri.UriSchemeHttps, r.RestBase.Scheme));
            Assert.All(d.Regions.Where(r => r.WebSocketBase is not null), r => Assert.Equal(Uri.UriSchemeWss, r.WebSocketBase!.Scheme));
            Assert.Equal(d.Push != PushSupport.None, d.CreatePushClient is not null);
            Assert.Same(d, ExchangeRegistry.Find(d.Id));
            Assert.Same(d, ExchangeRegistry.Get(d.Kind));
            if (d.Tickers is { } tickers)
                Assert.Equal(d.Id, tickers.Id);
            var client = ExchangeRegistry.CreateClient(new HttpClient(new FakeHttp()), new ExchangeConnectionOptions
            {
                Exchange = d.Kind,
                Credentials = new ExchangeCredentials("key", "c2VjcmV0", "passphrase")
            });
            Assert.Equal(d.Kind, client.Exchange);
        });
    }

    [Fact]
    public void Only_the_exchange_whose_markets_go_by_the_holder_s_country_asks_for_the_country()
    {
        Assert.Equal(["kraken"], ExchangeRegistry.All.Where(d => d.WantsCountry).Select(d => d.Id));
    }

    [Fact]
    public async Task An_exchange_asks_for_the_country_exactly_when_its_client_passes_the_country_on()
    {
        var wrong = new List<string>();
        foreach (var descriptor in ExchangeRegistry.All)
        {
            // No answer is prepared: what counts is what the client asks the exchange.
            var http = new FakeHttp();
            var client = descriptor.CreateClient(http.Client(), new ExchangeConnectionOptions
            {
                Exchange = descriptor.Kind,
                Credentials = new ExchangeCredentials("key", "c2VjcmV0", "passphrase"),
                Country = "DE"
            }, TimeProvider.System);
            try
            {
                // Two assets every account may trade, wherever its holder lives.
                await client.GetSpotMarketAsync("ETH", "USDC");
            }
            catch (Exception)
            {
                // The fake has no answer for any request, and an exchange without trading has no market.
            }

            var passedOn = http.Requests.Any(r => r.Uri.Query.Contains("country", StringComparison.OrdinalIgnoreCase) ||
                                                  r.Body.Contains("country", StringComparison.OrdinalIgnoreCase));
            if (descriptor.WantsCountry != passedOn)
                wrong.Add($"{descriptor.Id} asks for the country: {descriptor.WantsCountry}. Its client passes one on: {passedOn}.");
        }
        Assert.Empty(wrong);
    }

    [Fact]
    public void Only_the_exchange_that_may_ask_for_a_second_factor_before_a_sale_says_so()
    {
        Assert.Equal(["coinbase"], ExchangeRegistry.All.Where(d => d.SecondFactorMayBeAsked).Select(d => d.Id));
    }

    [Fact]
    public void What_a_form_asks_of_one_exchange_is_asked_of_no_exchange_unless_its_descriptor_says_so()
    {
        // A descriptor that sets nothing asks for nothing: a new exchange gets neither question by itself.
        var plain = ExchangeRegistry.All.First(d => !d.WantsCountry && !d.SecondFactorMayBeAsked) with { };
        Assert.False(plain.WantsCountry);
        Assert.False(plain.SecondFactorMayBeAsked);
        Assert.True((plain with { WantsCountry = true }).WantsCountry);
        Assert.True((plain with { SecondFactorMayBeAsked = true }).SecondFactorMayBeAsked);
    }
}
