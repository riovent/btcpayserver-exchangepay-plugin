using System.Net;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.KuCoin;

namespace ExchangePay.Core.Tests;

public class KuCoinClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static (KuCoinClient, FakeHttp) Create(FakeHttp http, string? region = null) =>
        (new KuCoinClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.KuCoin,
            Credentials = new ExchangeCredentials("key123", "secret456", "pass789"),
            Region = region
        }, new FixedTime(Now)), http);

    private static string Page(string items, int totalPage = 1) =>
        $$$"""{"code":"200000","data":{"currentPage":1,"pageSize":500,"totalNum":1,"totalPage":{{{totalPage}}},"items":[{{{items}}}]}}""";

    private const string Empty = """{"code":"200000","data":{"currentPage":1,"pageSize":500,"totalNum":0,"totalPage":0,"items":[]}}""";

    private const string UsdtDeposits = """
        {"code":"200000","data":{"currentPage":1,"pageSize":500,"totalNum":7,"totalPage":1,"items":[
          {"id":"69425929fc86870007ecd8b1","currency":"USDT","chain":"trx","status":"SUCCESS","subStatus":null,"url":null,
           "address":"TSv3L1fS7yA3SxzKD8c1qdX4nLP6rqNxYz","memo":"","isInner":false,"amount":"25.50000000","fee":"0.00000000",
           "walletTxId":"3e2f1a9c8b7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c9d8e7f6a5b4c3d2e1f@TSv3L1fS7yA3SxzKD8c1qdX4nLP6rqNxYz",
           "createdAt":1797069600000,"updatedAt":1797069660000,"remark":"Deposit","arrears":false,"needSubmitWht":null},
          {"id":"69425929fc86870007ecd8b2","currency":"USDT","chain":"eth","status":"PROCESSING",
           "address":"0x0a2586d5a901c8e7e68f6b0dc83bfd8bd8600ff5","memo":"","isInner":false,"amount":"100.25","fee":"0",
           "walletTxId":"0xabc","createdAt":1797070800000,"updatedAt":1797070800000,"remark":"","arrears":false},
          {"id":"69425929fc86870007ecd8b3","currency":"USDT","chain":"ton","status":"WAIT_TRM_MGT",
           "address":"EQCA1BI4QRZ8qYmskSRDzJmkucGodYRTZCf_b9hckjla6dZl","memo":"2085202643","isInner":false,"amount":"7","fee":"0.1",
           "walletTxId":"ton-tx","createdAt":1797071400000,"updatedAt":1797071400000,"remark":"","arrears":false},
          {"id":"69425929fc86870007ecd8b4","currency":"USDT","chain":"bsc","status":"TRM_MGT_REJECTED",
           "address":"0x0a2586d5a901c8e7e68f6b0dc83bfd8bd8600ff5","memo":"","isInner":false,"amount":"3","fee":"0",
           "walletTxId":"0xdef","createdAt":1797072000000,"updatedAt":1797072000000,"remark":"","arrears":false},
          {"id":"69425929fc86870007ecd8b5","currency":"USDT","chain":"trx","status":"FAILURE",
           "address":"TSv3L1fS7yA3SxzKD8c1qdX4nLP6rqNxYz","memo":"","isInner":false,"amount":"4","fee":"0",
           "walletTxId":"0xfail","createdAt":1797072100000,"updatedAt":1797072100000,"remark":"","arrears":false},
          {"id":"69425929fc86870007ecd8b6","currency":"USDT","chain":"trx","status":"SUCCESS",
           "address":"TSv3L1fS7yA3SxzKD8c1qdX4nLP6rqNxYz","memo":"","isInner":false,"amount":"9","fee":"0",
           "walletTxId":"0xback","createdAt":1797072200000,"updatedAt":1797072300000,"remark":"","arrears":true},
          {"id":"69425929fc86870007ecd8b7","currency":"USDT","chain":"newchain9","status":"SOMETHING_NEW",
           "address":"abc","memo":"","isInner":false,"amount":"1","fee":"0",
           "walletTxId":"0xnew","createdAt":1797072400000,"updatedAt":1797072400000,"remark":"","arrears":false}
        ]}}
        """;

    [Fact]
    public async Task Reads_deposits_asset_by_asset_and_signs_every_request()
    {
        var (client, http) = Create(new FakeHttp()
            .On("currency=USDT", UsdtDeposits)
            .On("/api/v1/deposits", Empty));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-3), To = Now, Assets = ["usdt", "BTC", "USDT"] }))
            .OrderBy(d => d.DepositId).ToArray();

        Assert.Equal(7, deposits.Length);
        var first = deposits[0];
        Assert.Equal("69425929fc86870007ecd8b1", first.DepositId);
        Assert.Equal("USDT", first.Asset);
        Assert.Equal("trx", first.Chain);
        Assert.Equal("tron", first.NetworkId);
        Assert.Equal(25.5m, first.Amount);
        Assert.Equal(0m, first.Fee);
        Assert.Equal(DepositState.Settled, first.State);
        Assert.Equal("SUCCESS", first.RawStatus);
        Assert.False(first.IsInternal);
        Assert.Equal("3e2f1a9c8b7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c9d8e7f6a5b4c3d2e1f", first.TxId);
        Assert.Equal("TSv3L1fS7yA3SxzKD8c1qdX4nLP6rqNxYz", first.Address);
        Assert.Null(first.Memo);
        Assert.Null(first.From);
        // The time the deposit was first seen, not the time of its last change.
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797069600000), first.Timestamp);

        Assert.Equal(DepositState.Pending, deposits[1].State);
        Assert.Equal("ethereum", deposits[1].NetworkId);
        // A compliance review holds the deposit until the account owner answers.
        Assert.Equal(DepositState.Held, deposits[2].State);
        Assert.Equal("2085202643", deposits[2].Memo);
        Assert.Equal("ton", deposits[2].NetworkId);
        Assert.Equal(0.1m, deposits[2].Fee);
        Assert.Equal(DepositState.Failed, deposits[3].State);
        Assert.Equal(DepositState.Failed, deposits[4].State);
        // Credited and taken back again: the account owes the amount.
        Assert.Equal(DepositState.Failed, deposits[5].State);
        Assert.Equal("SUCCESS", deposits[5].RawStatus);
        // A status and a network nobody knows yet: not paid, and the network still has an id.
        Assert.Equal(DepositState.Pending, deposits[6].State);
        Assert.Equal("SOMETHING_NEW", deposits[6].RawStatus);
        Assert.Equal("x-newchain9", deposits[6].NetworkId);

        // One request per asset, each asset once.
        Assert.Equal(["USDT", "BTC"], http.Requests.Select(r => r.Query("currency")));
        var req = http.Requests[0];
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("api.kucoin.com", req.Uri.Host);
        Assert.Equal("/api/v1/deposits", req.Uri.AbsolutePath);
        Assert.Equal(Now.AddHours(-3).ToUnixTimeMilliseconds().ToString(), req.Query("startAt"));
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), req.Query("endAt"));
        Assert.Equal("1", req.Query("currentPage"));
        Assert.Equal("500", req.Query("pageSize"));

        var timestamp = Now.ToUnixTimeMilliseconds();
        Assert.Equal("key123", req.Headers["KC-API-KEY"]);
        Assert.Equal(timestamp.ToString(), req.Headers["KC-API-TIMESTAMP"]);
        Assert.Equal("3", req.Headers["KC-API-KEY-VERSION"]);
        // The passphrase is sent as an HMAC of itself, never as typed.
        Assert.Equal(RequestSigner.KuCoinPassphrase("secret456", "pass789"), req.Headers["KC-API-PASSPHRASE"]);
        Assert.NotEqual("pass789", req.Headers["KC-API-PASSPHRASE"]);
        // Signed: timestamp + method + path with the query exactly as sent + empty body.
        Assert.Equal(RequestSigner.KuCoin("secret456", timestamp, "GET", req.Uri.PathAndQuery), req.Headers["KC-API-SIGN"]);
    }

    [Theory]
    [InlineData("SUCCESS", DepositState.Settled)]
    [InlineData("PRE_SUCCESS", DepositState.Processing)]
    [InlineData("PROCESSING", DepositState.Pending)]
    [InlineData("FAILURE", DepositState.Failed)]
    [InlineData("ROLLBACK", DepositState.Failed)]
    [InlineData("ROLLBACKING", DepositState.Pending)]
    [InlineData("TRM_MGT_REJECTED", DepositState.Failed)]
    [InlineData("RISK_MGT_REJECTED", DepositState.Failed)]
    [InlineData("WAIT_TRM_MGT", DepositState.Held)]
    [InlineData("WAIT_RISK_MGT", DepositState.Held)]
    [InlineData("success", DepositState.Settled)]
    [InlineData("", DepositState.Pending)]
    [InlineData("BRAND_NEW", DepositState.Pending)]
    public void Maps_every_status(string status, DepositState expected) =>
        Assert.Equal(expected, KuCoinClient.MapStatus(status));

    // KuCoin's own sample: one transfer to the account's e-mail, one to its deposit address. Neither has an id.
    private const string InnerDeposits = """
        {"code":"200000","data":{"currentPage":1,"pageSize":50,"totalNum":2,"totalPage":1,"items":[
         {"currency":"USDT","chain":"","status":"SUCCESS","address":"a435*****@gmail.com","memo":"","isInner":true,"amount":"1.00000000","fee":"0.00000000","walletTxId":null,"createdAt":1728555875000,"updatedAt":1728555875000,"remark":"","arrears":false},
         {"currency":"USDT","chain":"trx","status":"SUCCESS","address":"TSv3L1fS7******X4nLP6rqNxYz","memo":"","isInner":true,"amount":"6.00000000","fee":"0.00000000","walletTxId":null,"createdAt":1721730920000,"updatedAt":1721730920000,"remark":"","arrears":false}]}}
        """;

    [Fact]
    public async Task Transfers_from_other_users_are_internal_deposits()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/deposits", InnerDeposits));
        var deposits = (await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }))
            .OrderByDescending(d => d.Timestamp).ToArray();

        Assert.Equal(2, deposits.Length);
        var toAccount = deposits[0];
        Assert.True(toAccount.IsInternal);
        Assert.Equal(DepositState.Settled, toAccount.State);
        Assert.Equal(1m, toAccount.Amount);
        // Sent to the UID, e-mail or phone: no network, and the "address" is the masked sender.
        Assert.Null(toAccount.Chain);
        Assert.Null(toAccount.NetworkId);
        Assert.Null(toAccount.Address);
        Assert.Equal("a435*****@gmail.com", toAccount.From);
        Assert.Null(toAccount.TxId);

        var toAddress = deposits[1];
        Assert.True(toAddress.IsInternal);
        Assert.Equal("trx", toAddress.Chain);
        Assert.Equal("tron", toAddress.NetworkId);
        Assert.Equal("TSv3L1fS7******X4nLP6rqNxYz", toAddress.Address);
        Assert.Null(toAddress.From);

        Assert.StartsWith(KuCoinClient.FallbackIdPrefix, toAccount.DepositId);
        Assert.StartsWith(KuCoinClient.FallbackIdPrefix, toAddress.DepositId);
        Assert.NotEqual(toAccount.DepositId, toAddress.DepositId);
    }

    [Fact]
    public void A_record_without_an_id_gets_one_that_survives_status_changes()
    {
        static DepositRecord Parse(string status, string amount, string updatedAt)
        {
            using var doc = JsonDocument.Parse(
                $$"""{"currency":"USDT","chain":"TRX","status":"{{status}}","address":"TSv3","memo":"","isInner":false,"amount":"{{amount}}","fee":"0","walletTxId":"0xold@TSv3","createdAt":1797072600000,"updatedAt":{{updatedAt}},"remark":"","arrears":false}""");
            return KuCoinClient.ParseDeposit(doc.RootElement, KuCoinExchange.Descriptor.Chains);
        }

        var pending = Parse("PROCESSING", "1.5", "1797072600000");
        var settled = Parse("SUCCESS", "1.50000000", "1797072999000");
        Assert.Equal(pending.DepositId, settled.DepositId);
        Assert.Equal(KuCoinClient.FallbackIdPrefix.Length + 32, pending.DepositId.Length);
        Assert.NotEqual(pending.DepositId, Parse("SUCCESS", "1.6", "1797072600000").DepositId);
        Assert.Equal("0xold", pending.TxId);
        Assert.Equal("tron", pending.NetworkId);
    }

    [Fact]
    public async Task The_history_cannot_be_read_without_naming_the_assets()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/deposits", Empty));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now }));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Splits_long_ranges_into_windows_of_a_week()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/deposits", Empty));
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddDays(-20), To = Now, Assets = ["USDT"] });
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(Now.AddDays(-20).ToUnixTimeMilliseconds().ToString(), http.Requests[0].Query("startAt"));
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), http.Requests[2].Query("endAt"));
        for (var i = 0; i < http.Requests.Count; i++)
        {
            var span = long.Parse(http.Requests[i].Query("endAt")) - long.Parse(http.Requests[i].Query("startAt"));
            Assert.True(span <= KuCoinClient.MaxWindow.TotalMilliseconds);
            if (i > 0)
                Assert.Equal(http.Requests[i - 1].Query("endAt"), http.Requests[i].Query("startAt"));
        }
    }

    private static string Items(int count, int firstId) => string.Join(",", Enumerable.Range(firstId, count).Select(i =>
        $$"""{"id":"d{{i}}","currency":"USDT","chain":"trx","status":"SUCCESS","address":"T1","memo":"","isInner":false,"amount":"1","fee":"0","walletTxId":"tx{{i}}","createdAt":1797069600000,"updatedAt":1797069600000}"""));

    [Fact]
    public async Task A_deposit_list_that_does_not_end_is_given_up()
    {
        // Full pages, and a count of pages that is never reached.
        var http = new FakeHttp().On("/api/v1/deposits", Page(Items(KuCoinClient.PageSize, 0), totalPage: int.MaxValue));
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }));

        var most = Exchanges.ExchangeClientBase.MaxPagesOf(KuCoinClient.PageSize);
        Assert.Equal(ExchangeKind.KuCoin, ex.Exchange);
        Assert.EndsWith($": The list did not end within {most} pages, so it could not be read to its end.", ex.Message);
        // What was read so far is not handed out as the history, and a list cut short proves nothing.
        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(most, http.Requests.Count);
    }

    [Fact]
    public async Task Pages_until_a_short_page()
    {
        var http = new FakeHttp().On(r => r.RequestUri!.Query.Contains("currentPage=1&")
            ? Page(Items(KuCoinClient.PageSize, 0), totalPage: 2)
            : Page(Items(3, KuCoinClient.PageSize), totalPage: 2));
        var (client, _) = Create(http);
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] });
        Assert.Equal(KuCoinClient.PageSize + 3, deposits.Count);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("2", http.Requests[1].Query("currentPage"));
    }

    [Fact]
    public async Task A_full_last_page_is_not_followed_by_another_request()
    {
        var http = new FakeHttp().On("/api/v1/deposits", Page(Items(KuCoinClient.PageSize, 0), totalPage: 1));
        var (client, _) = Create(http);
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] });
        Assert.Equal(KuCoinClient.PageSize, deposits.Count);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Turns_error_answers_into_exceptions()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/deposits", """{"code":"400003","msg":"KC-API-KEY not exists"}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }));
        Assert.Equal(ExchangeKind.KuCoin, ex.Exchange);
        Assert.Equal("400003", ex.Code);
        Assert.Equal("KC-API-KEY not exists", ex.ExchangeMessage);
        Assert.True(ex.IsAuthenticationError);
        Assert.DoesNotContain("secret456", ex.Message);
        Assert.DoesNotContain("pass789", ex.Message);
    }

    [Fact]
    public async Task An_error_code_in_a_successful_answer_is_an_exception_too()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/deposits", """{"code":"400100","msg":"Invalid currency"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["NOPE"] }));
        Assert.Equal("400100", ex.Code);
        Assert.False(ex.IsRateLimited);
    }

    [Fact]
    public async Task The_rate_limit_code_is_recognised_whatever_the_http_status()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/deposits", """{"code":"429000","msg":"Too Many Requests"}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }));
        Assert.True(ex.IsRateLimited);
    }

    private static string Version(HttpRequestMessage request) => request.Headers.GetValues("KC-API-KEY-VERSION").Single();

    [Fact]
    public async Task A_key_made_as_version_2_is_recognised_and_remembered()
    {
        var http = new FakeHttp().On(r => Version(r) == "3" ? """{"code":"400004","msg":"Invalid KC-API-PASSPHRASE"}""" : Empty);
        var (client, _) = Create(http);
        var query = new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] };
        Assert.Empty(await client.GetDepositsAsync(query));
        Assert.Empty(await client.GetDepositsAsync(query));

        // Refused as version 3, accepted as version 2, and from then on asked as version 2 straight away.
        Assert.Equal(["3", "2", "2"], http.Requests.Select(r => r.Headers["KC-API-KEY-VERSION"]));
        // Only the version header differs between the two tries.
        Assert.Equal(http.Requests[0].Uri, http.Requests[1].Uri);
        Assert.Equal(http.Requests[0].Headers["KC-API-SIGN"], http.Requests[1].Headers["KC-API-SIGN"]);
        Assert.Equal(http.Requests[0].Headers["KC-API-PASSPHRASE"], http.Requests[1].Headers["KC-API-PASSPHRASE"]);
    }

    [Fact]
    public async Task A_wrong_passphrase_is_reported_with_the_first_answer()
    {
        var http = new FakeHttp().On(r => Version(r) == "3"
            ? """{"code":"400004","msg":"Invalid KC-API-PASSPHRASE"}"""
            : """{"code":"400005","msg":"Invalid KC-API-SIGN"}""");
        var (client, _) = Create(http);
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }));
        Assert.Equal("400004", ex.Code);
        Assert.Equal(2, http.Requests.Count);
        Assert.DoesNotContain("pass789", ex.Message);
    }

    [Fact]
    public async Task Other_errors_are_not_tried_again()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/deposits", """{"code":"400007","msg":"Access denied, require more permission"}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT"] }));
        Assert.Equal("400007", ex.Code);
        Assert.Single(http.Requests);
    }

    private const string KeyInfo =
        """{"code":"200000","data":{"remark":"account1","apiKey":"6705f5c311545b000157d3eb","apiVersion":3,"permission":"General,Futures,Spot,Earn,InnerTransfer,Transfer,Margin","ipWhitelist":"203.**.154.**,103.**.34.**","createdAt":1728443843000,"uid":165111215,"isMaster":true}}""";

    [Fact]
    public async Task Reads_account_id_and_key_permissions()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/user/api-key", KeyInfo));
        var account = await client.GetAccountAsync();
        Assert.Equal("165111215", account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.True(account.Permissions.CanTrade);
        // KuCoin calls the withdrawal permission "Transfer".
        Assert.True(account.Permissions.CanWithdraw);
        Assert.True(account.Permissions.IpRestricted);
        Assert.Contains(account.Permissions.Notes, n => n.Contains("move funds"));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_read_only_key_on_a_sub_account_is_reported_as_such()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/user/api-key",
            """{"code":"200000","data":{"remark":"shop","apiKey":"k","apiVersion":3,"permission":"General","ipWhitelist":"","createdAt":1728443843000,"uid":165111215,"isMaster":false,"subName":"shop1","siteType":"australia","expiredAt":1799999999000}}"""));
        var account = await client.GetAccountAsync();
        Assert.True(account.Permissions.CanRead);
        Assert.False(account.Permissions.CanTrade);
        Assert.False(account.Permissions.CanWithdraw);
        Assert.False(account.Permissions.IpRestricted);
        Assert.Contains(account.Permissions.Notes, n => n.Contains("sub-account"));
        Assert.Contains(account.Permissions.Notes, n => n.Contains("australia"));
        Assert.Contains(account.Permissions.Notes, n => n.Contains("expires"));
    }

    [Fact]
    public async Task Account_id_is_optional()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v1/user/api-key", """{"code":"404","msg":"Not Found"}""", HttpStatusCode.NotFound)
            .On("/api/v1/accounts", """{"code":"200000","data":[]}"""), "tr");
        var account = await client.GetAccountAsync();
        Assert.Null(account.AccountId);
        Assert.True(account.Permissions.CanRead);
        Assert.Null(account.Permissions.CanWithdraw);
        Assert.Null(account.Permissions.IpRestricted);
        Assert.Equal("main", http.Requests[1].Query("type"));
    }

    [Fact]
    public async Task A_key_the_exchange_rejects_is_an_error()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v1/", """{"code":"400004","msg":"Invalid KC-API-PASSPHRASE"}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetAccountAsync());
        Assert.True(ex.IsAuthenticationError);
    }

    private const string Currencies = """
        {"code":"200000","data":[
          {"currency":"BTC","name":"BTC","fullName":"Bitcoin","precision":8,"confirms":null,"contractAddress":null,"isMarginEnabled":true,"isDebitEnabled":true,"chains":[
            {"chainName":"BTC-Segwit","withdrawalMinSize":"0.0008","depositMinSize":"0.00003","withdrawFeeRate":"0","withdrawalMinFee":"0.0005","isWithdrawEnabled":false,"isDepositEnabled":true,"confirms":3,"preConfirms":1,"contractAddress":"","withdrawPrecision":8,"maxWithdraw":null,"maxDeposit":null,"needTag":false,"chainId":"bech32"},
            {"chainName":"BTC","withdrawalMinSize":"0.001","depositMinSize":"0.0002","withdrawFeeRate":"0","withdrawalMinFee":"0.0005","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":3,"preConfirms":1,"contractAddress":"","withdrawPrecision":8,"maxWithdraw":null,"maxDeposit":null,"needTag":false,"chainId":"btc"},
            {"chainName":"Lightning Network","withdrawalMinSize":"0.00001","depositMinSize":"0.00001","withdrawFeeRate":"0","withdrawalMinFee":"0.00002","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":1,"preConfirms":1,"contractAddress":"","withdrawPrecision":8,"maxWithdraw":null,"maxDeposit":"0.03","needTag":false,"chainId":"btcln"}
          ]},
          {"currency":"USDT","name":"USDT","fullName":"Tether","precision":8,"chains":[
            {"chainName":"ERC20","withdrawalMinSize":"30","depositMinSize":"1","withdrawFeeRate":"0.002","withdrawalMinFee":"5.5","withdrawMaxFee":"36","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":64,"preConfirms":12,"contractAddress":"0xdac17f958d2ee523a2206206994597c13d831ec7","withdrawPrecision":6,"needTag":false,"chainId":"eth"},
            {"chainName":"TRC20","withdrawalMinSize":"4","depositMinSize":"1","withdrawFeeRate":"0","withdrawalMinFee":"1.99","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":3,"preConfirms":3,"contractAddress":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","withdrawPrecision":6,"needTag":false,"chainId":"trx"},
            {"chainName":"Polygon POS","withdrawalMinSize":"1.6","depositMinSize":null,"withdrawFeeRate":"0","withdrawalMinFee":"0.8","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":300,"preConfirms":200,"contractAddress":"0xc2132d05d31c914a87c6611c10748aeb04b58e8f","withdrawPrecision":6,"needTag":false,"chainId":"matic"},
            {"chainName":"TON","withdrawalMinSize":"1","depositMinSize":"0.1","withdrawFeeRate":"0","withdrawalMinFee":"0.5","isWithdrawEnabled":false,"isDepositEnabled":true,"confirms":1,"preConfirms":1,"contractAddress":"EQCx","withdrawPrecision":6,"needTag":false,"chainId":"ton2"},
            {"chainName":"TON","withdrawalMinSize":"1","depositMinSize":"0.1","withdrawFeeRate":"0","withdrawalMinFee":"0.5","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":1,"preConfirms":1,"contractAddress":"EQCx","withdrawPrecision":6,"needTag":true,"chainId":"ton"},
            {"chainName":"KCC","withdrawalMinSize":"1","depositMinSize":"0","withdrawFeeRate":"0","withdrawalMinFee":"0.1","isWithdrawEnabled":false,"isDepositEnabled":false,"confirms":20,"preConfirms":20,"contractAddress":"0x0039","withdrawPrecision":8,"needTag":false,"chainId":"kcc"}
          ]},
          {"currency":"USDC","name":"USDC","fullName":"USD Coin","precision":8,"chains":[
            {"chainName":"ERC20","withdrawalMinSize":"1","depositMinSize":"0.5","withdrawFeeRate":"0.002","withdrawalMinFee":"5.5","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":64,"contractAddress":"0xa0b8","withdrawPrecision":6,"needTag":false,"chainId":"eth"}
          ]},
          {"currency":"XRP","name":"XRP","fullName":"XRP","precision":8,"chains":[
            {"chainName":"XRP","withdrawalMinSize":"14","depositMinSize":"0.1","withdrawFeeRate":"0","withdrawalMinFee":"0.3","isWithdrawEnabled":true,"isDepositEnabled":true,"confirms":12,"preConfirms":12,"contractAddress":"","withdrawPrecision":6,"needTag":true,"chainId":"xrp"}
          ]},
          {"currency":"EUR","name":"EUR","fullName":"Euro","precision":2,"chains":[{"chainName":"SEPA","isWithdrawEnabled":true,"isDepositEnabled":true,"chainId":"sepa"}]},
          {"currency":"OLD","name":"OLD","fullName":"Delisted","precision":8,"chains":null}
        ]}
        """;

    [Fact]
    public async Task The_most_one_withdrawal_takes_is_read_for_each_chain()
    {
        var (documented, _) = Create(new FakeHttp().On("/api/v3/currencies", Currencies));
        // The documentation's example names no figure anywhere.
        Assert.All(await documented.GetAssetNetworksAsync(), n => Assert.Null(n.WithdrawMax));

        var (client, _) = Create(new FakeHttp().On("/api/v3/currencies", """
            {"code":"200000","data":[{"currency":"USDT","name":"USDT","fullName":"Tether","precision":8,"chains":[
              {"chainName":"TRC20","withdrawalMinSize":"4","depositMinSize":"1","withdrawFeeRate":"0","withdrawalMinFee":"1.99","isWithdrawEnabled":true,"isDepositEnabled":true,
               "confirms":3,"preConfirms":1,"contractAddress":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","withdrawPrecision":6,"maxWithdraw":"250000","maxDeposit":null,"needTag":false,"chainId":"trx"},
              {"chainName":"ERC20","withdrawalMinSize":"10","depositMinSize":"1","withdrawFeeRate":"0","withdrawalMinFee":"3","isWithdrawEnabled":true,"isDepositEnabled":true,
               "confirms":12,"preConfirms":6,"contractAddress":"0xdac17f958d2ee523a2206206994597c13d831ec7","withdrawPrecision":6,"maxWithdraw":null,"maxDeposit":null,"needTag":false,"chainId":"eth"},
              {"chainName":"Polygon","withdrawalMinSize":"2","depositMinSize":"1","withdrawFeeRate":"0","withdrawalMinFee":"0.5","isWithdrawEnabled":true,"isDepositEnabled":true,
               "confirms":200,"preConfirms":100,"contractAddress":"0xc2132d05d31c914a87c6611c10748aeb04b58e8f","withdrawPrecision":6,"maxWithdraw":"0","maxDeposit":null,"needTag":false,"chainId":"matic"}
            ]}]}
            """));
        var usdt = (await client.GetAssetNetworksAsync()).ToDictionary(n => n.NetworkId);

        Assert.Equal(250000m, usdt["tron"].WithdrawMax);
        Assert.Null(usdt["ethereum"].WithdrawMax);
        Assert.Null(usdt["polygon"].WithdrawMax);
    }

    [Fact]
    public async Task Lists_every_asset_and_network_with_limits()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v3/currencies", Currencies));
        var networks = await client.GetAssetNetworksAsync();

        var usdt = networks.Where(n => n.Asset == "USDT").ToDictionary(n => n.NetworkId);
        Assert.Equal(["ethereum", "polygon", "ton", "tron", "x-kcc"], usdt.Keys.Order());
        var tron = usdt["tron"];
        // The code the address and withdrawal calls expect back is the chainId, not the display name.
        Assert.Equal("trx", tron.Chain);
        Assert.Equal("TRC20", tron.ChainName);
        Assert.True(tron.DepositEnabled);
        Assert.True(tron.WithdrawEnabled);
        Assert.Equal(1m, tron.MinDeposit);
        Assert.Equal(3, tron.Confirmations);
        Assert.Equal(1.99m, tron.WithdrawFee);
        Assert.Equal(4m, tron.WithdrawMin);
        Assert.Equal(6, tron.WithdrawPrecision);
        Assert.False(tron.MemoRequired);
        Assert.Equal("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", tron.ContractAddress);

        // A fee with a percentage part is planned with its ceiling.
        Assert.Equal(36m, usdt["ethereum"].WithdrawFee);
        Assert.Equal(12, usdt["ethereum"].Confirmations);
        Assert.Null(usdt["polygon"].MinDeposit);
        // "ton" and "ton2" are one network; the code that can also be withdrawn on is the one offered.
        Assert.Equal("ton", usdt["ton"].Chain);
        Assert.True(usdt["ton"].MemoRequired);
        Assert.False(usdt["x-kcc"].DepositEnabled);
        Assert.False(usdt["x-kcc"].WithdrawEnabled);

        // Without a ceiling the fee of a percentage network is unknown, and so is left open.
        var usdc = Assert.Single(networks, n => n.Asset == "USDC");
        Assert.Null(usdc.WithdrawFee);
        Assert.Equal(64, usdc.Confirmations);

        var btc = Assert.Single(networks, n => n.Asset == "BTC");
        Assert.Equal("bitcoin", btc.NetworkId);
        Assert.Equal("btc", btc.Chain);
        Assert.Equal(0.0002m, btc.MinDeposit);

        Assert.True(Assert.Single(networks, n => n.Asset == "XRP").MemoRequired);
        Assert.DoesNotContain(networks, n => n.Asset == "EUR");
        Assert.DoesNotContain(networks, n => n.Asset == "OLD");
        Assert.DoesNotContain(networks, n => n.NetworkId == "lightning");

        // Public data: nothing of the key is sent.
        var req = Assert.Single(http.Requests);
        Assert.False(req.Headers.ContainsKey("KC-API-KEY"));
        Assert.False(req.Headers.ContainsKey("KC-API-SIGN"));
        Assert.False(req.Headers.ContainsKey("X-SITE-TYPE"));
    }

    [Fact]
    public async Task Every_network_of_an_asset_carries_the_name_the_exchange_gives_the_asset()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v3/currencies", Currencies));
        var networks = await client.GetAssetNetworksAsync();

        // "fullName" is the name; "name" is only a second code.
        Assert.All(networks.Where(n => n.Asset == "USDT"), n => Assert.Equal("Tether", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "BTC"), n => Assert.Equal("Bitcoin", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "USDC"), n => Assert.Equal("USD Coin", n.AssetName));
        Assert.All(networks.Where(n => n.Asset == "XRP"), n => Assert.Equal("XRP", n.AssetName));
        Assert.Contains(networks, n => n.Asset == "USDC");
        Assert.DoesNotContain(networks, n => n.AssetName is null);
    }

    [Fact]
    public async Task The_australian_site_is_named_on_public_calls()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v3/currencies", """{"code":"200000","data":[]}"""), "au");
        Assert.Empty(await client.GetAssetNetworksAsync());
        var req = Assert.Single(http.Requests);
        Assert.Equal("api.kucoin.com", req.Uri.Host);
        Assert.Equal("australia", req.Headers["X-SITE-TYPE"]);
    }

    // KuCoin's own sample.
    private const string Addresses = """
        {"code":"200000","data":[{"address":"TSv3L1fS7yA3SxzKD8c1qdX4nLP6rqNxYz","memo":"","chainId":"trx","to":"TRADE","expirationDate":0,"currency":"USDT","contractAddress":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","chainName":"TRC20"},{"address":"0x551e823a3b36865e8c5dc6e6ac6cc0b00d98533e","memo":"","chainId":"kcc","to":"TRADE","expirationDate":0,"currency":"USDT","contractAddress":"0x0039f574ee5cc39bdd162e9a88e3eb1f111baf48","chainName":"KCC"},{"address":"EQCA1BI4QRZ8qYmskSRDzJmkucGodYRTZCf_b9hckjla6dZl","memo":"2085202643","chainId":"ton","to":"TRADE","expirationDate":0,"currency":"USDT","contractAddress":"EQCxE6mUtQJKFnGfaROTKOt1lZbDiiX1kCixRv7Nw2Id_sDs","chainName":"TON"},{"address":"0x0a2586d5a901c8e7e68f6b0dc83bfd8bd8600ff5","memo":"","chainId":"eth","to":"MAIN","expirationDate":0,"currency":"USDT","contractAddress":"0xdac17f958d2ee523a2206206994597c13d831ec7","chainName":"ERC20"}]}
        """;

    [Fact]
    public async Task Fetches_the_address_of_one_asset_on_one_network()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v3/deposit-addresses", Addresses));
        var address = await client.GetDepositAddressAsync("usdt", "ton");
        Assert.Equal("USDT", address.Asset);
        Assert.Equal("ton", address.Chain);
        Assert.Equal("ton", address.NetworkId);
        Assert.Equal("EQCA1BI4QRZ8qYmskSRDzJmkucGodYRTZCf_b9hckjla6dZl", address.Address);
        Assert.Equal("2085202643", address.Memo);

        // An address that exists is read, never created again.
        var req = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("USDT", req.Query("currency"));
        Assert.Equal("ton", req.Query("chain"));
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "GET", req.Uri.PathAndQuery), req.Headers["KC-API-SIGN"]);

        var eth = await client.GetDepositAddressAsync("USDT", "ETH");
        Assert.Equal("0x0a2586d5a901c8e7e68f6b0dc83bfd8bd8600ff5", eth.Address);
        Assert.Null(eth.Memo);
        Assert.Equal("ethereum", eth.NetworkId);
    }

    [Fact]
    public async Task The_funding_account_address_is_preferred()
    {
        var (client, _) = Create(new FakeHttp().On("/api/v3/deposit-addresses",
            """{"code":"200000","data":[{"address":"Ttrade","memo":"","chainId":"trx","to":"TRADE","currency":"USDT"},{"address":"Tmain","memo":"","chainId":"trx","to":"MAIN","currency":"USDT"}]}"""));
        Assert.Equal("Tmain", (await client.GetDepositAddressAsync("USDT", "trx")).Address);
    }

    [Fact]
    public async Task Creates_the_address_when_the_account_has_none()
    {
        const string created = """{"code":"200000","data":{"address":"EQCA1BI4QRZ8qYmskSRDzJmkucGodYRTZCf_b9hckjla6dZl","memo":"2090821203","chainId":"ton","to":"MAIN","expirationDate":0,"currency":"TON","chainName":"TON"}}""";
        var (client, http) = Create(new FakeHttp()
            .On("/api/v3/deposit-addresses", """{"code":"200000","data":[]}""")
            .On("/api/v3/deposit-address/create", created));
        var address = await client.GetDepositAddressAsync("TON", "ton");
        Assert.Equal("EQCA1BI4QRZ8qYmskSRDzJmkucGodYRTZCf_b9hckjla6dZl", address.Address);
        Assert.Equal("2090821203", address.Memo);

        Assert.Equal(2, http.Requests.Count);
        var post = http.Requests[1];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("/api/v3/deposit-address/create", post.Uri.PathAndQuery);
        using var body = JsonDocument.Parse(post.Body);
        Assert.Equal("TON", body.RootElement.GetProperty("currency").GetString());
        Assert.Equal("ton", body.RootElement.GetProperty("chain").GetString());
        // On the funding account, where withdrawals are taken from.
        Assert.Equal("main", body.RootElement.GetProperty("to").GetString());
        // The body is part of the signature, exactly as sent.
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "POST", "/api/v3/deposit-address/create", post.Body), post.Headers["KC-API-SIGN"]);
    }

    [Fact]
    public async Task No_address_after_creating_is_an_error()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/api/v3/deposit-addresses", """{"code":"200000","data":[]}""")
            .On("/api/v3/deposit-address/create", """{"code":"200000","data":{"address":"","memo":"","chainId":"trx"}}"""));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "trx"));
        Assert.Contains("no deposit address", ex.Message);
    }

    [Fact]
    public async Task A_refused_address_creation_is_an_error()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/api/v3/deposit-addresses", """{"code":"200000","data":[]}""")
            .On("/api/v3/deposit-address/create", """{"code":"260200","msg":"deposit.disabled"}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetDepositAddressAsync("USDT", "kcc"));
        Assert.Equal("260200", ex.Code);
    }

    private const string TurkeyCurrency = """
        {"code":"200000","data":{"currency":"USDT","name":"USDT","fullName":"Tether","precision":8,"chains":[
          {"chainName":"ERC20","chainId":"eth","isDepositEnabled":true,"isWithdrawEnabled":true},
          {"chainName":"TRC20","chainId":"trx","isDepositEnabled":true,"isWithdrawEnabled":true}]}}
        """;

    [Fact]
    public async Task KuCoin_TR_reads_addresses_by_network_name()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v3/currencies/USDT", TurkeyCurrency)
            .On("/api/v2/deposit-addresses", """{"code":"200000","data":[{"address":"0xeth","memo":"","chain":"ERC20","contractAddress":"0xdac1"},{"address":"Ttr","memo":"","chain":"TRC20","contractAddress":"TR7N"}]}"""), "tr");
        var address = await client.GetDepositAddressAsync("USDT", "trx");
        Assert.Equal("Ttr", address.Address);
        Assert.Equal("trx", address.Chain);
        Assert.Equal("tron", address.NetworkId);
        Assert.All(http.Requests, r => Assert.Equal("api.kucoin.tr", r.Uri.Host));
        Assert.Equal("USDT", http.Requests[1].Query("currency"));
        // The currency detail is public; the address list is signed.
        Assert.False(http.Requests[0].Headers.ContainsKey("KC-API-KEY"));
        Assert.True(http.Requests[1].Headers.ContainsKey("KC-API-SIGN"));
    }

    [Fact]
    public async Task KuCoin_TR_creates_a_missing_address()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v3/currencies/USDT", TurkeyCurrency)
            .On("/api/v2/deposit-addresses", """{"code":"200000","data":[]}""")
            .On("/api/v1/deposit-addresses", """{"code":"200000","data":{"address":"Tnew","memo":null,"chain":"TRC20"}}"""), "tr");
        var address = await client.GetDepositAddressAsync("USDT", "trx");
        Assert.Equal("Tnew", address.Address);
        var post = http.Requests[2];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("""{"currency":"USDT","chain":"trx"}""", post.Body);
    }

    [Fact]
    public async Task KuCoin_TR_reads_every_asset_in_one_request()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/deposits",
            Page("""{"id":"1","currency":"USDT","chain":"trx","status":"SUCCESS","address":"Ttr","memo":"","isInner":false,"amount":"5","fee":"0","walletTxId":"tx1","createdAt":1797069600000,"updatedAt":1797069600000,"travelRuleOId":""}""")), "tr");
        var deposits = await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now });
        Assert.Equal("1", Assert.Single(deposits).DepositId);
        var req = Assert.Single(http.Requests);
        Assert.DoesNotContain("currency=", req.Uri.Query);
        // Also when the caller names assets: one read still covers them all.
        await client.GetDepositsAsync(new DepositQuery { From = Now.AddHours(-1), To = Now, Assets = ["USDT", "BTC"] });
        Assert.Equal(2, http.Requests.Count);
        Assert.DoesNotContain("currency=", http.Requests[1].Uri.Query);
        Assert.False(client.SupportsWithdrawal);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetBalancesAsync(null));
    }

    [Fact]
    public async Task Reads_the_funding_account_balances()
    {
        var (client, http) = Create(new FakeHttp().On("/api/v1/accounts", """
            {"code":"200000","data":[
              {"id":"548674591753","currency":"USDT","type":"trade","balance":"26.66759503","available":"26.66759503","holds":"0"},
              {"id":"63355cd156298d0001b66e61","currency":"USDT","type":"main","balance":"120.5","available":"120.5","holds":"0"},
              {"id":"63355cd156298d0001b66e62","currency":"ETH","type":"main","balance":"1","available":"0","holds":"1"},
              {"id":"63355cd156298d0001b66e63","currency":"BTC","type":"main","balance":"0.01","available":"0.01","holds":"0"}]}
            """));
        var balances = await client.GetBalancesAsync(["USDT", "ETH"]);
        Assert.Equal(new AssetBalance("USDT", 120.5m), Assert.Single(balances));
        var req = Assert.Single(http.Requests);
        Assert.Equal("main", req.Query("type"));
        Assert.DoesNotContain("currency=", req.Uri.Query);
        Assert.True(client.SupportsWithdrawal);

        await client.GetBalancesAsync(["usdt"]);
        Assert.Equal("USDT", http.Requests[1].Query("currency"));
    }

    private static readonly WithdrawalRequest Sweep = new()
    {
        Asset = "usdt", Chain = "trx", Address = "TXdest", Amount = 150.5m, ClientId = "xp1abc"
    };

    [Fact]
    public async Task Withdraw_carries_the_client_id_as_remark()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v1/withdrawals", Page("""{"id":"other","currency":"USDT","chain":"trx","status":"SUCCESS","address":"TXdest","amount":"1","remark":"xp1zzz","createdAt":1797069600000}"""))
            .On("/api/v3/withdrawals", """{"code":"200000","data":{"withdrawalId":"670deec84d64da0007d7c946"}}"""));
        var result = await client.WithdrawAsync(Sweep);
        Assert.Equal("670deec84d64da0007d7c946", result.WithdrawalId);

        Assert.Equal(2, http.Requests.Count);
        var lookup = http.Requests[0];
        Assert.Equal(HttpMethod.Get, lookup.Method);
        Assert.Equal("USDT", lookup.Query("currency"));
        Assert.Equal((Now - KuCoinClient.MaxWindow).ToUnixTimeMilliseconds().ToString(), lookup.Query("startAt"));

        var post = http.Requests[1];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("/api/v3/withdrawals", post.Uri.PathAndQuery);
        using var body = JsonDocument.Parse(post.Body);
        var root = body.RootElement;
        Assert.Equal("USDT", root.GetProperty("currency").GetString());
        Assert.Equal("TXdest", root.GetProperty("toAddress").GetString());
        // The amount is sent as text, so no digit is lost on the way.
        Assert.Equal("150.5", root.GetProperty("amount").GetString());
        Assert.Equal("ADDRESS", root.GetProperty("withdrawType").GetString());
        Assert.Equal("trx", root.GetProperty("chain").GetString());
        Assert.Equal("xp1abc", root.GetProperty("remark").GetString());
        Assert.False(root.TryGetProperty("memo", out _));
        Assert.False(root.TryGetProperty("feeDeductType", out _));
        Assert.Equal(RequestSigner.KuCoin("secret456", Now.ToUnixTimeMilliseconds(), "POST", "/api/v3/withdrawals", post.Body), post.Headers["KC-API-SIGN"]);
    }

    [Fact]
    public async Task A_withdrawal_that_was_already_sent_is_not_sent_again()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v1/withdrawals", Page("""{"id":"670deec84d64da0007d7c946","currency":"USDT","chain":"trx","status":"PROCESSING","address":"TXdest","amount":"150.5","remark":"xp1abc","createdAt":1797069600000}""")));
        var result = await client.WithdrawAsync(Sweep);
        Assert.Equal("670deec84d64da0007d7c946", result.WithdrawalId);
        Assert.All(http.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task Withdraw_sends_the_memo_when_there_is_one()
    {
        var (client, http) = Create(new FakeHttp()
            .On("/api/v1/withdrawals", Empty)
            .On("/api/v3/withdrawals", """{"code":"200000","data":{"withdrawalId":"w1"}}"""));
        await client.WithdrawAsync(Sweep with { Asset = "XRP", Chain = "xrp", Address = "rDest", Memo = "101764890" });
        using var body = JsonDocument.Parse(http.Requests[1].Body);
        Assert.Equal("101764890", body.RootElement.GetProperty("memo").GetString());
    }

    [Fact]
    public async Task A_refused_withdrawal_is_an_exception()
    {
        var (client, _) = Create(new FakeHttp()
            .On("/api/v1/withdrawals", Empty)
            .On("/api/v3/withdrawals", """{"code":"260325","msg":"Already set withdraw whitelist, this address is not favorite address"}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.WithdrawAsync(Sweep));
        Assert.Equal("260325", ex.Code);
    }

    [Fact]
    public void Descriptor_describes_the_exchange()
    {
        var d = KuCoinExchange.Descriptor;
        Assert.Equal(ExchangeKind.KuCoin, d.Kind);
        Assert.Equal("kucoin", d.Id);
        Assert.True(d.RequiresPassphrase);
        Assert.False(d.NetworkKnownForEveryDeposit);
        Assert.Equal(PushSupport.Hint, d.Push);
        Assert.NotNull(d.CreatePushClient);
        Assert.True(d.MinPollInterval >= TimeSpan.FromSeconds(5));
        Assert.Equal("kucoin", d.Tickers!.Id);
        Assert.Null(d.Webhook);
        Assert.NotEmpty(d.KeyHints);

        Assert.Equal(["global", "au", "tr"], d.Regions.Select(r => r.Id));
        Assert.Equal(new Uri("https://api.kucoin.com"), d.Regions[0].RestBase);
        Assert.Equal(new Uri("https://api.kucoin.com"), d.ResolveRegion("AU").RestBase);
        Assert.Equal(new Uri("https://api.kucoin.tr"), d.ResolveRegion("tr").RestBase);
        Assert.Equal(new Uri("wss://ws-api-spot.kucoin.tr"), d.ResolveRegion("tr").WebSocketBase);
        Assert.All(d.Regions, r =>
        {
            Assert.Equal(Uri.UriSchemeHttps, r.RestBase.Scheme);
            Assert.Equal(Uri.UriSchemeWss, r.WebSocketBase!.Scheme);
        });
        Assert.Throws<ArgumentException>(() => d.ResolveRegion("eu"));

        Assert.Equal("tron", d.Chains.Resolve("USDT", "trx"));
        Assert.Equal("avalanche-c", d.Chains.Resolve("USDT", "avaxc"));
        Assert.Equal("bitcoin", d.Chains.Resolve("BTC", "bech32"));
        // The retired BEP2 chain must not be taken for BNB Smart Chain.
        Assert.Equal("x-bnb", d.Chains.Resolve("BNB", "bnb"));
    }

    [Fact]
    public void Descriptor_builds_a_working_client()
    {
        var d = KuCoinExchange.Descriptor;
        var options = new ExchangeConnectionOptions { Exchange = ExchangeKind.KuCoin, Credentials = new ExchangeCredentials("k", "s", "p") };
        var client = d.CreateClient(new FakeHttp().Client(), options, TimeProvider.System);
        Assert.IsType<KuCoinClient>(client);
        Assert.Equal(ExchangeKind.KuCoin, client.Exchange);
        Assert.True(client.SupportsWithdrawal);
        Assert.False(d.CreateClient(new FakeHttp().Client(), options with { Region = "tr" }, TimeProvider.System).SupportsWithdrawal);
        Assert.IsType<KuCoinPushClient>(d.CreatePushClient!(new PushClientContext(options, new FakeConnector(), new FakeHttp().Client(), TimeProvider.System)));

        // KuCoin keys do not work without their passphrase.
        Assert.Throws<ArgumentException>(() => d.CreateClient(new FakeHttp().Client(),
            options with { Credentials = new ExchangeCredentials("k", "s") }, TimeProvider.System));
        Assert.Throws<ArgumentException>(() => d.CreateClient(new FakeHttp().Client(),
            options with { BaseUri = new Uri("http://example.test") }, TimeProvider.System));
    }
}
