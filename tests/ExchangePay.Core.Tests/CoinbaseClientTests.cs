using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Coinbase;

namespace ExchangePay.Core.Tests;

public class CoinbaseClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string KeyName = "organizations/3e1a7c52-org/apiKeys/9b0d4f11-key";

    // A key made for the test run.
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string Pem = Key.ExportECPrivateKeyPem();

    private static CoinbaseClient Create(FakeHttp http, string? secret = null) =>
        new(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Coinbase,
            // Pasted the way Coinbase's key file holds it, with \n written out.
            Credentials = new ExchangeCredentials(KeyName, secret ?? Pem.Replace("\n", "\\n"))
        }, new FixedTime(Now));

    /// <summary>Answers requests for exactly this path, whatever the query.</summary>
    private static FakeHttp Path(FakeHttp http, string path, string json, HttpMethod? method = null) =>
        http.On(r => r.RequestUri!.AbsolutePath == path && (method is null || r.Method == method) ? json : null);

    private static string Token(RecordedRequest request)
    {
        var header = request.Headers["Authorization"];
        Assert.StartsWith("Bearer ", header);
        return header["Bearer ".Length..];
    }

    private const string NoMore = """{"ending_before":null,"starting_after":null,"limit":100,"order":"desc","previous_uri":null,"next_uri":null}""";

    private static string Account(string id, string code, string type = "wallet") =>
        $$"""{"id":"{{id}}","name":"{{code}} Wallet","primary":true,"type":"{{type}}","currency":{"code":"{{code}}","name":"{{code}}","color":"#0052FF","exponent":8,"type":"crypto","asset_id":"a-{{code}}"},"balance":{"amount":"0.00000000","currency":"{{code}}"},"resource":"account","resource_path":"/v2/accounts/{{id}}"}""";

    [Fact]
    public async Task Requests_carry_a_token_made_for_their_method_host_and_path()
    {
        var http = Path(new FakeHttp(), "/v2/accounts/acct-btc/transactions", $$"""{"pagination":{{NoMore}},"data":[]}""");
        Path(http, "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        await Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["BTC"] });

        Assert.Equal(2, http.Requests.Count);
        var account = http.Requests[0];
        Assert.Equal(HttpMethod.Get, account.Method);
        Assert.Equal("https://api.coinbase.com/v2/accounts/BTC", account.Uri.ToString());
        Assert.Equal(CoinbaseClient.ApiVersion, account.Headers["CB-VERSION"]);
        var jwt = Token(account);
        Assert.True(CoinbaseSignerTests.Verifies(Key, jwt));
        Assert.Equal(KeyName, CoinbaseSignerTests.Part(jwt, 0).GetProperty("kid").GetString());
        var claims = CoinbaseSignerTests.Part(jwt, 1);
        Assert.Equal("GET api.coinbase.com/v2/accounts/BTC", claims.GetProperty("uri").GetString());
        Assert.Equal(Now.ToUnixTimeSeconds(), claims.GetProperty("nbf").GetInt64());
        Assert.Equal(Now.ToUnixTimeSeconds() + 120, claims.GetProperty("exp").GetInt64());

        // The query string is sent but is not part of what the token names. Every request gets its own token.
        var list = http.Requests[1];
        Assert.Equal("100", list.Query("limit"));
        Assert.Equal("desc", list.Query("order"));
        var listJwt = Token(list);
        Assert.NotEqual(jwt, listJwt);
        Assert.Equal("GET api.coinbase.com/v2/accounts/acct-btc/transactions", CoinbaseSignerTests.Part(listJwt, 1).GetProperty("uri").GetString());
    }

    [Fact]
    public async Task A_secret_that_is_no_key_fails_without_repeating_it()
    {
        var http = new FakeHttp();
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Create(http, "c2VjcmV0LXNlY3JldC1zZWNyZXQ=").GetAccountAsync());
        Assert.DoesNotContain("c2VjcmV0", ex.Message);
        Assert.Empty(http.Requests);
    }

    private const string Permissions =
        """{"can_view":true,"can_trade":false,"can_transfer":false,"portfolio_uuid":"1dbb4d4c-8f2e-5c57-9b0a-3e9e2a1f6c11","portfolio_type":"DEFAULT"}""";

    private const string User =
        """{"data":{"id":"9da7a204-544e-5fd1-9a12-61176c5d4cd8","name":"User One","username":null,"profile_location":null,"resource":"user","resource_path":"/v2/user"}}""";

    private const string Unauthorized = """{"errors":[{"id":"authentication_error","message":"invalid api key"}]}""";

    [Fact]
    public async Task Reads_account_id_and_key_permissions()
    {
        var http = new FakeHttp().On("/api/v3/brokerage/key_permissions", Permissions).On("/v2/user", User);
        var account = await Create(http).GetAccountAsync();

        Assert.Equal("9da7a204-544e-5fd1-9a12-61176c5d4cd8", account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.False(account.Permissions.CanTrade);
        Assert.False(account.Permissions.CanWithdraw);
        Assert.Null(account.Permissions.IpRestricted);
        Assert.Equal("GET api.coinbase.com/api/v3/brokerage/key_permissions",
            CoinbaseSignerTests.Part(Token(http.Requests[0]), 1).GetProperty("uri").GetString());
    }

    [Theory]
    [InlineData("DEFAULT", false)]
    // The filler of the list of types, and an answer that leaves the type out, say nothing.
    [InlineData("UNDEFINED", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    // A portfolio the user made, and the portfolio of the international exchange.
    [InlineData("CONSUMER", true)]
    [InlineData("INTX", true)]
    public void A_key_of_another_portfolio_than_the_default_one_is_pointed_out(string? portfolioType, bool noted)
    {
        var type = portfolioType is null ? "" : $",\"portfolio_type\":\"{portfolioType}\"";
        using var doc = JsonDocument.Parse($$"""{"can_view":true,"can_trade":true,"can_transfer":false{{type}}}""");

        var report = CoinbaseClient.ParsePermissions(doc.RootElement);

        Assert.True(report.CanTrade);
        if (noted)
        {
            // A key sees and sells only what its own portfolio holds.
            var note = Assert.Single(report.Notes);
            Assert.Contains(portfolioType!, note);
            Assert.Contains("default portfolio", note);
        }
        else
        {
            Assert.Empty(report.Notes);
        }
    }

    [Fact]
    public async Task Either_account_call_may_fail_alone()
    {
        var noUser = new FakeHttp().On("/api/v3/brokerage/key_permissions", Permissions).On("/v2/user", Unauthorized, HttpStatusCode.Forbidden);
        var a = await Create(noUser).GetAccountAsync();
        Assert.Null(a.AccountId);
        Assert.True(a.Permissions.CanRead);

        var noPermissions = new FakeHttp()
            .On("/api/v3/brokerage/key_permissions", """{"error":"NOT_FOUND","error_details":"","message":"not found"}""", HttpStatusCode.NotFound)
            .On("/v2/user", User);
        var b = await Create(noPermissions).GetAccountAsync();
        Assert.Equal("9da7a204-544e-5fd1-9a12-61176c5d4cd8", b.AccountId);
        Assert.Null(b.Permissions.CanRead);
        Assert.Null(b.Permissions.CanWithdraw);
        Assert.Single(b.Permissions.Notes);
    }

    [Fact]
    public async Task A_key_that_neither_account_call_accepts_is_refused()
    {
        var http = new FakeHttp().On("/", Unauthorized, HttpStatusCode.Unauthorized);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetAccountAsync());
        Assert.True(ex.IsAuthenticationError);
        Assert.Equal("authentication_error", ex.Code);
    }

    // Shaped like the public currency list of Coinbase Exchange, with the networks and figures it showed
    // for USDT and USDC.
    private const string Currencies = """
        [
          {"id":"USDT","name":"Tether","min_size":"0.000001","status":"online","max_precision":"0.000001",
           "details":{"type":"crypto","network_confirmations":14,"min_withdrawal_amount":0.01,"max_withdrawal_amount":20000000},
           "default_network":"ethereum","supported_networks":[
             {"id":"polygon","name":"Polygon","status":"online","contract_address":"0xc2132D05D31c914a87C6611C10748AEb04B58e8F","min_withdrawal_amount":1,"max_withdrawal_amount":1000000,"network_confirmations":128,"processing_time_seconds":0},
             {"id":"ethereum","name":"Ethereum","status":"online","contract_address":"0xdac17f958d2ee523a2206206994597c13d831ec7","min_withdrawal_amount":0.01,"max_withdrawal_amount":20000000,"network_confirmations":14,"processing_time_seconds":0},
             {"id":"arbitrum","name":"Arbitrum","status":"offline","contract_address":"","min_withdrawal_amount":1,"network_confirmations":1},
             {"id":"tempo","name":"Tempo","status":"online"}
           ]},
          {"id":"USDC","name":"USDC","status":"online","details":{"type":"crypto"},"default_network":"ethereum","supported_networks":[
             {"id":"solana","name":"Solana","status":"online","network_confirmations":31},
             {"id":"ethereum","name":"Ethereum","status":"online","network_confirmations":14},
             {"id":"base","name":"Base","status":"online"},
             {"id":"avacchain","name":"Avalanche C-Chain","status":"online"},
             {"id":"hyperliquid","name":"HyperEVM","status":"online"}
           ]},
          {"id":"BTC","name":"Bitcoin","status":"online","details":{"type":"crypto"},"default_network":"bitcoin","supported_networks":[
             {"id":"bitcoin","name":"Bitcoin","status":"online","network_confirmations":2},
             {"id":"lightning","name":"Lightning","status":"online"}
           ]},
          {"id":"ETH","name":"Ether","status":"online","details":{"type":"crypto"},"default_network":"ethereum","supported_networks":[
             {"id":"ethereum","name":"Ethereum","status":"online"}
           ]},
          {"id":"DOGE","name":"Dogecoin","status":"delisted","details":{"type":"crypto"},"default_network":"dogecoin","supported_networks":[
             {"id":"dogecoin","name":"Dogecoin","status":"online"}
           ]},
          {"id":"EUR","name":"Euro","status":"online","details":{"type":"fiat"},"default_network":"","supported_networks":[]}
        ]
        """;

    [Fact]
    public async Task Lists_the_networks_of_the_assets_the_account_holds()
    {
        // The first page is shorter than the limit and still not the last: only next_uri says so.
        var http = new FakeHttp().On(r => r.RequestUri!.AbsolutePath != "/v2/accounts" ? null
            : !r.RequestUri.Query.Contains("starting_after")
                ? $$"""
                    {"pagination":{"ending_before":null,"starting_after":null,"limit":100,"order":"desc","previous_uri":null,
                      "next_uri":"/v2/accounts?&limit=100&starting_after=5d5aed5f-b7c0-5585-a3dd-a7ed9ef0e414"},
                     "data":[{{Account("acct-usdt", "USDT")}},
                             {"id":"acct-eur","name":"EUR Wallet","primary":true,"type":"fiat","currency":{"code":"EUR","type":"fiat"},"balance":{"amount":"10.00","currency":"EUR"} },
                             {"id":"5d5aed5f-b7c0-5585-a3dd-a7ed9ef0e414","name":"DOGE Wallet","primary":true,"type":"wallet","currency":{"code":"DOGE","type":"crypto"} }]}
                    """
                : $$"""
                    {"pagination":{{NoMore}},
                     "data":[{"id":"acct-usdc","name":"USDC Wallet","primary":true,"type":"wallet","currency":"USDC","balance":{"amount":"0.00","currency":"USDC"} },
                             {{Account("acct-btc", "BTC", "vault")}}]}
                    """);
        http.On("/currencies", Currencies);

        var networks = await Create(http).GetAssetNetworksAsync();

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["arbitrum", "ethereum", "polygon", "x-tempo"], usdt.Keys.Order());
        Assert.Equal("ethereum", usdt["ethereum"].Chain);
        Assert.Equal("Ethereum", usdt["ethereum"].ChainName);
        Assert.Equal(14, usdt["ethereum"].Confirmations);
        Assert.Equal(0.01m, usdt["ethereum"].WithdrawMin);
        Assert.Equal("0xdac17f958d2ee523a2206206994597c13d831ec7", usdt["ethereum"].ContractAddress);
        Assert.True(usdt["ethereum"].DepositEnabled);
        Assert.Null(usdt["ethereum"].ExchangeAsset);
        // Coinbase publishes neither a withdrawal fee nor a smallest deposit.
        Assert.Null(usdt["ethereum"].WithdrawFee);
        Assert.Null(usdt["ethereum"].MinDeposit);
        Assert.Null(usdt["ethereum"].MemoRequired);
        Assert.Equal(128, usdt["polygon"].Confirmations);
        Assert.False(usdt["arbitrum"].DepositEnabled);
        Assert.Null(usdt["arbitrum"].ContractAddress);
        Assert.Equal("tempo", usdt["x-tempo"].Chain);

        var usdc = networks.Where(n => n.Asset == "USDC").ToDictionary(n => n.NetworkId);
        Assert.Equal(["avalanche-c", "base", "ethereum", "hyperevm", "solana"], usdc.Keys.Order());
        Assert.Equal("avacchain", usdc["avalanche-c"].Chain);
        Assert.Equal("hyperliquid", usdc["hyperevm"].Chain);
        Assert.Equal(31, usdc["solana"].Confirmations);

        // Bitcoin sits in a vault here; Lightning has no address to hand out.
        Assert.Equal("bitcoin", Assert.Single(networks, n => n.Asset == "BTC").NetworkId);
        // An asset that is switched off as a whole.
        Assert.False(Assert.Single(networks, n => n.Asset == "DOGE").DepositEnabled);
        // ETH is not among the account's wallets, EUR is not crypto.
        Assert.Equal(["BTC", "DOGE", "USDC", "USDT"], networks.Select(n => n.Asset).Distinct().Order());

        Assert.Equal(3, http.Requests.Count);
        Assert.Equal("5d5aed5f-b7c0-5585-a3dd-a7ed9ef0e414", http.Requests[1].Query("starting_after"));
        // The network list is public and on another host: the account's token must not travel there.
        var catalogue = http.Requests[2];
        Assert.Equal("https://api.exchange.coinbase.com/currencies", catalogue.Uri.ToString());
        Assert.False(catalogue.Headers.ContainsKey("Authorization"));

        // Each network carries the asset's name as Coinbase words it, and the network's own name.
        Assert.All(usdt.Values, n => Assert.Equal("Tether", n.AssetName));
        Assert.All(usdc.Values, n => Assert.Equal("USDC", n.AssetName));
        Assert.Equal("Bitcoin", networks.Single(n => n.Asset == "BTC").AssetName);
        Assert.Equal("Avalanche C-Chain", usdc["avalanche-c"].ChainName);
        Assert.Equal("Tempo", usdt["x-tempo"].ChainName);
    }

    // The example of Coinbase's reference for a new address.
    private const string CreatedAddress = """
        {"data":{"id":"dd3183eb-af1d-5f5d-a90d-cbff946435ff","address":"0xc0ffee254729296a45a3885639AC7E10F9d54979","name":"New receive address","network":"ethereum","resource":"address"}}
        """;

    private static FakeHttp AddressHttp(string asset, string listed, string? created = null)
    {
        var http = Path(new FakeHttp(), $"/v2/accounts/{asset}", $$"""{"data":{{Account("acct-1", asset)}}}""");
        if (created is not null)
            Path(http, "/v2/accounts/acct-1/addresses", created, HttpMethod.Post);
        return Path(http, "/v2/accounts/acct-1/addresses", $$"""{"pagination":{{NoMore}},"data":[{{listed}}]}""", HttpMethod.Get);
    }

    [Fact]
    public async Task Reads_the_existing_address_of_a_network()
    {
        var http = AddressHttp("USDC", """
            {"id":"a1","address":"7EYnhQoR9YM3N7UoaKRoA44Uy8JeaZV3qyouov87awMs","name":null,"network":"solana","created_at":"2026-12-01T10:00:00Z","resource":"address"},
            {"id":"a2","address":"0xc0ffee254729296a45a3885639AC7E10F9d54979","name":null,"network":"ethereum","created_at":"2026-11-01T10:00:00Z","resource":"address"}
            """);
        var address = await Create(http).GetDepositAddressAsync("usdc", "ethereum");

        Assert.Equal("USDC", address.Asset);
        Assert.Equal("ethereum", address.Chain);
        Assert.Equal("ethereum", address.NetworkId);
        Assert.Equal("0xc0ffee254729296a45a3885639AC7E10F9d54979", address.Address);
        Assert.Null(address.Memo);
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal("/v2/accounts/USDC", http.Requests[0].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Creates_an_address_only_when_the_network_has_none()
    {
        var http = AddressHttp("USDC",
            """{"id":"a1","address":"7EYnhQoR9YM3N7UoaKRoA44Uy8JeaZV3qyouov87awMs","network":"solana","resource":"address"}""",
            CreatedAddress);
        var address = await Create(http).GetDepositAddressAsync("USDC", "ethereum");

        Assert.Equal("0xc0ffee254729296a45a3885639AC7E10F9d54979", address.Address);
        Assert.Equal("ethereum", address.NetworkId);
        Assert.Equal(3, http.Requests.Count);
        var post = http.Requests[2];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("/v2/accounts/acct-1/addresses", post.Uri.AbsolutePath);
        using var body = JsonDocument.Parse(post.Body);
        Assert.Equal("ethereum", body.RootElement.GetProperty("network").GetString());
        Assert.Equal("POST api.coinbase.com/v2/accounts/acct-1/addresses",
            CoinbaseSignerTests.Part(Token(post), 1).GetProperty("uri").GetString());
    }

    [Theory]
    // Made on another network than the one asked for.
    [InlineData("""{"data":{"id":"x","address":"0xc0ffee254729296a45a3885639AC7E10F9d54979","network":"ethereum","resource":"address"}}""")]
    // Made without a word on its network.
    [InlineData("""{"data":{"id":"x","address":"0xc0ffee254729296a45a3885639AC7E10F9d54979","resource":"address"}}""")]
    [InlineData("""{"data":{"id":"x","address":"","network":"polygon","resource":"address"}}""")]
    [InlineData("""{"data":null}""")]
    public async Task A_new_address_that_is_not_confirmed_for_the_network_is_refused(string created)
    {
        var http = AddressHttp("USDC", "", created);
        await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetDepositAddressAsync("USDC", "polygon"));
    }

    [Fact]
    public async Task A_memo_network_gives_its_tag_or_no_address_at_all()
    {
        var tagged = AddressHttp("XRP",
            """{"id":"a1","address":"rw2ciyaNshpHe7bCHo4bRWq6pqqynnWKQg","network":"ripple","address_info":{"address":"rw2ciyaNshpHe7bCHo4bRWq6pqqynnWKQg","destination_tag":"3312345"},"resource":"address"}""");
        var address = await Create(tagged).GetDepositAddressAsync("XRP", "ripple");
        Assert.Equal("xrp", address.NetworkId);
        Assert.Equal("rw2ciyaNshpHe7bCHo4bRWq6pqqynnWKQg", address.Address);
        Assert.Equal("3312345", address.Memo);

        // A shared address without its tag would lose the payment.
        var bare = AddressHttp("XRP", """{"id":"a1","address":"rw2ciyaNshpHe7bCHo4bRWq6pqqynnWKQg","network":"ripple","resource":"address"}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(bare).GetDepositAddressAsync("XRP", "ripple"));
        Assert.Contains("tag", ex.ExchangeMessage);
    }

    [Fact]
    public async Task An_account_of_another_asset_is_never_used_for_an_address()
    {
        var http = Path(new FakeHttp(), "/v2/accounts/USDC", $$"""{"data":{{Account("acct-eur", "EUR", "fiat")}}}""");
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetDepositAddressAsync("USDC", "ethereum"));
        Assert.Equal(HttpStatusCode.NotFound, ex.HttpStatus);
        Assert.Single(http.Requests);
    }

    private static string Tx(string id, string type, string status, string amount, string createdAt, string? network = null, string currency = "BTC", string extra = "") =>
        $$"""{"id":"{{id}}","type":"{{type}}","status":"{{status}}","amount":{"amount":"{{amount}}","currency":"{{currency}}"},"native_amount":{"amount":"90.00","currency":"USD"},"description":null,"created_at":"{{createdAt}}","resource":"transaction","resource_path":"/v2/accounts/acct-btc/transactions/{{id}}"{{(network is null ? "" : $",\"network\":{network}")}}{{extra}}}""";

    private static FakeHttp DepositHttp(string transactions, string asset = "BTC") =>
        Path(Path(new FakeHttp(), $"/v2/accounts/{asset}", $$"""{"data":{{Account("acct-btc", asset)}}}"""),
            "/v2/accounts/acct-btc/transactions", $$"""{"pagination":{{NoMore}},"data":[{{transactions}}]}""");

    [Fact]
    public async Task Reads_the_incoming_transactions_of_each_asset()
    {
        var http = DepositHttp(string.Join(",",
            Tx("tx-onchain", "receive", "completed", "0.00100000", "2026-12-12T11:30:00Z", """{"status":"confirmed"}"""),
            Tx("tx-named", "receive", "completed", "0.00200000", "2026-12-12T11:31:00Z",
                """{"status":"confirmed","hash":"463397c87beddd9a61ade61359a13adc9efea26062191fe07147037bce7f33ed","network_name":"bitcoin"}"""),
            Tx("tx-internal", "receive", "completed", "0.00300000", "2026-12-12T11:32:00Z", """{"status":"off_blockchain"}""",
                extra: ""","from":{"id":"a6b4c2df-a62c-5d68-822a-dd4e2102e703","resource":"user","resource_path":"/v2/users/a6b4c2df-a62c-5d68-822a-dd4e2102e703"}"""),
            Tx("tx-unconfirmed", "receive", "pending", "0.00400000", "2026-12-12T11:33:00Z", """{"status":"unconfirmed"}"""),
            Tx("tx-old-shape", "send", "completed", "0.00500000", "2026-12-12T11:34:00Z", """{"status":"confirmed","name":"bitcoin"}"""),
            Tx("tx-out", "send", "completed", "-0.00600000", "2026-12-12T11:35:00Z", """{"status":"confirmed","hash":"aa","network_name":"bitcoin"}"""),
            Tx("tx-buy", "buy", "completed", "0.00700000", "2026-12-12T11:36:00Z"),
            Tx("tx-reward", "staking_reward", "completed", "0.00000100", "2026-12-12T11:37:00Z"),
            Tx("tx-other-asset", "receive", "completed", "5.00", "2026-12-12T11:38:00Z", """{"status":"confirmed"}""", currency: "USDC")));

        var deposits = (await Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["btc"] }))
            .ToDictionary(d => d.DepositId);
        Assert.Equal(["tx-internal", "tx-named", "tx-old-shape", "tx-onchain", "tx-unconfirmed"], deposits.Keys.Order());

        var plain = deposits["tx-onchain"];
        Assert.Equal("BTC", plain.Asset);
        Assert.Equal(0.001m, plain.Amount);
        Assert.Equal(DepositState.Settled, plain.State);
        Assert.Equal("completed/confirmed", plain.RawStatus);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 11, 30, 0, TimeSpan.Zero), plain.Timestamp);
        Assert.False(plain.IsInternal);
        // The record does not say its network, so none is given.
        Assert.Null(plain.Chain);
        Assert.Null(plain.NetworkId);
        Assert.Null(plain.TxId);
        Assert.Null(plain.Address);
        Assert.Null(plain.Fee);

        var named = deposits["tx-named"];
        Assert.Equal("bitcoin", named.Chain);
        Assert.Equal("bitcoin", named.NetworkId);
        Assert.Equal("463397c87beddd9a61ade61359a13adc9efea26062191fe07147037bce7f33ed", named.TxId);

        var transfer = deposits["tx-internal"];
        Assert.True(transfer.IsInternal);
        Assert.Equal(DepositState.Settled, transfer.State);
        Assert.Null(transfer.NetworkId);
        Assert.Equal("a6b4c2df-a62c-5d68-822a-dd4e2102e703", transfer.From);
        Assert.Equal("completed/off_blockchain", transfer.RawStatus);

        Assert.Equal(DepositState.Pending, deposits["tx-unconfirmed"].State);
        Assert.Equal("pending/unconfirmed", deposits["tx-unconfirmed"].RawStatus);
        Assert.Equal("bitcoin", deposits["tx-old-shape"].NetworkId);
    }

    [Theory]
    [InlineData("completed", null, DepositState.Settled)]
    [InlineData("completed", "confirmed", DepositState.Settled)]
    [InlineData("completed", "off_blockchain", DepositState.Settled)]
    // Completed, but the network part says the transaction is not confirmed: not final.
    [InlineData("completed", "pending", DepositState.Pending)]
    [InlineData("completed", "unconfirmed", DepositState.Pending)]
    [InlineData("completed", "something_new", DepositState.Pending)]
    [InlineData("pending", null, DepositState.Pending)]
    [InlineData("pending", "confirmed", DepositState.Pending)]
    [InlineData("waiting_for_signature", null, DepositState.Pending)]
    [InlineData("waiting_for_clearing", null, DepositState.Pending)]
    [InlineData("failed", null, DepositState.Failed)]
    [InlineData("failed", "confirmed", DepositState.Failed)]
    [InlineData("expired", null, DepositState.Failed)]
    [InlineData("canceled", null, DepositState.Failed)]
    [InlineData("something_new", null, DepositState.Pending)]
    [InlineData("", null, DepositState.Pending)]
    public void Maps_every_status(string status, string? networkStatus, DepositState expected) =>
        Assert.Equal(expected, CoinbaseClient.MapStatus(status, networkStatus));

    [Fact]
    public async Task The_assets_to_read_must_be_named()
    {
        var http = new FakeHttp();
        await Assert.ThrowsAsync<ArgumentException>(() => Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_transaction_list_that_does_not_end_is_given_up()
    {
        var http = Path(new FakeHttp(), "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        // Every page names a next one with a cursor that was not seen before, and stays inside the range.
        var page = 0;
        http.On(r =>
        {
            if (r.RequestUri!.AbsolutePath != "/v2/accounts/acct-btc/transactions")
                return null;
            page++;
            return $$"""
                {"pagination":{"limit":100,"order":"desc","next_uri":"/v2/accounts/acct-btc/transactions?limit=100&order=desc&starting_after=tx-{{page}}"},
                 "data":[{{Tx($"tx-{page}", "receive", "completed", "1", "2026-12-12T11:30:00Z", """{"status":"confirmed"}""")}}]}
                """;
        });

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["BTC"] }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(CoinbaseClient.PageSize);
        Assert.Equal(ExchangeKind.Coinbase, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count(r => r.Uri.AbsolutePath == "/v2/accounts/acct-btc/transactions"));
    }

    [Fact]
    public async Task Pages_by_next_uri_back_to_the_start_of_the_range()
    {
        var from = Now.AddHours(-1);
        var http = Path(new FakeHttp(), "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        http.On(r =>
        {
            if (r.RequestUri!.AbsolutePath != "/v2/accounts/acct-btc/transactions")
                return null;
            var query = System.Web.HttpUtility.ParseQueryString(r.RequestUri.Query);
            return query["starting_after"] switch
            {
                // A page shorter than the limit that is not the last one.
                null => $$"""
                    {"pagination":{"limit":100,"order":"desc","next_uri":"/v2/accounts/acct-btc/transactions?limit=100&order=desc&starting_after=tx-2"},
                     "data":[{{Tx("tx-late", "receive", "completed", "1", "2026-12-12T12:00:01Z", """{"status":"confirmed"}""")}},
                             {{Tx("tx-1", "receive", "completed", "1", "2026-12-12T12:00:00Z", """{"status":"confirmed"}""")}},
                             {{Tx("tx-2", "receive", "completed", "1", "2026-12-12T11:30:00Z", """{"status":"confirmed"}""")}}]}
                    """,
                // The last record of this page is older than the range: nothing older is asked for.
                "tx-2" => $$"""
                    {"pagination":{"limit":100,"order":"desc","next_uri":"/v2/accounts/acct-btc/transactions?limit=100&order=desc&starting_after=tx-4"},
                     "data":[{{Tx("tx-3", "receive", "completed", "1", "2026-12-12T11:00:00Z", """{"status":"confirmed"}""")}},
                             {{Tx("tx-4", "receive", "completed", "1", "2026-12-12T10:59:59Z", """{"status":"confirmed"}""")}}]}
                    """,
                _ => throw new InvalidOperationException("Read further back than the range.")
            };
        });

        var deposits = await Create(http).GetDepositsAsync(new DepositQuery { From = from, To = Now, Assets = ["BTC"] });
        // Both ends of the range count; what lies outside is dropped.
        Assert.Equal(["tx-1", "tx-2", "tx-3"], deposits.Select(d => d.DepositId).Order());
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal("tx-2", http.Requests[2].Query("starting_after"));
    }

    [Theory]
    // No list of transactions at all.
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"pagination":{"next_uri":null}}""")]
    [InlineData("""{"pagination":{"next_uri":null},"data":null}""")]
    [InlineData("""{"pagination":{"next_uri":null},"data":{"id":"tx-1"}}""")]
    [InlineData("""{"pagination":{"next_uri":null},"data":"none"}""")]
    public async Task A_transaction_list_that_cannot_be_read_is_an_error_and_never_no_deposits(string answer)
    {
        var http = Path(new FakeHttp(), "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        Path(http, "/v2/accounts/acct-btc/transactions", answer);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["BTC"] }));

        Assert.Contains("no list", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("{\"pagination\":{\"next_uri\":null},\"data\":[")]
    public async Task A_transaction_answer_that_is_no_json_is_an_error_and_never_no_deposits(string answer)
    {
        var http = Path(new FakeHttp(), "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        http.On("/v2/accounts/acct-btc/transactions", answer);

        await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["BTC"] }));
    }

    [Theory]
    // A next page is named, and the cursor for it is the one that was just used or is missing.
    [InlineData("/v2/accounts/acct-btc/transactions?limit=100&order=desc&starting_after=tx-1")]
    [InlineData("/v2/accounts/acct-btc/transactions?limit=100&order=desc")]
    public async Task A_transaction_list_that_does_not_move_on_is_an_error_and_not_a_shorter_list(string nextUri)
    {
        var http = Path(new FakeHttp(), "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        var empty = nextUri.EndsWith("desc", StringComparison.Ordinal);
        Path(http, "/v2/accounts/acct-btc/transactions",
            $$"""{"pagination":{"limit":100,"order":"desc","next_uri":"{{nextUri}}"},"data":[{{(empty ? "" : Tx("tx-1", "receive", "completed", "1", "2026-12-12T11:59:00Z", """{"status":"confirmed"}"""))}}]}""");

        // The range reaches further back than what was read: what the list left out could be a payment.
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["BTC"] }));

        Assert.Contains("did not move on", ex.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{"name":"BTC Wallet"}}""")]
    [InlineData("""{"data":{"id":"","currency":{"code":"BTC","type":"crypto"}}}""")]
    [InlineData("""{"data":[]}""")]
    public async Task An_account_answer_that_names_no_account_is_an_error_and_never_no_deposits(string answer)
    {
        var http = Path(new FakeHttp(), "/v2/accounts/BTC", answer);

        // "No account, so nothing was received" is only said when Coinbase says that there is none.
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            Create(http).GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["BTC"] }));

        Assert.NotEqual(HttpStatusCode.NotFound, ex.HttpStatus);
        Assert.Contains("names no account", ex.Message);
    }

    [Fact]
    public async Task A_list_of_accounts_or_addresses_that_cannot_be_read_is_an_error()
    {
        // The same rule for the other lists: an answer without its list is not an empty account.
        var accounts = Path(new FakeHttp(), "/v2/accounts", "{}");
        await Assert.ThrowsAsync<ExchangeApiException>(() => Create(accounts).GetAssetNetworksAsync());

        var addresses = Path(new FakeHttp(), "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        Path(addresses, "/v2/accounts/acct-btc/addresses", """{"pagination":{"next_uri":null}}""");
        await Assert.ThrowsAsync<ExchangeApiException>(() => Create(addresses).GetDepositAddressAsync("BTC", "bitcoin"));
        // No address was made on the strength of an answer that could not be read.
        Assert.DoesNotContain(addresses.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public void Reads_the_cursor_out_of_next_uri()
    {
        // The form of Coinbase's own example.
        Assert.Equal("5d5aed5f-b7c0-5585-a3dd-a7ed9ef0e414",
            CoinbaseClient.CursorOf("/v2/accounts?&limit=25&starting_after=5d5aed5f-b7c0-5585-a3dd-a7ed9ef0e414"));
        Assert.Equal("a b", CoinbaseClient.CursorOf("/v2/accounts?starting_after=a%20b&limit=25"));
        Assert.Null(CoinbaseClient.CursorOf("/v2/accounts?limit=25"));
        Assert.Null(CoinbaseClient.CursorOf("/v2/accounts"));
    }

    [Fact]
    public async Task An_asset_without_an_account_is_skipped_and_account_ids_are_asked_for_once()
    {
        var http = new FakeHttp().On("/v2/accounts/DOGE", """{"errors":[{"id":"not_found","message":"Not found"}]}""", HttpStatusCode.NotFound);
        Path(http, "/v2/accounts/BTC", $$"""{"data":{{Account("acct-btc", "BTC")}}}""");
        Path(http, "/v2/accounts/acct-btc/transactions",
            $$"""{"pagination":{{NoMore}},"data":[{{Tx("tx-1", "receive", "completed", "0.5", "2026-12-12T11:30:00Z", """{"status":"confirmed"}""")}}]}""");
        var client = Create(http);
        var query = new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["DOGE", "BTC", "btc"] };

        Assert.Equal("tx-1", Assert.Single(await client.GetDepositsAsync(query)).DepositId);
        Assert.Equal("tx-1", Assert.Single(await client.GetDepositsAsync(query)).DepositId);
        Assert.Single(http.Requests, r => r.Uri.AbsolutePath == "/v2/accounts/BTC");
        Assert.Equal(2, http.Requests.Count(r => r.Uri.AbsolutePath == "/v2/accounts/acct-btc/transactions"));
    }

    [Theory]
    [InlineData("""{"errors":[{"id":"authentication_error","message":"invalid api key"}]}""", HttpStatusCode.Unauthorized, "authentication_error", "invalid api key")]
    [InlineData("""{"errors":[{"id":"invalid_scope","message":"Invalid scope"}]}""", HttpStatusCode.Forbidden, "invalid_scope", "Invalid scope")]
    [InlineData("""{"errors":[{"id":"rate_limit_exceeded","message":"Too many requests"}]}""", HttpStatusCode.TooManyRequests, "rate_limit_exceeded", "Too many requests")]
    [InlineData("""{"errors":[{"id":"internal_server_error","message":"Something went wrong"}]}""", HttpStatusCode.InternalServerError, "internal_server_error", "Something went wrong")]
    [InlineData("""{"error":"PERMISSION_DENIED","error_details":"Missing required scopes","message":"Missing required scopes"}""", HttpStatusCode.Forbidden, "PERMISSION_DENIED", "Missing required scopes")]
    [InlineData("""{"message":"NotFound"}""", HttpStatusCode.NotFound, null, "NotFound")]
    [InlineData("Unauthorized", HttpStatusCode.Unauthorized, null, "Unauthorized")]
    public async Task Turns_error_answers_into_exceptions(string answer, HttpStatusCode status, string? code, string message)
    {
        var http = new FakeHttp().On("/v2/accounts", answer, status);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => Create(http).GetAssetNetworksAsync());
        Assert.Equal(ExchangeKind.Coinbase, ex.Exchange);
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
        Assert.Equal(status == HttpStatusCode.TooManyRequests, ex.IsRateLimited);
        Assert.Equal(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, ex.IsAuthenticationError);
        Assert.DoesNotContain(Token(http.Requests[0]), ex.Message);
        Assert.DoesNotContain("PRIVATE KEY", ex.Message);
    }

    [Fact]
    public async Task Sweeping_is_not_offered()
    {
        var client = Create(new FakeHttp());
        Assert.False(client.SupportsWithdrawal);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetBalancesAsync(null));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "USDC", Chain = "ethereum", Address = "0xdest", Amount = 1m, ClientId = "xp1abc"
        }));
    }

    [Fact]
    public void Descriptor_describes_coinbase()
    {
        var d = CoinbaseExchange.Descriptor;
        Assert.Equal(ExchangeKind.Coinbase, d.Kind);
        Assert.Equal("coinbase", d.Id);
        Assert.False(d.RequiresPassphrase);
        Assert.False(d.NetworkKnownForEveryDeposit);
        Assert.Equal(PushSupport.None, d.Push);
        Assert.Null(d.CreatePushClient);
        Assert.Null(d.Webhook);
        Assert.True(d.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.NotNull(d.InternalTransferIdLabel);
        Assert.NotEmpty(d.KeyHints);

        var region = Assert.Single(d.Regions);
        Assert.Equal("global", region.Id);
        Assert.Equal(new Uri("https://api.coinbase.com"), region.RestBase);
        Assert.Null(region.WebSocketBase);

        var options = new ExchangeConnectionOptions { Exchange = ExchangeKind.Coinbase, Credentials = new ExchangeCredentials(KeyName, Pem) };
        var client = d.CreateClient(new FakeHttp().Client(), options, TimeProvider.System);
        Assert.IsType<CoinbaseClient>(client);
        Assert.Equal(ExchangeKind.Coinbase, client.Exchange);
        Assert.Equal("coinbase", d.Tickers!.Id);
        Assert.Same(CoinbaseChains.Map, d.Chains);
    }

    [Theory]
    [InlineData("ethereum", "ethereum")]
    [InlineData("polygon", "polygon")]
    [InlineData("arbitrum", "arbitrum")]
    [InlineData("optimism", "optimism")]
    [InlineData("base", "base")]
    [InlineData("solana", "solana")]
    [InlineData("bitcoin", "bitcoin")]
    [InlineData("avacchain", "avalanche-c")]
    [InlineData("hyperliquid", "hyperevm")]
    [InlineData("ripple", "xrp")]
    [InlineData("arc", "x-arc")]
    public void Network_ids_map_to_networks(string chain, string networkId) =>
        Assert.Equal(networkId, CoinbaseChains.Map.Resolve("USDC", chain));

    [Fact]
    public void Custom_address_must_be_https()
    {
        Assert.Throws<ArgumentException>(() => new CoinbaseClient(new FakeHttp().Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Coinbase,
            Credentials = new ExchangeCredentials(KeyName, Pem),
            BaseUri = new Uri("http://example.test")
        }));
    }
}
