using System.Net;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Bitstamp;

namespace ExchangePay.Core.Tests;

public class BitstampClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    // 2026-12-12 11:30:00 UTC, inside the two hours before Now.
    private const long Recent = 1797075000;

    private static ExchangeConnectionOptions Options(Uri? baseUri = null) => new()
    {
        Exchange = ExchangeKind.Bitstamp,
        Credentials = new ExchangeCredentials("key123", "secret456"),
        BaseUri = baseUri
    };

    private static (BitstampClient, FakeHttp) Create(FakeHttp http) =>
        (new BitstampClient(http.Client(), Options(), new FixedTime(Now)), http);

    private static string Deposit(string id, string status, string? reason = null, long time = Recent, string currency = "USDC", string network = "ethereum") =>
        $$"""{"id":{{id}},"network":"{{network}}","currency":"{{currency}}","destination_address":"0xabc","originator_address":"0xsender","txid":"0xdead{{id}}","amount":"25.50","datetime":{{time}},"status":"{{status}}","pending_reason":{{(reason is null ? "null" : $"\"{reason}\"")}} }""";

    [Fact]
    public async Task Reads_every_asset_in_one_request_and_maps_every_status()
    {
        var list = "[" + string.Join(",",
            Deposit("1001", "FINALIZED"),
            Deposit("1002", "PENDING", currency: "BTC", network: "bitcoin"),
            Deposit("1003", "IN_PROCESSING"),
            Deposit("1004", "PENDING", "ADDITIONAL_INFORMATION_MISSING"),
            Deposit("1005", "IN_PROCESSING", "ADDRESS_VERIFICATION_NEEDED"),
            Deposit("1006", "REJECTED", "ADDITIONAL_INFORMATION_MISSING"),
            Deposit("1007", "REVERTED"),
            Deposit("1008", "SOMETHING_NEW")) + "]";
        var (client, http) = Create(new FakeHttp().On("/api/v2/crypto-transactions/deposits/", list));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }))
            .OrderBy(d => d.DepositId).ToArray();

        Assert.Equal(8, deposits.Length);
        var paid = deposits[0];
        Assert.Equal("1001", paid.DepositId);
        Assert.Equal("USDC", paid.Asset);
        Assert.Equal("ethereum", paid.Chain);
        Assert.Equal("ethereum", paid.NetworkId);
        Assert.Equal(25.50m, paid.Amount);
        Assert.Equal(DepositState.Settled, paid.State);
        Assert.Equal("FINALIZED", paid.RawStatus);
        Assert.Equal("0xabc", paid.Address);
        Assert.Equal("0xsender", paid.From);
        Assert.Equal("0xdead1001", paid.TxId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(Recent), paid.Timestamp);
        Assert.False(paid.IsInternal);
        Assert.Null(paid.Memo);

        Assert.Equal(DepositState.Pending, deposits[1].State);
        Assert.Equal("BTC", deposits[1].Asset);
        Assert.Equal("bitcoin", deposits[1].NetworkId);
        Assert.Equal(DepositState.Pending, deposits[2].State);
        // Bitstamp waits for the account owner: sender details or an address check.
        Assert.Equal(DepositState.Held, deposits[3].State);
        Assert.Equal("PENDING (ADDITIONAL_INFORMATION_MISSING)", deposits[3].RawStatus);
        Assert.Equal(DepositState.Held, deposits[4].State);
        // A rejected deposit stays rejected whatever reason it still carries.
        Assert.Equal(DepositState.Failed, deposits[5].State);
        Assert.Equal(DepositState.Failed, deposits[6].State);
        Assert.Equal(DepositState.Pending, deposits[7].State);
        Assert.Equal("SOMETHING_NEW", deposits[7].RawStatus);

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("100", req.Query("limit"));
        Assert.Equal("0", req.Query("offset"));
        // The lower bound in seconds; no upper bound and no asset filter.
        Assert.Equal(Now.AddHours(-2).ToUnixTimeSeconds().ToString(), req.Query("since"));
        Assert.DoesNotContain("until", req.Uri.Query);
        Assert.DoesNotContain("currency", req.Uri.Query);
    }

    [Fact]
    public async Task Signs_a_get_request_over_host_path_and_query()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v2/crypto-transactions/deposits/", "[]"));
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });

        var req = Assert.Single(http.Requests);
        Assert.Equal("https://www.bitstamp.net/api/v2/crypto-transactions/deposits/", req.Uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("BITSTAMP key123", req.Headers["X-Auth"]);
        Assert.Equal("v2", req.Headers["X-Auth-Version"]);
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), req.Headers["X-Auth-Timestamp"]);
        var nonce = req.Headers["X-Auth-Nonce"];
        Assert.Equal(36, nonce.Length);
        Assert.Equal(nonce.ToLowerInvariant(), nonce);
        Assert.True(Guid.TryParse(nonce, out _));
        var since = Now.AddHours(-1).ToUnixTimeSeconds();
        Assert.Equal(
            BitstampSigner.Sign("secret456", "key123", "GET", "www.bitstamp.net", "/api/v2/crypto-transactions/deposits/",
                $"?limit=100&offset=0&since={since}", "", nonce, Now.ToUnixTimeMilliseconds()),
            req.Headers["X-Auth-Signature"]);
        Assert.Equal("", req.Body);
        Assert.DoesNotContain("secret456", string.Join(" ", req.Headers.Values) + req.Uri);
    }

    [Fact]
    public async Task Signs_a_post_request_over_content_type_and_body()
    {
        string? contentType = null;
        var http = new FakeHttp().On(r =>
        {
            contentType = r.Content?.Headers.ContentType?.ToString();
            return """{"address":"0xDepositAddress","memo_id":null,"destination_tag":null,"transfer_id":null}""";
        });
        var (client, _) = Create(http);
        await client.GetDepositAddressAsync("USDC", "ethereum");

        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("network=ethereum", req.Body);
        // Exactly the signed text: a charset suffix would break the signature.
        Assert.Equal("application/x-www-form-urlencoded", contentType);
        Assert.Equal(
            BitstampSigner.Sign("secret456", "key123", "POST", "www.bitstamp.net", "/api/v2/usdc_address/", "",
                "application/x-www-form-urlencoded", req.Headers["X-Auth-Nonce"], Now.ToUnixTimeMilliseconds(), "network=ethereum"),
            req.Headers["X-Auth-Signature"]);
    }

    [Fact]
    public async Task A_post_without_parameters_has_no_body_and_no_content_type()
    {
        var hadContent = true;
        var http = new FakeHttp().On(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/websockets_token/", StringComparison.Ordinal))
            {
                hadContent = r.Content is not null;
                return """{"valid_sec":60,"token":"siPaT4m6VGQCdsDCVbLBemiphHQs552e","user_id":4848701}""";
            }
            return "[]";
        });
        var (client, _) = Create(http);
        await client.GetAccountAsync();

        var req = http.Requests[1];
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.False(hadContent);
        Assert.Equal(
            BitstampSigner.Sign("secret456", "key123", "POST", "www.bitstamp.net", "/api/v2/websockets_token/", "",
                "", req.Headers["X-Auth-Nonce"], Now.ToUnixTimeMilliseconds()),
            req.Headers["X-Auth-Signature"]);
        // A fresh nonce for every request.
        Assert.NotEqual(http.Requests[0].Headers["X-Auth-Nonce"], req.Headers["X-Auth-Nonce"]);
    }

    [Fact]
    public async Task Keeps_only_deposits_inside_the_window()
    {
        var before = Now.AddHours(-3).ToUnixTimeSeconds();
        var after = Now.AddMinutes(5).ToUnixTimeSeconds();
        var list = "[" + string.Join(",",
            Deposit("1", "FINALIZED", time: before),
            Deposit("2", "FINALIZED"),
            Deposit("3", "FINALIZED", time: after)) + "]";
        var (client, _) = Create(new FakeHttp().On("/crypto-transactions/deposits/", list));
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now });
        Assert.Equal("2", Assert.Single(deposits).DepositId);
    }

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        // A full page whatever offset is asked for.
        var full = "[" + string.Join(",", Enumerable.Range(0, BitstampClient.PageSize).Select(i => Deposit(i.ToString(), "FINALIZED"))) + "]";
        var http = new FakeHttp().On(_ => full);
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(BitstampClient.PageSize);
        Assert.Equal(ExchangeKind.Bitstamp, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count);
    }

    [Fact]
    public async Task Pages_with_offset_until_a_short_page()
    {
        var full = "[" + string.Join(",", Enumerable.Range(0, BitstampClient.PageSize).Select(i => Deposit(i.ToString(), "FINALIZED"))) + "]";
        var last = "[" + Deposit("9000", "FINALIZED") + "]";
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("offset=0&") ? full : last);
        var (client, _) = Create(http);
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now });
        Assert.Equal(BitstampClient.PageSize + 1, deposits.Count);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("100", http.Requests[1].Query("offset"));
        Assert.Equal(http.Requests[0].Query("since"), http.Requests[1].Query("since"));
    }

    [Fact]
    public async Task Accepts_a_list_inside_an_envelope_and_rejects_anything_else()
    {
        var (client, _) = Create(new FakeHttp().On("/crypto-transactions/deposits/", $$"""{"deposits":[{{Deposit("1", "FINALIZED")}}],"withdrawals":[]}"""));
        Assert.Single(await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }));

        var (odd, _) = Create(new FakeHttp().On("/crypto-transactions/deposits/", """{"count":3,"next":"more"}"""));
        await Assert.ThrowsAsync<ExchangeApiException>(() => odd.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }));
    }

    [Theory]
    [InlineData("1797075000")]
    [InlineData("1797075000000")]
    [InlineData("1797075000000000")]
    [InlineData("1797075000000000000")]
    [InlineData("2026-12-12 11:30:00")]
    [InlineData("2026-12-12T11:30:00Z")]
    [InlineData("2026-12-12T12:30:00+01:00")]
    public void Reads_a_time_in_every_form_it_may_come_in(string value) =>
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(Recent), BitstampClient.ParseTime(value));

    [Fact]
    public void A_missing_time_is_null_and_an_unreadable_one_is_an_error()
    {
        Assert.Null(BitstampClient.ParseTime(null));
        Assert.Null(BitstampClient.ParseTime(""));
        Assert.Throws<FormatException>(() => BitstampClient.ParseTime("yesterday"));
    }

    [Fact]
    public void A_record_without_an_id_gets_one_from_fields_that_never_change()
    {
        const string record = """{"network":"bitcoin","currency":"btc","destinationAddress":"bc1qdest","txid":"abcd","amount":"0.5","datetime":"1797075000","status":"PENDING"}""";
        using var doc = System.Text.Json.JsonDocument.Parse(record);
        var first = BitstampClient.ParseDeposit(doc.RootElement, BitstampExchange.Descriptor.Chains);
        Assert.Equal("tx:abcd:bc1qdest:0.5:1797075000", first.DepositId);
        Assert.Equal("BTC", first.Asset);
        Assert.Equal("bc1qdest", first.Address);

        // The same deposit one status later keeps its id.
        using var later = System.Text.Json.JsonDocument.Parse(record.Replace("PENDING", "FINALIZED"));
        Assert.Equal(first.DepositId, BitstampClient.ParseDeposit(later.RootElement, BitstampExchange.Descriptor.Chains).DepositId);
    }

    [Fact]
    public async Task A_record_without_a_network_has_none()
    {
        var (client, _) = Create(new FakeHttp().On("/crypto-transactions/deposits/",
            $$"""[{"id":7,"currency":"USDC","amount":"5","datetime":{{Recent}},"status":"FINALIZED"}]"""));
        var deposit = Assert.Single(await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-2), To = Now }));
        Assert.Null(deposit.Chain);
        Assert.Null(deposit.NetworkId);
        Assert.Null(deposit.Address);
    }

    [Fact]
    public async Task Reads_the_user_id_as_account_id()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/crypto-transactions/deposits/", "[]")
            .On("/websockets_token/", """{"valid_sec":60,"token":"siPaT4m6VGQCdsDCVbLBemiphHQs552e","user_id":4848701}"""));
        var account = await client.GetAccountAsync();
        Assert.Equal("4848701", account.AccountId);
        Assert.True(account.Permissions.CanRead);
        // Bitstamp has no call that tells what a key may do.
        Assert.Null(account.Permissions.CanWithdraw);
        Assert.Null(account.Permissions.CanTrade);
        Assert.Null(account.Permissions.IpRestricted);
        Assert.Equal("1", http.Requests[0].Query("limit"));
    }

    [Fact]
    public async Task Account_id_is_optional()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/crypto-transactions/deposits/", "[]")
            .On("/websockets_token/", """{"status":"error","reason":"No permission found","code":"API0003"}""", HttpStatusCode.Forbidden));
        var account = await client.GetAccountAsync();
        Assert.Null(account.AccountId);
        Assert.True(account.Permissions.CanRead);
    }

    [Fact]
    public async Task Turns_error_answers_into_exceptions()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/", """{"status":"error","reason":"Invalid signature","code":"API0005"}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.Equal("API0005", ex.Code);
        Assert.Equal("Invalid signature", ex.ExchangeMessage);
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain("secret456", ex.Message);
    }

    [Theory]
    [InlineData("""{"status":"error","reason":{"__all__":["You have only 0.00000000 BTC available."]},"code":"API0030"}""", "API0030", "You have only 0.00000000 BTC available.")]
    [InlineData("""{"error":"Invalid network."}""", null, "Invalid network.")]
    [InlineData("""{"status":"error","reason":{"network":["This field is required."],"amount":["Enter a number."]}}""", null, "network: This field is required.; amount: Enter a number.")]
    public async Task An_error_in_a_successful_answer_is_an_error_too(string json, string? code, string message)
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/usdc_address/", json));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDC", "ethereum"));
        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ExchangeMessage);
    }

    private const string Currencies = """
        [
          {"name":"USD Coin","currency":"USDC","type":"crypto","symbol":"USDC","decimals":5,"logo":"https://assets.example/usdc.svg","available_supply":"52000000000",
           "deposit":"Enabled","withdrawal":"Enabled","networks":[
            {"network":"ethereum","withdrawal_minimum_amount":"10.00000","withdrawal_decimals":5,"deposit":"Enabled","withdrawal":"Enabled"},
            {"network":"stellar","withdrawal_minimum_amount":"1.00000","withdrawal_decimals":5,"deposit":"Disabled","withdrawal":"Enabled"},
            {"network":"avalanche-c-chain","withdrawal_minimum_amount":"5.00000","withdrawal_decimals":5,"deposit":"Enabled","withdrawal":"Paused"},
            {"network":"xrpl","withdrawal_minimum_amount":"1.00000","withdrawal_decimals":5,"deposit":true,"withdrawal":false},
            {"network":"songbird","withdrawal_minimum_amount":"1.00000","withdrawal_decimals":5}
           ]},
          {"name":"Bitcoin","currency":"btc","type":"crypto","symbol":"BTC","decimals":8,"deposit":"Enabled","withdrawal":"Enabled","networks":[
            {"network":"bitcoin","withdrawal_minimum_amount":"0.00020000","withdrawal_decimals":8,"deposit":"Enabled","withdrawal":"Enabled"},
            {"network":"lightning","withdrawal_minimum_amount":"0.00000001","withdrawal_decimals":8,"deposit":"Enabled","withdrawal":"Enabled"}
           ]},
          {"name":"Dogecoin","currency":"DOGE","type":"crypto","decimals":8,"deposit":"Disabled","withdrawal":"Enabled","networks":[
            {"network":"doge","withdrawal_minimum_amount":"10","withdrawal_decimals":8,"deposit":"Enabled","withdrawal":"Enabled"}
           ]},
          {"name":"XRP","currency":"XRP","type":"crypto","decimals":6,"deposit":"Enabled","withdrawal":"Enabled","networks":[
            {"network":"xrpl","withdrawal_minimum_amount":"20","withdrawal_decimals":6,"deposit":"Enabled","withdrawal":"Enabled"}
           ]},
          {"name":"Cardano","currency":"ADA","type":"crypto","decimals":6,"deposit":"Enabled","withdrawal":"Enabled","networks":[
            {"network":"cardana","withdrawal_minimum_amount":"2","withdrawal_decimals":6,"deposit":"Enabled","withdrawal":"Enabled"}
           ]},
          {"name":"US Dollar","currency":"USD","type":"fiat","symbol":"$","decimals":2,"deposit":"Enabled","withdrawal":"Enabled","networks":[]}
        ]
        """;

    private const string Fees = """
        [
          {"currency":"btc","fee":"0.00015000","network":"bitcoin"},
          {"currency":"usdc","fee":"5.00000","network":"ethereum"},
          {"currency":"usdc","fee":"0.10000","network":"Stellar"},
          {"currency":"xrp","fee":"0.02"},
          {"currency":"usdc","fee":"9"}
        ]
        """;

    [Fact]
    public async Task Lists_every_asset_and_network_with_limits()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v2/currencies/", Currencies)
            .On("/api/v2/fees/withdrawal/", Fees));
        var networks = await client.GetAssetNetworksAsync();

        var usdc = networks.Where(n => n.Asset == "USDC").ToDictionary(n => n.NetworkId);
        Assert.Equal(["avalanche-c", "ethereum", "stellar", "x-songbird", "xrp"], usdc.Keys.Order());
        Assert.Equal("ethereum", usdc["ethereum"].Chain);
        Assert.True(usdc["ethereum"].DepositEnabled);
        Assert.Equal(5.0m, usdc["ethereum"].WithdrawFee);
        Assert.Equal(10m, usdc["ethereum"].WithdrawMin);
        Assert.Equal(5, usdc["ethereum"].WithdrawPrecision);
        Assert.False(usdc["stellar"].DepositEnabled);
        Assert.True(usdc["stellar"].WithdrawEnabled);
        Assert.Equal(0.1m, usdc["stellar"].WithdrawFee);
        Assert.Equal("avalanche-c-chain", usdc["avalanche-c"].Chain);
        // Any word but "Enabled" means off; a fee without a network is not spread over several networks.
        Assert.False(usdc["avalanche-c"].WithdrawEnabled);
        Assert.Null(usdc["avalanche-c"].WithdrawFee);
        Assert.True(usdc["xrp"].DepositEnabled);
        Assert.False(usdc["xrp"].WithdrawEnabled);
        Assert.True(usdc["x-songbird"].DepositEnabled);
        // The catalogue has none of these.
        Assert.Null(usdc["ethereum"].MinDeposit);
        Assert.Null(usdc["ethereum"].Confirmations);
        Assert.Null(usdc["ethereum"].MemoRequired);

        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.Equal(0.00015m, btc.WithdrawFee);
        Assert.DoesNotContain(networks, n => n.Chain == "lightning");

        // The asset's own switch closes every network of it.
        var doge = Assert.Single(networks, n => n.Asset == "DOGE");
        Assert.Equal("dogecoin", doge.NetworkId);
        Assert.False(doge.DepositEnabled);
        Assert.True(doge.WithdrawEnabled);

        var xrp = Assert.Single(networks, n => n.Asset == "XRP");
        Assert.Equal("xrp", xrp.NetworkId);
        Assert.Equal(0.02m, xrp.WithdrawFee);
        Assert.Equal("cardano", Assert.Single(networks, n => n.Asset == "ADA").NetworkId);
        Assert.DoesNotContain(networks, n => n.Asset == "USD");

        // The currency list is public; only the fee list needs the key.
        Assert.Equal(HttpMethod.Get, http.Requests[0].Method);
        Assert.False(http.Requests[0].Headers.ContainsKey("X-Auth"));
        Assert.Equal(HttpMethod.Post, http.Requests[1].Method);
        Assert.True(http.Requests[1].Headers.ContainsKey("X-Auth-Signature"));
    }

    [Fact]
    public async Task Every_network_of_an_asset_carries_the_name_the_exchange_gives_the_asset()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/api/v2/currencies/", Currencies)
            .On("/api/v2/fees/withdrawal/", Fees));
        var networks = await client.GetAssetNetworksAsync();

        Assert.All(networks.Where(n => n.Asset == "USDC"), n => Assert.Equal("USD Coin", n.AssetName));
        Assert.Equal(5, networks.Count(n => n.Asset == "USDC"));
        Assert.All(networks.Where(n => n.Asset == "BTC"), n => Assert.Equal("Bitcoin", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "DOGE"), n => Assert.Equal("Dogecoin", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "ADA"), n => Assert.Equal("Cardano", n.AssetName));
        Assert.DoesNotContain(networks, n => n.AssetName is null);
    }

    [Fact]
    public async Task Networks_are_listed_even_when_the_fees_cannot_be_read()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/api/v2/currencies/", Currencies)
            .On("/api/v2/fees/withdrawal/", """{"status":"error","reason":"No permission found","code":"API0003"}""", HttpStatusCode.Forbidden));
        var networks = await client.GetAssetNetworksAsync();
        Assert.NotEmpty(networks);
        Assert.All(networks, n => Assert.Null(n.WithdrawFee));
    }

    [Fact]
    public async Task Fetches_the_address_of_one_asset_on_one_network()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v2/xrp_address/",
            """{"address":"rDsbeomae4FXwgQTJp9Rs64Qg9vDiTCdBv","memo_id":null,"destination_tag":101764890,"transfer_id":null}"""));
        var address = await client.GetDepositAddressAsync("XRP", "xrpl");
        Assert.Equal("rDsbeomae4FXwgQTJp9Rs64Qg9vDiTCdBv", address.Address);
        Assert.Equal("101764890", address.Memo);
        Assert.Equal("XRP", address.Asset);
        Assert.Equal("xrpl", address.Chain);
        Assert.Equal("xrp", address.NetworkId);
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v2/xrp_address/", req.Uri.AbsolutePath);
        Assert.Equal("network=xrpl", req.Body);
    }

    [Fact]
    public async Task A_memo_id_is_returned_as_memo()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/xlm_address/",
            """{"address":"GDQP2KPQGKIHYJGXNUIYOMHARUARCA7DJT5FO2FFOOKY3B2WSQHG4W37","memo_id":"1010101","destination_tag":null,"network":"Stellar"}"""));
        var address = await client.GetDepositAddressAsync("xlm", "stellar");
        Assert.Equal("1010101", address.Memo);
        Assert.Equal("XLM", address.Asset);
        Assert.Equal("stellar", address.NetworkId);
    }

    [Fact]
    public async Task An_empty_address_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/usdc_address/", """{"address":"","memo_id":null,"destination_tag":null}"""));
        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDC", "ethereum"));
    }

    [Fact]
    public async Task An_address_on_another_network_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v2/usdc_address/", """{"address":"0xabc","network":"ethereum"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDC", "stellar"));
        Assert.Contains("ethereum", ex.Message);
    }

    [Fact]
    public async Task An_asset_code_that_is_not_a_code_is_refused()
    {
        var (client, http) = Create(new FakeHttp());
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetDepositAddressAsync("../balance", "ethereum"));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Withdrawals_are_not_offered()
    {
        var (client, http) = Create(new FakeHttp());
        Assert.False(client.SupportsWithdrawal);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetBalancesAsync(null));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.WithdrawAsync(new WithdrawalRequest
        {
            Asset = "BTC", Chain = "bitcoin", Address = "bc1qdest", Amount = 1m, ClientId = "x1"
        }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void Descriptor_describes_the_exchange()
    {
        var d = BitstampExchange.Descriptor;
        Assert.Equal(ExchangeKind.Bitstamp, d.Kind);
        Assert.Equal("bitstamp", d.Id);
        Assert.False(d.RequiresPassphrase);
        Assert.False(d.NetworkKnownForEveryDeposit);
        Assert.Equal(PushSupport.None, d.Push);
        Assert.Null(d.CreatePushClient);
        Assert.Null(d.Webhook);
        Assert.True(d.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Null(d.InternalTransferIdLabel);
        Assert.NotEmpty(d.KeyHints);
        Assert.Equal("bitstamp", d.Tickers!.Id);

        var region = Assert.Single(d.Regions);
        Assert.Equal("global", region.Id);
        Assert.Equal(new Uri("https://www.bitstamp.net/api/v2/"), region.RestBase);
        Assert.Null(region.WebSocketBase);

        var client = d.CreateClient(new FakeHttp().Client(), Options(), TimeProvider.System);
        Assert.IsType<BitstampClient>(client);
        Assert.Equal(ExchangeKind.Bitstamp, client.Exchange);
    }

    [Fact]
    public async Task A_custom_address_is_signed_with_its_own_host_and_port()
    {
        var http = new FakeHttp().On("/crypto-transactions/deposits/", "[]");
        var client = new BitstampClient(http.Client(), Options(new Uri("https://sandbox.example.test:8443/api/v2")), new FixedTime(Now));
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        var req = Assert.Single(http.Requests);
        Assert.Equal("/api/v2/crypto-transactions/deposits/", req.Uri.AbsolutePath);
        Assert.Equal(
            BitstampSigner.Sign("secret456", "key123", "GET", "sandbox.example.test:8443", "/api/v2/crypto-transactions/deposits/",
                req.Uri.Query, "", req.Headers["X-Auth-Nonce"], Now.ToUnixTimeMilliseconds()),
            req.Headers["X-Auth-Signature"]);
        Assert.Throws<ArgumentException>(() => new BitstampClient(new FakeHttp().Client(), Options(new Uri("http://example.test"))));
    }
}
