using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Kraken;

namespace ExchangePay.Core.Tests;

public class KrakenClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    // The private key of the example in Kraken's authentication guide.
    private const string Secret = "kQH5HW/8p1uGOVjbgWA7FunAmGO8lsSUXNsu3eow76sz84Q18fWxnyRzBHCd3pd5nE9qa99HAZtuZuj6F1huXg==";

    private static KrakenClient Create(FakeHttp http, IReadOnlyCollection<string>? catalogueAssets = null, List<TimeSpan>? waits = null,
        bool unhurried = false) =>
        new(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Kraken,
            Credentials = new ExchangeCredentials("key123", Secret),
            UnhurriedCatalogue = unhurried
        }, new FixedTime(Now), catalogueAssets)
        {
            // The catalogue's pauses are recorded, never waited for.
            CatalogueWait = (delay, _) =>
            {
                waits?.Add(delay);
                return Task.CompletedTask;
            }
        };

    private static string Ok(string result) => $$"""{"error":[],"result":{{result}}}""";

    private static string BodyOf(HttpRequestMessage request) => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();

    private static string Field(RecordedRequest request, string name) =>
        System.Web.HttpUtility.ParseQueryString(request.Body)[name] ?? throw new KeyNotFoundException(name);

    private static bool HasField(RecordedRequest request, string name) =>
        System.Web.HttpUtility.ParseQueryString(request.Body)[name] is not null;

    [Fact]
    public void Signature_matches_published_example()
    {
        // Example from Kraken's REST authentication guide.
        var signature = KrakenSigner.Sign(Secret, "/0/private/AddOrder", "1616492376594",
            "nonce=1616492376594&ordertype=limit&pair=XBTUSD&price=37500&type=buy&volume=1.25");
        Assert.Equal("4/dpxb3iT4tp/ZCVEwSnEsLxx0bqyhLpdfOpc6fn7OR8+UClSV5n9E6aSS8MPtnRfp32bAb0nmbRn6H8ndwLUQ==", signature);
    }

    [Fact]
    public void A_private_key_that_is_not_base64_is_refused_without_repeating_it()
    {
        var ex = Assert.Throws<ArgumentException>(() => KrakenSigner.Sign("not*base64*at*all", "/0/private/Balance", "1", "nonce=1"));
        Assert.DoesNotContain("not*base64", ex.Message);
    }

    [Fact]
    public async Task Private_requests_are_form_posts_signed_over_path_nonce_and_body()
    {
        var http = new FakeHttp().On("/0/private/BalanceEx", Ok("{}"));
        var client = Create(http);
        await client.GetBalancesAsync(null);
        await client.GetBalancesAsync(null);

        var first = http.Requests[0];
        Assert.Equal(HttpMethod.Post, first.Method);
        Assert.Equal("https://api.kraken.com/0/private/BalanceEx", first.Uri.ToString());
        Assert.Equal("", first.Uri.Query);
        Assert.Equal("key123", first.Headers["API-Key"]);
        Assert.StartsWith("nonce=", first.Body);
        var nonce = Field(first, "nonce");
        Assert.True(long.Parse(nonce) >= Now.ToUnixTimeMilliseconds());
        Assert.Equal(KrakenSigner.Sign(Secret, "/0/private/BalanceEx", nonce, first.Body), first.Headers["API-Sign"]);

        // The clock stands still between the two calls; the nonce must rise all the same.
        Assert.True(long.Parse(Field(http.Requests[1], "nonce")) > long.Parse(nonce));
        Assert.DoesNotContain(Secret, first.Body);
    }

    [Fact]
    public void The_nonce_never_goes_back()
    {
        var a = KrakenClient.NextNonce(Now.ToUnixTimeMilliseconds());
        var b = KrakenClient.NextNonce(Now.ToUnixTimeMilliseconds() - 60_000);
        var c = KrakenClient.NextNonce(Now.ToUnixTimeMilliseconds());
        Assert.True(b > a);
        Assert.True(c > b);
    }

    [Fact]
    public async Task Reads_key_permissions_from_a_list_of_names()
    {
        var http = new FakeHttp().On("/0/private/GetApiKeyInfo",
            Ok("""{"permissions":["query-funds","add-funds","create-ws-token"],"ip_allowlist":["203.0.113.7"],"nonce_window":0}"""));
        var account = await Create(http).GetAccountAsync();

        // Kraken has no call that names the account.
        Assert.Null(account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.False(account.Permissions.CanWithdraw);
        Assert.False(account.Permissions.CanTrade);
        Assert.True(account.Permissions.IpRestricted);
        Assert.Empty(account.Permissions.Notes);
        Assert.Equal("/0/private/GetApiKeyInfo", Assert.Single(http.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public void Reads_key_permissions_from_an_object_of_switches()
    {
        using var doc = JsonDocument.Parse(
            """{"permissions":{"query-funds":true,"withdraw-funds":true,"add-withdraw-address":true,"create-orders":true,"query-ledger":false},"ip_allowlist":[]}""");
        var report = KrakenClient.ParsePermissions(doc.RootElement);
        Assert.True(report.CanRead);
        Assert.True(report.CanWithdraw);
        Assert.True(report.CanTrade);
        Assert.False(report.IpRestricted);
        Assert.Contains(report.Notes, n => n.Contains("withdrawal addresses"));
    }

    [Fact]
    public void Unknown_permissions_leave_trading_open_and_are_named()
    {
        using var doc = JsonDocument.Parse("""{"permissions":["query-funds","something-new"]}""");
        var report = KrakenClient.ParsePermissions(doc.RootElement);
        Assert.Null(report.CanTrade);
        Assert.Null(report.IpRestricted);
        Assert.Contains(report.Notes, n => n.Contains("something-new"));

        using var empty = JsonDocument.Parse("{}");
        var silent = KrakenClient.ParsePermissions(empty.RootElement);
        Assert.Null(silent.CanRead);
        Assert.Null(silent.CanWithdraw);
        Assert.Single(silent.Notes);
    }

    private const string Assets = """
        {
          "XXBT":{"aclass":"currency","altname":"XBT","decimals":10,"display_decimals":5,"collateral_value":1.0,"status":"enabled"},
          "XETH":{"aclass":"currency","altname":"ETH","decimals":10,"display_decimals":5,"status":"deposit_only"},
          "USDT":{"aclass":"currency","altname":"USDT","decimals":8,"display_decimals":4,"status":"enabled"},
          "XBT.M":{"aclass":"currency","altname":"XBT.M","decimals":10,"display_decimals":5,"status":"enabled"},
          "ZUSD":{"aclass":"currency","altname":"USD","decimals":4,"display_decimals":2,"status":"enabled"},
          "ADA":{"aclass":"currency","altname":"ADA","decimals":8,"display_decimals":6,"status":"enabled"},
          "SOL":{"aclass":"currency","altname":"SOL","decimals":10,"display_decimals":5,"status":"funding_temporarily_disabled"}
        }
        """;

    // The first two entries are the example of Kraken's reference.
    private const string BitcoinMethods = """
        [
          {"method":"Bitcoin","limit":false,"fee":"0.0000000000","gen-address":true,"minimum":"0.00010000"},
          {"method":"Bitcoin Lightning","limit":false,"fee":"0.00000000","minimum":"0.00001000"}
        ]
        """;

    private const string TetherMethods = """
        [
          {"method":"Tether USD (ERC20)","limit":false,"fee":"0","gen-address":true,"minimum":"2.5"},
          {"method":"USDT - Ethereum (Unified)","limit":false,"gen-address":true,"minimum":"2.5"},
          {"method":"Tether USD (TRC20)","limit":"1000000","gen-address":true,"minimum":"2"},
          {"method":"USDT - Arbitrum (Unified)","limit":false,"gen-address":true,"minimum":"2.5"},
          {"method":"Brand New Chain","limit":false,"gen-address":true,"minimum":1}
        ]
        """;

    // The Bitcoin entries are the example of Kraken's reference.
    private const string WithdrawMethods = """
        [
          {"asset":"XXBT","method":"Bitcoin","method_id":"12fca2ad-edae-4d8c-acbb-4a424c1fbdeb","network":"Bitcoin",
           "network_id":"ee9d686d-aeb6-4e61-9d83-448e3a7511f3","minimum":"0.0004",
           "fee":{"aclass":"currency","asset":"XXBT","fee":"0.00001500"}},
          {"asset":"XXBT","method":"Bitcoin Lightning","method_id":"1ac8da36-8eec-4ed0-977a-82e4b50f2e49","network":"Lightning",
           "network_id":"03ed9b12-29f1-4dc3-8d05-bd58e3798518","minimum":"0.00001",
           "fee":{"aclass":"currency","asset":"XXBT","fee":"0","fee_percentage":"0.1"}},
          {"asset":"USDT","method":"Tether USD (TRC20)","network":"Tron","minimum":"5","fee":{"aclass":"currency","asset":"USDT","fee":"2.5"}},
          {"asset":"USDT","method":"USDT - Ethereum (Unified)","network":"Ethereum","minimum":"10","fee":{"aclass":"currency","asset":"USDT","fee":"4"}},
          {"asset":"USDT","method":"USDT - Arbitrum (Unified)","network":"Arbitrum One","minimum":"5","fee":{"aclass":"currency","asset":"USDT","fee":"1","fee_percentage":"0.1"}}
        ]
        """;

    private static FakeHttp CatalogueHttp(string? withdrawMethods = WithdrawMethods) => new FakeHttp()
        .On("/0/public/Assets", Ok(Assets))
        .On(r => r.RequestUri!.AbsolutePath != "/0/private/DepositMethods" ? null : BodyOf(r) switch
        {
            var b when b.Contains("asset=XBT") => Ok(BitcoinMethods),
            var b when b.Contains("asset=USDT") => Ok(TetherMethods),
            var b when b.Contains("asset=ETH") => Ok("""[{"method":"Ether (Hex)","limit":false,"gen-address":true,"minimum":"0.004"}]"""),
            var b when b.Contains("asset=SOL") => """{"error":["EGeneral:Invalid arguments:asset"]}""",
            _ => """{"error":["EFunding:Unknown asset"]}"""
        })
        .On("/0/private/WithdrawMethods", withdrawMethods is null ? """{"error":["EGeneral:Permission denied"]}""" : Ok(withdrawMethods));

    [Fact]
    public async Task Lists_the_networks_of_the_configured_assets_with_limits()
    {
        var http = CatalogueHttp();
        var networks = await Create(http).GetAssetNetworksAsync();

        // Bitcoin goes by BTC; Kraken's own code is kept beside it. Lightning has no address to hand out.
        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Equal("XBT", btc.ExchangeAsset);
        Assert.Equal("Bitcoin", btc.Chain);
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.Equal(0.0001m, btc.MinDeposit);
        Assert.Equal(0.000015m, btc.WithdrawFee);
        Assert.Equal(0.0004m, btc.WithdrawMin);
        Assert.Equal(10, btc.WithdrawPrecision);
        Assert.True(btc.DepositEnabled);
        Assert.True(btc.WithdrawEnabled);
        Assert.DoesNotContain(networks, n => n.Chain.Contains("Lightning"));

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["arbitrum", "ethereum", "tron", "x-brand-new-chain"], usdt.Keys.Order());
        // The old and the Unified name mean the same network; the Unified one is the one to offer.
        Assert.Equal("USDT - Ethereum (Unified)", usdt["ethereum"].Chain);
        Assert.Null(usdt["ethereum"].ExchangeAsset);
        Assert.Equal(4m, usdt["ethereum"].WithdrawFee);
        Assert.Equal(10m, usdt["ethereum"].WithdrawMin);
        Assert.Equal("Tether USD (TRC20)", usdt["tron"].Chain);
        Assert.Equal(2m, usdt["tron"].MinDeposit);
        Assert.Equal(2.5m, usdt["tron"].WithdrawFee);
        // A fee with a percentage part is not a flat fee.
        Assert.Null(usdt["arbitrum"].WithdrawFee);
        Assert.Equal(5m, usdt["arbitrum"].WithdrawMin);
        Assert.Equal(1m, usdt["x-brand-new-chain"].MinDeposit);
        Assert.Null(usdt["x-brand-new-chain"].WithdrawFee);

        var eth = Assert.Single(networks, n => n.Asset == "ETH");
        Assert.Equal("ethereum", eth.NetworkId);
        Assert.Equal("Ether (Hex)", eth.Chain);
        Assert.True(eth.DepositEnabled);
        Assert.False(eth.WithdrawEnabled);

        // National currencies, staked variants and assets outside the configured list are not asked about.
        // SOL is asked about and has no method for this account.
        Assert.Equal(["BTC", "ETH", "USDT"], networks.Select(n => n.Asset).Distinct().Order());
        var asked = http.Requests.Where(r => r.Uri.AbsolutePath == "/0/private/DepositMethods").Select(r => Field(r, "asset")).Order();
        Assert.Equal(["ETH", "SOL", "USDT", "XBT"], asked);
        Assert.Equal(HttpMethod.Get, http.Requests[0].Method);
        Assert.False(http.Requests[0].Headers.ContainsKey("API-Key"));

        // Kraken names funding methods ("Tether USD (TRC20)"), not networks and not assets. A method's
        // name is no network name where the plugin's list knows the network, and nothing names the asset.
        Assert.All(networks, n => Assert.Null(n.AssetName));
        Assert.All(networks.Where(n => !n.NetworkId.StartsWith("x-", StringComparison.Ordinal)), n => Assert.Null(n.ChainName));
        // For a network the list does not know, the method's name is all there is to show.
        Assert.Equal("Brand New Chain", usdt["x-brand-new-chain"].ChainName);
    }

    [Fact]
    public async Task The_catalogue_works_without_the_withdraw_permission()
    {
        var networks = await Create(CatalogueHttp(withdrawMethods: null)).GetAssetNetworksAsync();
        Assert.NotEmpty(networks);
        Assert.All(networks, n => Assert.Null(n.WithdrawFee));
    }

    [Fact]
    public async Task A_rate_limit_on_the_withdrawal_methods_is_not_taken_for_a_missing_permission()
    {
        var http = new FakeHttp()
            .On("/0/public/Assets", Ok(Assets))
            .On("/0/private/DepositMethods", Ok(BitcoinMethods))
            .On("/0/private/WithdrawMethods", """{"error":["EAPI:Rate limit exceeded"]}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetAssetNetworksAsync());
        Assert.True(ex.IsRateLimited);
    }

    [Fact]
    public async Task A_rate_limit_on_the_withdrawal_methods_is_asked_again_before_the_catalogue_gives_up()
    {
        var waits = new List<TimeSpan>();
        var http = new FakeHttp()
            .On("/0/public/Assets", Ok(Assets))
            .On("/0/private/DepositMethods", Ok(BitcoinMethods))
            .On("/0/private/WithdrawMethods", """{"error":["EAPI:Rate limit exceeded"]}""");
        await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http, waits: waits).GetAssetNetworksAsync());

        Assert.Equal(1 + KrakenClient.CatalogueRateLimitRetries, http.Requests.Count(r => r.Uri.AbsolutePath == "/0/private/WithdrawMethods"));
        Assert.Equal(Enumerable.Repeat(KrakenClient.CatalogueRateLimitPause, KrakenClient.CatalogueRateLimitRetries), waits);
    }

    [Fact]
    public async Task A_deposit_method_call_that_hits_the_rate_limit_is_asked_again_and_loses_nothing()
    {
        var waits = new List<TimeSpan>();
        var turnedAway = 0;
        var http = new FakeHttp()
            .On("/0/public/Assets", Ok(Assets))
            .On(r => r.RequestUri!.AbsolutePath == "/0/private/DepositMethods" && BodyOf(r).Contains("asset=USDT") && turnedAway++ == 0
                ? """{"error":["EAPI:Rate limit exceeded"]}"""
                : null)
            .On(r => r.RequestUri!.AbsolutePath != "/0/private/DepositMethods" ? null
                : BodyOf(r).Contains("asset=USDT") ? Ok(TetherMethods) : Ok(BitcoinMethods))
            .On("/0/private/WithdrawMethods", Ok(WithdrawMethods));

        var networks = await Create(http, ["BTC", "USDT"], waits).GetAssetNetworksAsync();

        Assert.Contains(networks, n => n is { Asset: "USDT", NetworkId: "tron" });
        Assert.Contains(networks, n => n is { Asset: "BTC", NetworkId: "bitcoin" });
        Assert.Equal([KrakenClient.CatalogueRateLimitPause], waits);
        Assert.Equal(2, http.Requests.Count(r => r.Uri.AbsolutePath == "/0/private/DepositMethods" && Field(r, "asset") == "USDT"));
    }

    [Fact]
    public async Task The_default_catalogue_goes_out_without_a_pause()
    {
        var waits = new List<TimeSpan>();
        var http = new FakeHttp()
            .On("/0/public/Assets", Ok(ManyAssets(KrakenClient.DefaultCatalogueAssets)))
            .On("/0/private/DepositMethods", Ok("""[{"method":"Some Chain","limit":false,"gen-address":true}]"""))
            .On("/0/private/WithdrawMethods", Ok("[]"));

        await Create(http, waits: waits).GetAssetNetworksAsync();

        Assert.Equal(KrakenClient.DefaultCatalogueAssets.Count, http.Requests.Count(r => r.Uri.AbsolutePath == "/0/private/DepositMethods"));
        Assert.Single(http.Requests, r => r.Uri.AbsolutePath == "/0/private/WithdrawMethods");
        Assert.Empty(waits);
    }

    [Fact]
    public async Task A_long_catalogue_is_spaced_out_after_the_first_calls()
    {
        var waits = new List<TimeSpan>();
        var wanted = KrakenClient.DefaultCatalogueAssets.Concat(["ADA", "DOT", "LINK", "ATOM"]).ToArray();
        var http = new FakeHttp()
            .On("/0/public/Assets", Ok(ManyAssets(wanted)))
            .On("/0/private/DepositMethods", Ok("""[{"method":"Some Chain","limit":false,"gen-address":true}]"""))
            .On("/0/private/WithdrawMethods", Ok("[]"));

        var networks = await Create(http, wanted, waits).GetAssetNetworksAsync();

        Assert.Equal(wanted.Order(), networks.Select(n => n.Asset).Distinct().Order());
        Assert.Equal(wanted.Length, http.Requests.Count(r => r.Uri.AbsolutePath == "/0/private/DepositMethods"));
        // Eleven calls at once, then one pause before each further asset and before the withdrawal methods.
        Assert.Equal(Enumerable.Repeat(KrakenClient.CataloguePace, wanted.Length - KrakenClient.CatalogueBurst + 1), waits);
    }

    [Fact]
    public async Task A_catalogue_nobody_waits_for_is_spaced_out_from_its_second_call()
    {
        var waits = new List<TimeSpan>();
        var http = new FakeHttp()
            .On("/0/public/Assets", Ok(ManyAssets(KrakenClient.DefaultCatalogueAssets)))
            .On("/0/private/DepositMethods", Ok("""[{"method":"Some Chain","limit":false,"gen-address":true}]"""))
            .On("/0/private/WithdrawMethods", Ok("[]"));

        var networks = await Create(http, waits: waits, unhurried: true).GetAssetNetworksAsync();

        Assert.Equal(KrakenClient.DefaultCatalogueAssets.Order(), networks.Select(n => n.Asset).Distinct().Order());
        // No burst: every private call but the first waits its turn, the withdrawal methods included.
        Assert.Equal(Enumerable.Repeat(KrakenClient.UnhurriedCataloguePace, KrakenClient.DefaultCatalogueAssets.Count), waits);
    }

    /// <summary>Kraken's public asset list for plain assets that go by their own code.</summary>
    private static string ManyAssets(IEnumerable<string> codes) =>
        "{" + string.Join(",", codes.Select(c =>
            $$"""
            "{{(c == "BTC" ? "XXBT" : c)}}":{"aclass":"currency","altname":"{{(c == "BTC" ? "XBT" : c)}}","decimals":8,"status":"enabled"}
            """)) + "}";

    [Fact]
    public async Task The_catalogue_asks_only_about_the_assets_it_was_given()
    {
        var http = CatalogueHttp();
        var networks = await Create(http, ["usdt"]).GetAssetNetworksAsync();
        Assert.All(networks, n => Assert.Equal("USDT", n.Asset));
        Assert.Equal("USDT", Field(Assert.Single(http.Requests, r => r.Uri.AbsolutePath == "/0/private/DepositMethods"), "asset"));
    }

    [Fact]
    public async Task A_bad_key_stops_the_catalogue()
    {
        var http = new FakeHttp()
            .On("/0/public/Assets", Ok(Assets))
            .On("/0/private/", """{"error":["EAPI:Invalid key"]}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetAssetNetworksAsync());
        Assert.True(ex.IsAuthenticationError);
    }

    [Theory]
    [InlineData("USDT", "USDT - Ethereum (Unified)", "ethereum")]
    [InlineData("USDT", "USDT - Arbitrum (Unified)", "arbitrum")]
    [InlineData("USDT", "USDT - Polygon (Unified)", "polygon")]
    [InlineData("USDC", "USDC - Ethereum (Unified)", "ethereum")]
    [InlineData("USDT", "Tether USD (ERC20)", "ethereum")]
    [InlineData("USDT", "Tether USD (TRC20)", "tron")]
    [InlineData("USDT", "Tether USD (Polygon)", "polygon")]
    [InlineData("USDT", "Arbitrum One Network", "arbitrum")]
    [InlineData("USDC", "USDC", "ethereum")]
    [InlineData("BTC", "Bitcoin", "bitcoin")]
    [InlineData("BTC", "Bitcoin Lightning", "lightning")]
    [InlineData("ETH", "Ether (Hex)", "ethereum")]
    [InlineData("XRP", "Ripple XRP", "xrp")]
    [InlineData("LTC", "Litecoin", "litecoin")]
    [InlineData("DOGE", "Dogecoin", "dogecoin")]
    [InlineData("SOL", "Solana", "solana")]
    [InlineData("TRX", "Tron", "tron")]
    [InlineData("USDT", "Some Chain (Beta)", "x-some-chain-beta")]
    public void Method_names_map_to_networks(string asset, string method, string networkId) =>
        Assert.Equal(networkId, KrakenChains.Map.Resolve(asset, method));

    [Theory]
    [InlineData("XXBT", "BTC")]
    [InlineData("XBT", "BTC")]
    [InlineData("XETH", "ETH")]
    [InlineData("XXDG", "DOGE")]
    [InlineData("XDG", "DOGE")]
    [InlineData("ZUSD", "USD")]
    [InlineData("USDT", "USDT")]
    [InlineData("XTZ", "XTZ")]
    [InlineData("ZETA", "ZETA")]
    public void Old_asset_codes_become_canonical(string kraken, string canonical) =>
        Assert.Equal(canonical, KrakenAssets.ToCanonical(kraken));

    // The example of Kraken's reference.
    private const string Addresses = """
        [
          {"address":"2N9fRkx5JTWXWHmXzZtvhQsufvoYRMq9ExV","expiretm":"0","new":true},
          {"address":"2NCpXUCEYr8ur9WXM1tAjZSem2w3aQeTcAo","expiretm":"0","new":true},
          {"address":"2Myd4eaAW96ojk38A2uDK4FbioCayvkEgVq","expiretm":"0"},
          {"address":"rLHzPsX3oXdzU2qP17kHCH2G4csZv1rAJh","expiretm":"0","new":true,"tag":"1361101127"},
          {"address":"krakenkraken","expiretm":"0","memo":"4150096490"}
        ]
        """;

    [Fact]
    public async Task Reads_the_existing_address_of_a_method()
    {
        var http = new FakeHttp().On("/0/private/DepositAddresses", Ok(Addresses));
        var address = await Create(http).GetDepositAddressAsync("BTC", "Bitcoin");

        Assert.Equal("BTC", address.Asset);
        Assert.Equal("Bitcoin", address.Chain);
        Assert.Equal("bitcoin", address.NetworkId);
        Assert.Equal("2N9fRkx5JTWXWHmXzZtvhQsufvoYRMq9ExV", address.Address);
        Assert.Null(address.Memo);

        var req = Assert.Single(http.Requests);
        Assert.Equal("XBT", Field(req, "asset"));
        Assert.Equal("Bitcoin", Field(req, "method"));
        Assert.False(HasField(req, "new"));
    }

    [Fact]
    public async Task Method_names_with_spaces_and_brackets_are_sent_encoded_and_signed_as_sent()
    {
        var http = new FakeHttp().On("/0/private/DepositAddresses", Ok("""[{"address":"0xca210f4121dc891c9154026c3ae3d1832a005048","expiretm":"0"}]"""));
        var address = await Create(http).GetDepositAddressAsync("USDT", "USDT - Ethereum (Unified)");
        Assert.Equal("ethereum", address.NetworkId);

        var req = Assert.Single(http.Requests);
        Assert.Equal("USDT - Ethereum (Unified)", Field(req, "method"));
        Assert.Equal(KrakenSigner.Sign(Secret, "/0/private/DepositAddresses", Field(req, "nonce"), req.Body), req.Headers["API-Sign"]);
    }

    [Theory]
    [InlineData("""[{"address":"rLHzPsX3oXdzU2qP17kHCH2G4csZv1rAJh","expiretm":"0","new":true,"tag":"1361101127"}]""", "1361101127")]
    [InlineData("""[{"address":"krakenkraken","expiretm":"0","memo":"4150096490"}]""", "4150096490")]
    public async Task Tag_and_memo_come_with_the_address(string addresses, string memo)
    {
        var http = new FakeHttp().On("/0/private/DepositAddresses", Ok(addresses));
        var address = await Create(http).GetDepositAddressAsync("XRP", "Ripple XRP");
        Assert.Equal(memo, address.Memo);
        Assert.Equal("xrp", address.NetworkId);
    }

    [Fact]
    public async Task An_address_that_expires_is_passed_over()
    {
        var http = new FakeHttp().On("/0/private/DepositAddresses",
            Ok("""[{"address":"old","expiretm":"1767225600"},{"address":"keeper","expiretm":0}]"""));
        Assert.Equal("keeper", (await Create(http).GetDepositAddressAsync("LTC", "Litecoin")).Address);
    }

    [Fact]
    public async Task Creates_an_address_only_when_the_method_has_none()
    {
        var http = new FakeHttp().On(r => r.RequestUri!.AbsolutePath != "/0/private/DepositAddresses" ? null
            : BodyOf(r).Contains("new=true") ? Ok("""[{"address":"TXfresh","expiretm":"0","new":true}]""") : Ok("[]"));
        var address = await Create(http).GetDepositAddressAsync("USDT", "Tether USD (TRC20)");

        Assert.Equal("TXfresh", address.Address);
        Assert.Equal("tron", address.NetworkId);
        Assert.Equal(2, http.Requests.Count);
        Assert.False(HasField(http.Requests[0], "new"));
        Assert.Equal("true", Field(http.Requests[1], "new"));
    }

    [Fact]
    public async Task No_address_at_all_is_an_error()
    {
        var http = new FakeHttp().On("/0/private/DepositAddresses", Ok("[]"));
        await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetDepositAddressAsync("USDT", "Tether USD (TRC20)"));
    }

    // The example of Kraken's reference.
    private const string Deposits = """
        [
          {"method":"Bitcoin","aclass":"currency","asset":"XXBT","refid":"FTQcuak-V6Za8qrWnhzTx67yYHz8Tg",
           "txid":"6544b41b607d8b2512baf801755a3a87b6890eacdb451be8a94059fb11f0a8d9","info":"2Myd4eaAW96ojk38A2uDK4FbioCayvkEgVq",
           "amount":"0.78125000","fee":"0.0000000000","time":1688992722,"status":"Success","status-prop":"return"},
          {"method":"Ether (Hex)","aclass":"currency","asset":"XETH","refid":"FTQcuak-V6Za8qrPnhsTx47yYLz8Tg",
           "txid":"0x339c505eba389bf2c6bebb982cc30c6d82d0bd6a37521fa292890b6b180affc0","info":"0xca210f4121dc891c9154026c3ae3d1832a005048",
           "amount":"0.1383862742","time":1688992722,"status":"Settled","status-prop":"onhold",
           "originators":["0x70b6343b104785574db2c1474b3acb3937ab5de7346a5b857a78ee26954e0e2d","0x5b32f6f792904a446226b17f607850d0f2f7533cdc35845bfe432b5b99f55b66"]}
        ]
        """;

    private static readonly DateTimeOffset SampleTime = DateTimeOffset.FromUnixTimeSeconds(1688992722);

    [Fact]
    public async Task Reads_every_asset_in_one_request()
    {
        // Without a cursor Kraken answers with the bare list.
        var http = new FakeHttp().On("/0/private/DepositStatus", Ok(Deposits));
        var query = new DepositQuery { From = SampleTime.AddHours(-1), To = SampleTime.AddHours(1) };
        var deposits = (await Create(http).GetDepositsAsync(query)).OrderBy(d => d.Asset).ToArray();

        Assert.Equal(2, deposits.Length);
        var btc = deposits[0];
        Assert.Equal("FTQcuak-V6Za8qrWnhzTx67yYHz8Tg", btc.DepositId);
        Assert.Equal("BTC", btc.Asset);
        Assert.Equal("Bitcoin", btc.Chain);
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.Equal(0.78125m, btc.Amount);
        Assert.Equal(0m, btc.Fee);
        Assert.Equal("6544b41b607d8b2512baf801755a3a87b6890eacdb451be8a94059fb11f0a8d9", btc.TxId);
        Assert.Equal("2Myd4eaAW96ojk38A2uDK4FbioCayvkEgVq", btc.Address);
        Assert.Equal(SampleTime, btc.Timestamp);
        Assert.False(btc.IsInternal);
        // Credited, then sent back by Kraken: not a payment.
        Assert.Equal(DepositState.Failed, btc.State);
        Assert.Equal("Success/return", btc.RawStatus);

        var eth = deposits[1];
        Assert.Equal("ETH", eth.Asset);
        Assert.Equal("Ether (Hex)", eth.Chain);
        Assert.Equal("ethereum", eth.NetworkId);
        Assert.Equal(0.1383862742m, eth.Amount);
        Assert.Null(eth.Fee);
        Assert.Equal(DepositState.Held, eth.State);
        Assert.Equal("Settled/onhold", eth.RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.False(HasField(req, "asset"));
        Assert.Equal(query.From.ToUnixTimeSeconds().ToString(), Field(req, "start"));
        Assert.Equal(query.To.ToUnixTimeSeconds().ToString(), Field(req, "end"));
        Assert.Equal("true", Field(req, "cursor"));
        Assert.Equal(KrakenClient.PageSize.ToString(), Field(req, "limit"));
    }

    [Theory]
    [InlineData("Initial", null, DepositState.Pending)]
    [InlineData("Pending", null, DepositState.Pending)]
    [InlineData("EarlyConfirmed", null, DepositState.Pending)]
    // Settled on the chain is not yet credited to the account.
    [InlineData("Settled", null, DepositState.Pending)]
    [InlineData("Success", null, DepositState.Settled)]
    [InlineData("Failure", null, DepositState.Failed)]
    [InlineData("SomethingNew", null, DepositState.Pending)]
    [InlineData("", null, DepositState.Pending)]
    [InlineData("Pending", "onhold", DepositState.Held)]
    [InlineData("Settled", "onhold", DepositState.Held)]
    [InlineData("Success", "onhold", DepositState.Held)]
    [InlineData("Success", "return", DepositState.Failed)]
    [InlineData("Settled", "return", DepositState.Failed)]
    [InlineData("Pending", "canceled", DepositState.Failed)]
    [InlineData("Success", "cancel-denied", DepositState.Settled)]
    [InlineData("Pending", "cancel-pending", DepositState.Pending)]
    [InlineData("Success", "something-new", DepositState.Pending)]
    [InlineData("Failure", "onhold", DepositState.Failed)]
    public void Maps_every_status(string status, string? property, DepositState expected) =>
        Assert.Equal(expected, KrakenClient.MapStatus(status, property));

    [Fact]
    public void The_fee_is_taken_off_the_credited_amount()
    {
        using var doc = JsonDocument.Parse(
            """{"method":"Tether USD (TRC20)","aclass":"currency","asset":"USDT","refid":"FT1","txid":"abc","info":"TXabc","amount":"100.00000000","fee":"1.50000000","time":1765540800,"status":"Success"}""");
        var record = KrakenClient.ParseDeposit(doc.RootElement, KrakenChains.Map)!;
        Assert.Equal(98.5m, record.Amount);
        Assert.Equal(1.5m, record.Fee);
        Assert.Equal(DepositState.Settled, record.State);
        Assert.Equal("Success", record.RawStatus);
        Assert.Equal("tron", record.NetworkId);
    }

    [Fact]
    public void A_deposit_without_a_transaction_hash_is_a_transfer_inside_kraken()
    {
        using var doc = JsonDocument.Parse(
            """{"method":"Bitcoin","aclass":"currency","asset":"XXBT","refid":"FT2","info":"2Myd4eaAW96ojk38A2uDK4FbioCayvkEgVq","amount":"0.01","fee":"0","time":1765540800,"status":"Success"}""");
        var record = KrakenClient.ParseDeposit(doc.RootElement, KrakenChains.Map)!;
        Assert.True(record.IsInternal);
        Assert.Null(record.TxId);

        // A record that names no method has no network, and none is made up.
        using var bare = JsonDocument.Parse("""{"asset":"USDT","refid":"FT3","amount":"5","time":1765540800,"status":"Pending"}""");
        var unnamed = KrakenClient.ParseDeposit(bare.RootElement, KrakenChains.Map)!;
        Assert.Null(unnamed.Chain);
        Assert.Null(unnamed.NetworkId);
    }

    [Fact]
    public void Deposits_of_national_currencies_are_left_out()
    {
        using var doc = JsonDocument.Parse(
            """{"method":"SEPA","aclass":"currency","asset":"ZEUR","refid":"FT4","amount":"100","fee":"0","time":1765540800,"status":"Success"}""");
        Assert.Null(KrakenClient.ParseDeposit(doc.RootElement, KrakenChains.Map));
    }

    private static string Row(int i, long time) =>
        $$"""{"method":"Tether USD (TRC20)","aclass":"currency","asset":"USDT","refid":"R{{i}}","txid":"t{{i}}","info":"TXabc","amount":"1","fee":"0","time":{{time}},"status":"Success"}""";

    [Fact]
    public async Task Pages_with_the_cursor_until_a_short_page()
    {
        var time = Now.ToUnixTimeSeconds() - 60;
        var full = string.Join(",", Enumerable.Range(0, KrakenClient.PageSize).Select(i => Row(i, time)));
        var http = new FakeHttp().On(r => BodyOf(r).Contains("cursor=true")
            ? Ok($$"""{"deposit":[{{full}}],"next_cursor":"page+2/="}""")
            : Ok($$"""{"deposit":[{{Row(1000, time)}}],"next_cursor":"page3"}"""));
        var deposits = await Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        Assert.Equal(KrakenClient.PageSize + 1, deposits.Count);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("page+2/=", Field(http.Requests[1], "cursor"));
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        var time = Now.ToUnixTimeSeconds() - 60;
        var full = string.Join(",", Enumerable.Range(0, KrakenClient.PageSize).Select(i => Row(i, time)));
        // Full pages, each with a cursor that was not seen before.
        var page = 0;
        var http = new FakeHttp().On(_ => Ok($$"""{"deposit":[{{full}}],"next_cursor":"page{{++page}}"}"""));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(KrakenClient.PageSize);
        Assert.Equal(ExchangeKind.Kraken, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count);
    }

    [Fact]
    public async Task A_cursor_that_comes_back_ends_the_paging()
    {
        var time = Now.ToUnixTimeSeconds() - 60;
        var full = string.Join(",", Enumerable.Range(0, KrakenClient.PageSize).Select(i => Row(i, time)));
        var http = new FakeHttp().On("/0/private/DepositStatus", Ok($$"""{"deposit":[{{full}}],"next_cursor":"same"}"""));
        await Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Records_outside_the_range_are_dropped()
    {
        var from = Now.AddHours(-1);
        var rows = string.Join(",",
            Row(1, from.ToUnixTimeSeconds() - 1), Row(2, from.ToUnixTimeSeconds()), Row(3, Now.ToUnixTimeSeconds()), Row(4, Now.ToUnixTimeSeconds() + 1));
        // The reference describes a single object under "deposit" for one record; both shapes are read.
        var http = new FakeHttp().On("/0/private/DepositStatus", Ok($$"""{"deposit":[{{rows}}],"next_cursor":null}"""));
        var deposits = await Create(http).GetDepositsAsync(new DepositQuery { From = from, To = Now });
        Assert.Equal(["R2", "R3"], deposits.Select(d => d.DepositId).Order());

        var single = new FakeHttp().On("/0/private/DepositStatus", Ok($$"""{"deposit":{{Row(7, Now.ToUnixTimeSeconds())}}}"""));
        Assert.Equal("R7", Assert.Single(await Create(single).GetDepositsAsync(new DepositQuery { From = from, To = Now })).DepositId);
    }

    [Theory]
    [InlineData("""{"error":["EGeneral:Permission denied"]}""", "EGeneral:Permission denied", "Permission denied", HttpStatusCode.Forbidden)]
    [InlineData("""{"error":["EAPI:Invalid key"]}""", "EAPI:Invalid key", "Invalid key", HttpStatusCode.Unauthorized)]
    [InlineData("""{"error":["EAPI:Invalid signature"]}""", "EAPI:Invalid signature", "Invalid signature", HttpStatusCode.Unauthorized)]
    [InlineData("""{"error":["EAPI:Invalid nonce"]}""", "EAPI:Invalid nonce", "Invalid nonce", HttpStatusCode.Unauthorized)]
    [InlineData("""{"error":["EAPI:Rate limit exceeded"]}""", "EAPI:Rate limit exceeded", "Rate limit exceeded", HttpStatusCode.TooManyRequests)]
    [InlineData("""{"error":["EService: Throttled: 1765540800"]}""", "EService: Throttled: 1765540800", "Throttled: 1765540800", HttpStatusCode.TooManyRequests)]
    [InlineData("""{"error":["WDatabase:No change","EFunding:Unknown asset"]}""", "EFunding:Unknown asset", "Unknown asset", HttpStatusCode.OK)]
    public async Task Turns_error_answers_into_exceptions(string answer, string code, string message, HttpStatusCode status)
    {
        var http = new FakeHttp().On("/0/private/", answer);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Equal(ExchangeKind.Kraken, ex.Exchange);
        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(status == HttpStatusCode.TooManyRequests, ex.IsRateLimited);
        Assert.Equal(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, ex.IsAuthenticationError);
        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain(http.Requests[0].Headers["API-Sign"], ex.Message);
    }

    [Fact]
    public async Task Warnings_are_not_errors_and_http_errors_are()
    {
        var warned = new FakeHttp().On("/0/private/DepositStatus", """{"error":["WGeneral:Something to know"],"result":[]}""");
        Assert.Empty(await Create(warned).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));

        var down = new FakeHttp().On("/0/private/", """{"error":["EService:Unavailable"]}""", HttpStatusCode.ServiceUnavailable);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(down).GetAccountAsync());
        Assert.Equal("EService:Unavailable", ex.Code);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.HttpStatus);
    }

    [Fact]
    public async Task Reads_balances_without_what_orders_hold()
    {
        // The first two entries are the example of Kraken's reference.
        var http = new FakeHttp().On("/0/private/BalanceEx", Ok("""
            {
              "ZUSD":{"balance":25435.21,"hold_trade":8249.76},
              "XXBT":{"balance":1.2435,"hold_trade":0.8423},
              "USDT":{"balance":"100.5","hold_trade":"0.5"},
              "USDT.F":{"balance":"20","hold_trade":"0"},
              "ETH.B":{"balance":"3","hold_trade":"0"},
              "SOL":{"balance":"0","hold_trade":"0"}
            }
            """));
        var balances = (await Create(http).GetBalancesAsync(null)).OrderBy(b => b.Asset).ToArray();
        // The earning balance (.F) is spent as the asset itself; bonded balances and national currencies are not swept.
        Assert.Equal([new AssetBalance("BTC", 0.4012m), new AssetBalance("USDT", 120m)], balances);

        var filtered = await Create(http).GetBalancesAsync(["usdt"]);
        Assert.Equal(new AssetBalance("USDT", 120m), Assert.Single(filtered));
    }

    private const string SavedAddresses = """
        [
          {"address":"bc1kar0ssrr7xf3vy5l6d3lydnwkre5og2zz3f5ldq","asset":"XBT","method":"Bitcoin","key":"btc_2709","verified":true},
          {"address":"bc1qother","asset":"XBT","method":"Bitcoin","key":"btc_other","verified":true}
        ]
        """;

    private static FakeHttp WithdrawHttp(string saved, string methods = WithdrawMethods) => new FakeHttp()
        .On("/0/private/WithdrawAddresses", Ok(saved))
        .On("/0/private/WithdrawMethods", Ok(methods))
        // The example of Kraken's reference.
        .On("/0/private/Withdraw", Ok("""{"refid":"FTQcuak-V6Za8qrWnhzTx67yYHz8Tg"}"""));

    [Fact]
    public async Task Withdraws_to_the_saved_address_that_matches()
    {
        var http = WithdrawHttp(SavedAddresses);
        var client = Create(http);
        Assert.True(client.SupportsWithdrawal);
        var result = await client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "BTC", Chain = "Bitcoin", Address = "bc1kar0ssrr7xf3vy5l6d3lydnwkre5og2zz3f5ldq", Amount = 0.725m, ClientId = "xp1abc"
        });

        Assert.Equal("FTQcuak-V6Za8qrWnhzTx67yYHz8Tg", result.WithdrawalId);
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal("XBT", Field(http.Requests[0], "asset"));
        var req = http.Requests[2];
        Assert.Equal("/0/private/Withdraw", req.Uri.AbsolutePath);
        Assert.Equal("XBT", Field(req, "asset"));
        Assert.Equal("btc_2709", Field(req, "key"));
        Assert.Equal("bc1kar0ssrr7xf3vy5l6d3lydnwkre5og2zz3f5ldq", Field(req, "address"));
        Assert.Equal("0.725", Field(req, "amount"));
    }

    [Theory]
    // Not saved at all.
    [InlineData("""[{"address":"bc1qother","asset":"XBT","method":"Bitcoin","key":"btc_other","verified":true}]""")]
    // Saved, but not confirmed by the account owner.
    [InlineData("""[{"address":"bc1dest","asset":"XBT","method":"Bitcoin","key":"k1","verified":false}]""")]
    // Saved under two names.
    [InlineData("""[{"address":"bc1dest","asset":"XBT","method":"Bitcoin","key":"k1","verified":true},{"address":"bc1dest","asset":"XBT","method":"Bitcoin","key":"k2","verified":true}]""")]
    // Saved for another network of the asset.
    [InlineData("""[{"address":"bc1dest","asset":"XBT","method":"Bitcoin Lightning","key":"k1","verified":true}]""")]
    // Saved for a method the withdrawal methods do not list.
    [InlineData("""[{"address":"bc1dest","asset":"XBT","method":"Bitcoin (old)","key":"k1","verified":true}]""")]
    // Saved with a tag the request does not have.
    [InlineData("""[{"address":"bc1dest","asset":"XBT","method":"Bitcoin","key":"k1","tag":"77","verified":true}]""")]
    // Saved for another asset.
    [InlineData("""[{"address":"bc1dest","asset":"USDT","method":"Bitcoin","key":"k1","verified":true}]""")]
    public async Task Refuses_a_withdrawal_without_exactly_one_matching_saved_address(string saved)
    {
        var http = WithdrawHttp(saved);
        await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).WithdrawAsync(new WithdrawalRequest
        {
            Asset = "BTC", Chain = "Bitcoin", Address = "bc1dest", Amount = 0.1m, ClientId = "xp1abc"
        }));
        Assert.DoesNotContain(http.Requests, r => r.Uri.AbsolutePath == "/0/private/Withdraw");
    }

    [Fact]
    public async Task The_refusal_names_the_address_by_its_ends_and_not_as_a_whole()
    {
        // The address is somebody else's text, and the refusal is kept on the payout's row and written to
        // the log. Its ends are enough to know it by next to the payout.
        const string address = "bc1qxy2kgdygjrsqtzq2n0yrf2493p83kkfjhx0wlh";
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(WithdrawHttp("[]")).WithdrawAsync(new WithdrawalRequest
        {
            Asset = "BTC", Chain = "Bitcoin", Address = address, Amount = 0.1m, ClientId = "xp1abc"
        }));
        Assert.DoesNotContain(address, ex.Message);
        Assert.Contains("fits BTC to bc1qxy...0wlh on Bitcoin.", ex.Message);
    }

    [Fact]
    public async Task Refuses_a_withdrawal_on_a_network_it_cannot_name()
    {
        var http = WithdrawHttp(SavedAddresses);
        await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "Brand New Chain", Address = "0xdest", Amount = 10m, ClientId = "xp1abc"
        }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_memo_address_is_matched_with_its_tag_and_hex_addresses_whatever_their_case()
    {
        var methods = """
            [
              {"asset":"XXRP","method":"Ripple XRP","network":"Ripple","minimum":"25","fee":{"asset":"XXRP","fee":"0.02"}},
              {"asset":"USDT","method":"USDT - Ethereum (Unified)","network":"Ethereum","minimum":"10","fee":{"asset":"USDT","fee":"4"}}
            ]
            """;
        var xrp = WithdrawHttp("""[{"address":"rDest","asset":"XRP","method":"Ripple XRP","key":"main xrp","tag":"1361101127","verified":true}]""", methods);
        await Create(xrp).WithdrawAsync(new WithdrawalRequest
        {
            Asset = "XRP", Chain = "Ripple XRP", Address = "rDest", Memo = "1361101127", Amount = 30m, ClientId = "xp1abc"
        });
        Assert.Equal("main xrp", Field(xrp.Requests[2], "key"));

        var usdt = WithdrawHttp("""[{"address":"0xCA210F4121dc891c9154026c3ae3d1832a005048","asset":"USDT","method":"USDT - Ethereum (Unified)","key":"main","verified":true}]""", methods);
        await Create(usdt).WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDT", Chain = "USDT - Ethereum (Unified)", Address = "0xca210f4121dc891c9154026c3ae3d1832a005048", Amount = 50m, ClientId = "xp1abc"
        });
        Assert.Equal("main", Field(usdt.Requests[2], "key"));
    }

    [Fact]
    public void Descriptor_describes_kraken()
    {
        var d = KrakenExchange.Descriptor;
        Assert.Equal(ExchangeKind.Kraken, d.Kind);
        Assert.Equal("kraken", d.Id);
        Assert.False(d.RequiresPassphrase);
        Assert.False(d.NetworkKnownForEveryDeposit);
        Assert.Equal(PushSupport.Hint, d.Push);
        Assert.True(d.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Null(d.InternalTransferIdLabel);
        Assert.NotEmpty(d.KeyHints);
        Assert.Null(d.Webhook);

        var region = Assert.Single(d.Regions);
        Assert.Equal("global", region.Id);
        Assert.Equal(new Uri("https://api.kraken.com"), region.RestBase);
        Assert.Equal(new Uri("wss://ws-auth.kraken.com/v2"), region.WebSocketBase);

        var options = new ExchangeConnectionOptions { Exchange = ExchangeKind.Kraken, Credentials = new ExchangeCredentials("key123", Secret) };
        var client = d.CreateClient(new FakeHttp().Client(), options, TimeProvider.System);
        Assert.IsType<KrakenClient>(client);
        Assert.Equal(ExchangeKind.Kraken, client.Exchange);
        Assert.NotNull(d.CreatePushClient);
        Assert.Equal("kraken", d.Tickers!.Id);
        Assert.Same(KrakenChains.Map, d.Chains);
    }

    [Fact]
    public void Custom_address_must_be_https()
    {
        Assert.Throws<ArgumentException>(() => new KrakenClient(new FakeHttp().Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Kraken,
            Credentials = new ExchangeCredentials("k", Secret),
            BaseUri = new Uri("http://example.test")
        }));
    }
}
