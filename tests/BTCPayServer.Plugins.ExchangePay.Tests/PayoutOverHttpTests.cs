using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Okx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The payout path with the real adapters of the exchanges that pay payouts. Nothing here is a pretend
/// exchange client: the account is connected, switched on and paid from through the adapter the server
/// runs, and only the HTTP transport below it is replaced, by a pretend server that speaks the exchange's
/// documented API, checks the signature of every signed request and keeps a balance and a withdrawal
/// history. So these tests show what goes on the wire and what is made of the answers, site by site.
/// No request leaves the machine.
/// </summary>
public sealed class PayoutOverHttpTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-payout-over-http";
    private const string User = "user-1";
    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string TronAddress = "TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC";
    private const string TonAddress = "UQBvW8Z5huBkMJYdnfAEM5JqTNkuWX3diqYENkWsIL0XggGG";
    private const string ApiKey = "wire-key-0123456789abcdef";
    private const string ApiSecret = "wire-secret-fedcba9876543210";
    private const string Passphrase = "wire-passphrase-1";

    private static string N(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    // ---- The pretend server ----------------------------------------------------------------------

    private sealed record Call(string Method, string Host, string Path, string Query, string Body)
    {
        public JsonElement Json() => JsonDocument.Parse(Body).RootElement.Clone();

        public string? Param(string name) => System.Web.HttpUtility.ParseQueryString(Query)[name];

        public string? Field(string name) =>
            Json().TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText() : null;

        public bool Has(string name) => Json().TryGetProperty(name, out _);
    }

    /// <summary>A withdrawal the pretend exchange took.</summary>
    private sealed class Taken
    {
        public required string Id { get; init; }
        public required string ClientId { get; init; }
        public required string Asset { get; init; }
        public required string Chain { get; init; }
        public required string To { get; init; }
        public string? Memo { get; init; }
        /// <summary>The amount as the request named it.</summary>
        public required decimal Amount { get; init; }
        /// <summary>The amount the exchange's history shows, where that is not the amount the request named.</summary>
        public decimal? ListedAmount { get; set; }
        public required decimal Fee { get; set; }
        /// <summary>The exchange's own status of the withdrawal.</summary>
        public required string Status { get; set; }
        public string? TxId { get; set; }
        /// <summary>False while the exchange's history does not show the withdrawal.</summary>
        public bool Listed { get; set; } = true;
    }

    /// <summary>A deposit of USDT on Tron the pretend exchange credited to the account.</summary>
    private sealed record Arrived(string Id, decimal Amount, DateTimeOffset At);

    private abstract class Wire : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<Call> _calls = [];
        private readonly List<string> _unanswered = [];
        private readonly List<string> _problems = [];
        private readonly List<Taken> _taken = [];
        private readonly List<Arrived> _arrived = [];
        private decimal _balance = 1000m;

        public abstract string Exchange { get; }
        /// <summary>The path a withdrawal is asked for at.</summary>
        public abstract string WithdrawPath { get; }
        /// <summary>The statuses this exchange gives a withdrawal that is on its way, done and failed.</summary>
        public abstract (string Pending, string Done, string Failed) Statuses { get; }

        /// <summary>The flat fee of a USDT withdrawal on Tron, as the exchange lists it.</summary>
        public decimal TronFee { get; set; } = 1m;
        /// <summary>The next withdrawal request is turned down with this answer.</summary>
        public (HttpStatusCode Status, string Body)? RefuseNext { get; set; }
        /// <summary>The next withdrawal request is taken, and the connection ends before the answer.</summary>
        public bool LoseNextAnswer { get; set; }
        /// <summary>The next withdrawal request never arrives: the connection ends before the exchange read it.</summary>
        public bool LoseNextRequest { get; set; }
        /// <summary>The next withdrawal the exchange takes is missing from its history from the beginning.</summary>
        public bool HideNextWithdrawal { get; set; }
        /// <summary>Runs when a withdrawal request arrives, before it is answered.</summary>
        public Func<Call, Task>? OnWithdrawal { get; set; }

        public IReadOnlyList<Call> Calls { get { lock (_gate) return _calls.ToArray(); } }
        /// <summary>Requests the pretend exchange has no answer for. A test ends with none.</summary>
        public IReadOnlyList<string> Unanswered { get { lock (_gate) return _unanswered.ToArray(); } }
        /// <summary>Requests the real exchange would turn down: a wrong signature, a header that is missing.</summary>
        public IReadOnlyList<string> Problems { get { lock (_gate) return _problems.ToArray(); } }
        public IReadOnlyList<Taken> Withdrawals { get { lock (_gate) return _taken.ToArray(); } }
        public decimal Balance { get { lock (_gate) return _balance; } set { lock (_gate) _balance = value; } }

        public IReadOnlyList<Call> WithdrawalRequests => Calls.Where(c => c.Path == WithdrawPath).ToArray();

        public void Change(string clientId, Action<Taken> change)
        {
            lock (_gate)
                change(_taken.Single(t => t.ClientId == clientId));
        }

        /// <summary>A deposit arrives: the exchange lists it as successful, and the balance holds it.</summary>
        public void Credit(string id, decimal amount, DateTimeOffset at)
        {
            lock (_gate)
            {
                _arrived.Add(new Arrived(id, amount, at));
                _balance += amount;
            }
        }

        /// <summary>The deposits the exchange lists, for an answer made while a request is handled.</summary>
        protected IEnumerable<Arrived> Deposits => _arrived;

        /// <summary>The withdrawal is done: the exchange gives it a transaction and the end status.</summary>
        public void Complete(string clientId, string txId) => Change(clientId, t => { t.Status = Statuses.Done; t.TxId = txId; });

        /// <summary>The withdrawal failed at the exchange, which puts what it took back on the balance.</summary>
        public void Fail(string clientId)
        {
            lock (_gate)
            {
                var taken = _taken.Single(t => t.ClientId == clientId);
                taken.Status = Statuses.Failed;
                _balance += Debited(taken);
            }
        }

        protected abstract (HttpStatusCode Status, string Body)? Answer(Call call);
        protected abstract string? SignatureProblem(HttpRequestMessage request, Call call);
        /// <summary>What a withdrawal takes off the balance: the amount, and the fee where it comes on top.</summary>
        protected abstract decimal Debited(Taken taken);

        protected (HttpStatusCode Status, string Body) Take(Taken taken, (HttpStatusCode Status, string Body) accepted)
        {
            taken.Listed = !HideNextWithdrawal;
            HideNextWithdrawal = false;
            _taken.Add(taken);
            _balance -= Debited(taken);
            return accepted;
        }

        protected IEnumerable<Taken> Listed(Func<Taken, bool> which) => _taken.Where(t => t.Listed && which(t));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var uri = request.RequestUri!;
            var call = new Call(request.Method.Method, uri.Host, uri.AbsolutePath, uri.Query.TrimStart('?'), body);
            var withdrawal = call.Path == WithdrawPath;
            if (withdrawal && OnWithdrawal is { } seen)
                await seen(call);
            (HttpStatusCode Status, string Body) answer;
            lock (_gate)
            {
                _calls.Add(call);
                if (uri.Scheme != Uri.UriSchemeHttps)
                    _problems.Add($"{call.Method} {call.Path} was not asked for over https.");
                if (SignatureProblem(request, call) is { } problem)
                    _problems.Add($"{call.Method} {call.Path}: {problem}");
                if (withdrawal && LoseNextRequest)
                {
                    LoseNextRequest = false;
                    throw new HttpRequestException("The connection ended before the request was read.");
                }
                if (withdrawal && RefuseNext is { } refusal)
                {
                    RefuseNext = null;
                    answer = refusal;
                }
                else if (Answer(call) is { } known)
                    answer = known;
                else
                {
                    _unanswered.Add($"{call.Method} {call.Host}{call.Path}?{call.Query} {call.Body}");
                    throw new InvalidOperationException($"The pretend {Exchange} has no answer for {call.Method} {call.Path}.");
                }
                if (withdrawal && LoseNextAnswer)
                {
                    LoseNextAnswer = false;
                    throw new HttpRequestException("The connection ended before the answer came.");
                }
            }
            return new HttpResponseMessage(answer.Status)
            {
                RequestMessage = request,
                Content = new StringContent(answer.Body, Encoding.UTF8, "application/json")
            };
        }

        protected static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    /// <summary>OKX's v5 API as its documentation describes it: answers are {"code","msg","data":[…]}.</summary>
    private sealed class OkxWire : Wire
    {
        public override string Exchange => "okx";
        public override string WithdrawPath => "/api/v5/asset/withdrawal";
        public override (string Pending, string Done, string Failed) Statuses => ("0", "2", "-1");

        /// <summary>The permissions of the key, as OKX lists them.</summary>
        public string Perm { get; set; } = "read_only,withdraw";
        /// <summary>The addresses the key is bound to; empty when it is bound to none.</summary>
        public string Ip { get; set; } = "203.0.113.5";
        public bool TronWithdrawals { get; set; } = true;

        private static (HttpStatusCode, string) Ok(string data) => (HttpStatusCode.OK, "{\"code\":\"0\",\"msg\":\"\",\"data\":" + data + "}");

        public static (HttpStatusCode, string) Refusal(string code, string message) =>
            (HttpStatusCode.OK, $$"""{"code":"{{code}}","msg":"{{message}}","data":[]}""");

        protected override decimal Debited(Taken taken) => taken.Amount + taken.Fee;

        protected override (HttpStatusCode Status, string Body)? Answer(Call call) => (call.Method, call.Path) switch
        {
            ("GET", "/api/v5/account/config") =>
                Ok($$"""[{"uid":"446556018520336384","mainUid":"446556018520336384","perm":"{{Perm}}","ip":"{{Ip}}","type":"0","acctLv":"1","label":"payouts"}]"""),
            ("GET", "/api/v5/asset/currencies") => Ok($$"""
                [
                  {"ccy":"USDT","name":"Tether","chain":"USDT-TRC20","canDep":true,"canWd":{{(TronWithdrawals ? "true" : "false")}},"canInternal":true,
                   "minDep":"0.01","minDepArrivalConfirm":"1","minWdUnlockConfirm":"38","fee":"{{N(TronFee)}}","minFee":"{{N(TronFee)}}","maxFee":"{{N(TronFee)}}",
                   "minWd":"5","maxWd":"8000000","wdTickSz":"2","needTag":false,"mainNet":false,"ctAddr":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t"},
                  {"ccy":"USDT","name":"Tether","chain":"USDT-ERC20","canDep":true,"canWd":true,"canInternal":true,
                   "minDep":"0.01","minDepArrivalConfirm":"64","minWdUnlockConfirm":"96","fee":"3","minFee":"3","maxFee":"3",
                   "minWd":"10","maxWd":"8000000","wdTickSz":"2","needTag":false,"mainNet":true,"ctAddr":"0xdac17f958d2ee523a2206206994597c13d831ec7"},
                  {"ccy":"USDT","name":"Tether","chain":"USDT-TON","canDep":true,"canWd":true,"canInternal":true,
                   "minDep":"0.01","minDepArrivalConfirm":"1","minWdUnlockConfirm":"1","fee":"0.5","minFee":"0.5","maxFee":"0.5",
                   "minWd":"1","maxWd":"8000000","wdTickSz":"2","needTag":true,"mainNet":false,"ctAddr":""}
                ]
                """),
            ("GET", "/api/v5/asset/balances") => Ok($$"""[{"ccy":"USDT","bal":"{{N(Balance)}}","availBal":"{{N(Balance)}}","frozenBal":"0"}]"""),
            ("POST", "/api/v5/asset/withdrawal") => Withdraw(call),
            ("GET", "/api/v5/asset/withdrawal-history") => History(call),
            ("GET", "/api/v5/asset/deposit-history") => Deposited(call),
            // The deposits OKX holds until travel-rule information is sent: none.
            ("GET", "/api/v5/asset/travel-rule/get-locked") => Ok("[]"),
            _ => null
        };

        private (HttpStatusCode, string) Deposited(Call call)
        {
            // "after" asks for records older than a time and "before" for newer ones, both exclusive.
            var after = long.Parse(call.Param("after") ?? "9999999999999", CultureInfo.InvariantCulture);
            var before = long.Parse(call.Param("before") ?? "0", CultureInfo.InvariantCulture);
            var rows = Deposits.Where(d => d.At.ToUnixTimeMilliseconds() < after && d.At.ToUnixTimeMilliseconds() > before).Select(d => $$"""
                {"actualDepBlkConfirm":"20","amt":"{{N(d.Amount)}}","areaCodeFrom":"","ccy":"USDT","chain":"USDT-TRC20","depId":"{{d.Id}}","from":"","fromWdId":"",
                 "state":"2","to":"{{TronAddress}}","ts":"{{d.At.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}}","txId":"tx-{{d.Id}}"}
                """);
            return Ok("[" + string.Join(",", rows) + "]");
        }

        private (HttpStatusCode, string) Withdraw(Call call)
        {
            var chain = call.Field("chain")!;
            var taken = new Taken
            {
                Id = (67485 + Withdrawals.Count).ToString(CultureInfo.InvariantCulture),
                ClientId = call.Field("clientId")!,
                Asset = call.Field("ccy")!,
                Chain = chain,
                To = call.Field("toAddr")!,
                Amount = decimal.Parse(call.Field("amt")!, CultureInfo.InvariantCulture),
                Fee = chain == "USDT-TRC20" ? TronFee : chain == "USDT-TON" ? 0.5m : 3m,
                Status = Statuses.Pending
            };
            return Take(taken, Ok($$"""[{"amt":"{{N(taken.Amount)}}","wdId":"{{taken.Id}}","ccy":"{{taken.Asset}}","clientId":"{{taken.ClientId}}","chain":"{{chain}}"}]"""));
        }

        private (HttpStatusCode, string) History(Call call)
        {
            var wdId = call.Param("wdId");
            var clientId = call.Param("clientId");
            var rows = Listed(t => wdId is not null ? t.Id == wdId : t.ClientId == clientId).Select(t => $$"""
                {"wdId":"{{t.Id}}","clientId":"{{t.ClientId}}","ccy":"{{t.Asset}}","chain":"{{t.Chain}}","amt":"{{N(t.ListedAmount ?? t.Amount)}}","fee":"{{N(t.Fee)}}",
                 "feeCcy":"{{t.Asset}}","state":"{{t.Status}}","txId":"{{t.TxId}}","to":"{{t.To}}","from":"","ts":"1772366400000"}
                """);
            return Ok("[" + string.Join(",", rows) + "]");
        }

        // OKX: Base64(HMAC-SHA256(secret, timestamp + METHOD + path-with-query + body)).
        protected override string? SignatureProblem(HttpRequestMessage request, Call call)
        {
            if (Header(request, "OK-ACCESS-KEY") != ApiKey)
                return "the key header is not the key of the account.";
            if (Header(request, "OK-ACCESS-PASSPHRASE") != Passphrase)
                return "the passphrase header is not the passphrase of the key.";
            if (Header(request, "OK-ACCESS-TIMESTAMP") is not { Length: > 0 } timestamp)
                return "the timestamp header is missing.";
            var text = timestamp + call.Method + request.RequestUri!.PathAndQuery + call.Body;
            var expected = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiSecret), Encoding.UTF8.GetBytes(text)));
            return Header(request, "OK-ACCESS-SIGN") == expected ? null : "the signature does not fit the request.";
        }
    }

    /// <summary>WhiteBIT's v4 API as its documentation describes it: signed calls are POSTs with a JSON body.</summary>
    private sealed class WhiteBitWire : Wire
    {
        public override string Exchange => "whitebit";
        public override string WithdrawPath => "/api/v4/main-account/withdraw";
        public override (string Pending, string Done, string Failed) Statuses => ("1", "3", "4");

        public static (HttpStatusCode, string) Refusal(string field, string message) =>
            (HttpStatusCode.BadRequest, $$$"""{"code":0,"message":"Validation failed","errors":{"{{{field}}}":["{{{message}}}"]}}""");

        // The fee is part of the amount.
        protected override decimal Debited(Taken taken) => taken.Amount;

        protected override (HttpStatusCode Status, string Body)? Answer(Call call) => (call.Method, call.Path) switch
        {
            ("GET", "/api/v4/public/assets") => (HttpStatusCode.OK, """
                {
                  "USDT": {
                    "name": "Tether US", "unified_cryptoasset_id": 825, "can_withdraw": true, "can_deposit": true,
                    "min_withdraw": "5", "max_withdraw": "0", "maker_fee": "0.1", "taker_fee": "0.1", "min_deposit": "1", "max_deposit": "0",
                    "currency_precision": 2, "is_memo": false,
                    "networks": { "deposits": ["TRC20", "ERC20", "TON"], "withdraws": ["TRC20", "ERC20", "TON"], "default": "TRC20" },
                    "limits": {
                      "deposit": { "TRC20": { "min": "1" }, "ERC20": { "min": "1" }, "TON": { "min": "1" } },
                      "withdraw": { "TRC20": { "min": "5" }, "ERC20": { "min": "10" }, "TON": { "min": "1" } }
                    },
                    "confirmations": { "TRC20": 20, "ERC20": 32, "TON": 1 }
                  }
                }
                """),
            ("GET", "/api/v4/public/fee") => (HttpStatusCode.OK, $$"""
                {
                  "USDT (TRC20)": { "ticker": "USDT", "name": "Tether US", "can_deposit": true, "can_withdraw": true, "is_depositable": true,
                    "is_withdrawal": true, "is_api_withdrawal": true, "is_api_depositable": true,
                    "deposit": { "fixed": null, "flex": null, "min_amount": "1", "max_amount": "0" },
                    "withdraw": { "fixed": "{{N(TronFee)}}", "flex": null, "min_amount": "5", "max_amount": "0" } },
                  "USDT (ERC20)": { "ticker": "USDT", "name": "Tether US", "can_deposit": true, "can_withdraw": true, "is_depositable": true,
                    "is_withdrawal": true, "is_api_withdrawal": true, "is_api_depositable": true,
                    "deposit": { "fixed": null, "flex": null, "min_amount": "1", "max_amount": "0" },
                    "withdraw": { "fixed": "3", "flex": null, "min_amount": "10", "max_amount": "0" } },
                  "USDT (TON)": { "ticker": "USDT", "name": "Tether US", "can_deposit": true, "can_withdraw": true, "is_depositable": true,
                    "is_withdrawal": true, "is_api_withdrawal": true, "is_api_depositable": true,
                    "deposit": { "fixed": null, "flex": null, "min_amount": "1", "max_amount": "0" },
                    "withdraw": { "fixed": "0.5", "flex": null, "min_amount": "1", "max_amount": "0" } }
                }
                """),
            ("POST", "/api/v4/main-account/balance") =>
                (HttpStatusCode.OK, $$$"""{"USDT":{"main_balance":"{{{N(Balance)}}}","pending_deposit_amount":"0"},"BTC":{"main_balance":"0","pending_deposit_amount":"0"}}"""),
            ("POST", "/api/v4/main-account/history") => History(call),
            ("POST", "/api/v4/main-account/withdraw") => Withdraw(call),
            _ => null
        };

        private (HttpStatusCode, string) Withdraw(Call call)
        {
            var network = call.Field("network")!;
            var taken = new Taken
            {
                // WhiteBIT gives a withdrawal no id of its own: it is known by the uniqueId of its request.
                Id = call.Field("uniqueId")!,
                ClientId = call.Field("uniqueId")!,
                Asset = call.Field("ticker")!,
                Chain = network,
                To = call.Field("address")!,
                Memo = call.Field("memo"),
                Amount = decimal.Parse(call.Field("amount")!, CultureInfo.InvariantCulture),
                Fee = network == "TRC20" ? TronFee : network == "TON" ? 0.5m : 3m,
                Status = Statuses.Pending
            };
            // "Validation succeeded and withdraw creation process is started": 201 with an empty list.
            return Take(taken, (HttpStatusCode.Created, "[]"));
        }

        private (HttpStatusCode, string) History(Call call)
        {
            // Method 1 asks for deposits: the read that proves the key, and the read of what was credited.
            if (call.Field("transactionMethod") != "2")
            {
                var deposits = Deposits.Select(d => $$"""
                    {"address":"{{TronAddress}}","uniqueId":null,"createdAt":{{d.At.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}},"currency":"Tether US",
                     "ticker":"USDT","method":1,"amount":"{{N(d.Amount)}}","description":"","memo":"","fee":"0","status":3,"network":"TRC20",
                     "transactionHash":"tx-{{d.Id}}","transaction_id":"{{d.Id}}","details":null,"centralized":false}
                    """).ToArray();
                return (HttpStatusCode.OK, "{\"limit\":" + (call.Field("limit") ?? "1") + ",\"offset\":0,\"records\":[" + string.Join(",", deposits) + "],\"total\":" +
                                           deposits.Length.ToString(CultureInfo.InvariantCulture) + "}");
            }
            var uniqueId = call.Field("unique_id");
            var rows = Listed(t => t.ClientId == uniqueId).Select(t => $$"""
                {"address":"{{t.To}}","uniqueId":"{{t.ClientId}}","unique_id":"{{t.ClientId}}","createdAt":1772366400,"currency":"Tether US","ticker":"{{t.Asset}}",
                 "method":2,"amount":"{{N(t.ListedAmount ?? t.Amount)}}","description":"","memo":"{{t.Memo}}","fee":"{{N(t.Fee)}}","status":{{t.Status}},"network":"{{t.Chain}}",
                 "transactionHash":"{{t.TxId}}","transaction_id":"tx-{{t.ClientId}}","details":null}
                """).ToArray();
            return (HttpStatusCode.OK, "{\"limit\":100,\"offset\":0,\"records\":[" + string.Join(",", rows) + "],\"total\":" + rows.Length.ToString(CultureInfo.InvariantCulture) + "}");
        }

        // WhiteBIT: the payload is the body in Base64, the signature its HMAC-SHA512 in hex; the body names
        // the path it is sent to and carries a nonce.
        protected override string? SignatureProblem(HttpRequestMessage request, Call call)
        {
            if (call.Method == "GET")
                return call.Path.StartsWith("/api/v4/public/", StringComparison.Ordinal) ? null : "a private call was asked for without a body.";
            if (Header(request, "X-TXC-APIKEY") != ApiKey)
                return "the key header is not the key of the account.";
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(call.Body));
            if (Header(request, "X-TXC-PAYLOAD") != payload)
                return "the payload header is not the body.";
            var expected = Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(ApiSecret), Encoding.UTF8.GetBytes(payload)));
            if (!string.Equals(Header(request, "X-TXC-SIGNATURE"), expected, StringComparison.OrdinalIgnoreCase))
                return "the signature does not fit the request.";
            if (call.Field("request") != call.Path)
                return "the body names another path than the one it was sent to.";
            return call.Has("nonce") ? null : "the body carries no nonce.";
        }
    }

    private sealed class WireClients(Wire wire, TimeProvider time) : IExchangeClientFactory
    {
        public IExchangeClient Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options) =>
            descriptor.CreateClient(new HttpClient(wire, disposeHandler: false), options, time);
    }

    // ---- Setup -----------------------------------------------------------------------------------

    private sealed record Setup(TestHost Host, Wire Wire, AccountView Account)
    {
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
        public PayoutWithdrawals Payouts => Host.Get<PayoutWithdrawals>();
        public FakePayoutGateway Gateway => Host.Payouts;
        public PayoutOffers Offers => Host.Get<PayoutOffers>();
        public string ExchangeName => ExchangeRegistry.Find(Wire.Exchange)!.DisplayName;
    }

    private static Wire WireOf(string exchange) => exchange == "okx" ? new OkxWire() : new WhiteBitWire();

    private static AccountUpdate SwitchOn => new() { MayWithdraw = true, PayPayouts = true };

    /// <summary>
    /// A store with one account, connected through the real adapter, and switched on for payouts the way
    /// the account page does it: the key is read from the exchange again and must pass for withdrawing.
    /// </summary>
    private async Task<Setup> SetupAsync(Wire wire, string? region = null, bool pays = true)
    {
        var host = await TestHost.CreateAsync(database, configure: services =>
            services.AddSingleton<IExchangeClientFactory>(provider => new WireClients(wire, provider.GetRequiredService<TimeProvider>())));
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var added = await host.Accounts.AddAsync(Store, new AccountInput
        {
            Exchange = wire.Exchange,
            Region = region,
            ApiKey = ApiKey,
            ApiSecret = ApiSecret,
            Passphrase = wire.Exchange == "okx" ? Passphrase : null
        });
        Assert.True(added.Ok, string.Join(" ", added.Errors));
        var account = added.Account!;
        if (pays)
        {
            var switched = await host.Accounts.UpdateAsync(Store, account.Id, SwitchOn);
            Assert.True(switched.Ok, string.Join(" ", switched.Errors));
            account = switched.Account!;
        }
        var setup = new Setup(host, wire, account);
        await setup.Offers.RefreshAsync();
        return setup;
    }

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private async Task PassAsync(Setup setup)
    {
        await SyncAsync(setup.Host);
        await setup.Worker.PassAsync();
    }

    /// <summary>Makes everything about the payout withdrawals older, so that what is due later is due now.</summary>
    private async Task AgeAsync(TimeSpan by)
    {
        var seconds = (int)by.TotalSeconds;
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"CreatedAt\" = \"CreatedAt\" - interval '{seconds} seconds', " +
            $"\"RequestedAt\" = \"RequestedAt\" - interval '{seconds} seconds', \"LookupUntil\" = \"LookupUntil\" - interval '{seconds} seconds', " +
            $"\"BalanceBeforeAt\" = \"BalanceBeforeAt\" - interval '{seconds} seconds', " +
            $"\"AbsentSeenAt\" = \"AbsentSeenAt\" - interval '{seconds} seconds', \"LastLookupAt\" = \"LastLookupAt\" - interval '{seconds} seconds', " +
            $"\"NextLookupAt\" = \"NextLookupAt\" - interval '{seconds} seconds', \"AnsweredAt\" = \"AnsweredAt\" - interval '{seconds} seconds'; " +
            $"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"WithdrawalLookupNotBefore\" = \"WithdrawalLookupNotBefore\" - interval '{seconds} seconds'; " +
            $"UPDATE \"{S}\".\"Deposits\" SET \"CreditedSeenAt\" = \"CreditedSeenAt\" - interval '{seconds} seconds'");
    }

    private async Task<string> AddPoolAsync(Setup setup, decimal available)
    {
        var id = "pool-" + Guid.NewGuid().ToString("N")[..8];
        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"SettlementPools\" (\"Id\", \"StoreId\", \"AccountKey\", \"Asset\", \"Available\", \"Reserved\", \"Shortfall\", \"FailedRuns\", \"UpdatedAt\") " +
            $"VALUES ('{id}', '{Store}', '{setup.Account.AccountKey}', 'USDT', {N(available)}, 0, 0, 0, now()); " +
            $"INSERT INTO \"{S}\".\"SettlementEntries\" (\"PoolId\", \"Kind\", \"Amount\", \"CreatedAt\", \"Note\") " +
            $"VALUES ('{id}', 'DepositCredit', {N(available)}, now(), 'test')");
        return id;
    }

    private async Task<(decimal Available, decimal Reserved)> PoolAsync(string poolId)
    {
        await using var db = database.CreateContext();
        var pool = await db.SettlementPools.AsNoTracking().SingleAsync(p => p.Id == poolId);
        return (pool.Available, pool.Reserved);
    }

    private async Task<PayoutWithdrawalData> RowAsync(string rowId)
    {
        await using var db = database.CreateContext();
        return await db.PayoutWithdrawals.AsNoTracking().SingleAsync(w => w.Id == rowId);
    }

    private async Task<List<PayoutWithdrawalData>> RowsAsync()
    {
        await using var db = database.CreateContext();
        return await db.PayoutWithdrawals.AsNoTracking().OrderBy(w => w.CreatedAt).ToListAsync();
    }

    private async Task<AccountData> StoredAsync(Setup setup)
    {
        await using var db = database.CreateContext();
        return await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == setup.Account.Id);
    }

    /// <summary>A payout that awaits payment, and a press on Send for it with the figures the page showed.</summary>
    private static async Task<PayoutStartResult> StartAsync(Setup setup, string payoutId, decimal amount, string? destination = null, decimal fee = 1m)
    {
        destination ??= "tron:" + TronAddress;
        setup.Gateway.Put(Store, payoutId, "USDT", amount, destination);
        return await setup.Payouts.StartAsync(new PayoutSendRequest
        {
            StoreId = Store, PayoutId = payoutId, UserId = User, AccountId = setup.Account.Id,
            Amount = amount, Destination = destination, Fee = fee, Total = amount + fee
        });
    }

    private static async Task BooksAreRightAsync(Setup setup)
    {
        var checks = setup.Host.Get<SettlementChecks>();
        Assert.Empty(await checks.CheckBooksAsync());
        Assert.Equal(0, await checks.FreeStaleHoldsAsync());
    }

    /// <summary>Every request was one the exchange knows and would take: known path, right signature, https.</summary>
    private static void TheExchangeWasAskedProperly(Setup setup, string host)
    {
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        Assert.NotEmpty(setup.Wire.Calls);
        Assert.All(setup.Wire.Calls, call => Assert.Equal(host, call.Host));
    }

    public static TheoryData<string, string?, string> PayingSites() => new()
    {
        { "okx", null, "openapi.okx.com" },
        { "okx", "us", "us.okx.com" },
        { "okx", "tr", "tr.okx.com" },
        { "whitebit", null, "whitebit.com" },
        { "whitebit", "ge", "whitebit.ge" }
    };

    public static TheoryData<string, string, string> SitesWithoutApiWithdrawal() => new()
    {
        { "okx", "eea", "eea.okx.com" },
        { "whitebit", "eu", "whitebit.eu" },
        { "whitebit", "tr", "whitebit.tr" }
    };

    public static TheoryData<string> PayingExchanges() => new("okx", "whitebit");

    // ---- The whole way ---------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(PayingSites))]
    public async Task A_payout_is_paid_the_whole_way_through_the_real_adapter_of_each_site(string exchange, string? region, string host)
    {
        var setup = await SetupAsync(WireOf(exchange), region);
        var poolId = await AddPoolAsync(setup, 100m);
        var onTop = exchange == "okx";
        Assert.True(setup.Offers.IsOffered(Store, "USDT"));
        var stored = await StoredAsync(setup);
        Assert.True(stored.MayWithdraw && stored.PayPayouts);

        // The amount the way a database column hands it over, with zeros it does not need.
        var started = await StartAsync(setup, "p1", 25.000000m);

        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        Assert.Equal((onTop ? PayoutFeeMode.OnTop : PayoutFeeMode.FromAmount, onTop ? 25m : 26m, 26m, 1m),
            (started.Plan!.FeeMode, started.Plan.RequestAmount, started.Plan.PoolAmount, started.Plan.Fee));
        // The page asked for nothing that moves money.
        Assert.Empty(setup.Wire.WithdrawalRequests);

        // The row is written, with its client id, before the request leaves.
        PayoutWithdrawalState? stateAtRequest = null;
        setup.Wire.OnWithdrawal = async _ => stateAtRequest = (await RowAsync(started.RowId!)).State;
        await PassAsync(setup);

        Assert.Equal(PayoutWithdrawalState.Sending, stateAtRequest);
        var row = await RowAsync(started.RowId!);
        var request = Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Equal(("POST", host), (request.Method, request.Host));
        if (onTop)
        {
            // OKX: the amount without the fee and without a zero too many, on-chain, the chain as OKX names it, the client id.
            Assert.Equal(("USDT", "25", "4", TronAddress, "USDT-TRC20", row.ClientId),
                (request.Field("ccy"), request.Field("amt"), request.Field("dest"), request.Field("toAddr"), request.Field("chain"), request.Field("clientId")));
        }
        else
        {
            // WhiteBIT: the amount with the fee in it, the network as WhiteBIT names it, the client id as uniqueId.
            Assert.Equal(("USDT", "26", TronAddress, "TRC20", row.ClientId),
                (request.Field("ticker"), request.Field("amount"), request.Field("address"), request.Field("network"), request.Field("uniqueId")));
            Assert.False(request.Has("memo"));
        }
        var taken = Assert.Single(setup.Wire.Withdrawals);
        Assert.Equal((PayoutWithdrawalState.Accepted, taken.Id), (row.State, row.ExternalId));
        // Either way the account is 26 lighter, which is what the books hold for it.
        Assert.Equal(974m, setup.Wire.Balance);
        Assert.Equal((74m, 26m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        setup.Wire.Complete(row.ClientId, "0xfeed" + exchange);
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, "0xfeed" + exchange, (decimal?)1m), (row.State, row.TxId, row.Fee));
        // The amount of the exchange's history is the one the request named, which fits.
        Assert.Equal(onTop ? 25m : 26m, row.ReportedAmount);
        Assert.Null(PayoutWithdrawals.Difference(row, setup.ExchangeName));
        Assert.Equal((74m, 0m), await PoolAsync(poolId));
        var payout = setup.Gateway["p1"];
        Assert.Equal((PayoutState.Completed, row.Id), (payout.State, PayoutProof.RowIdOf(payout.Proof)));

        // Nothing later asks for it again.
        await AgeAsync(TimeSpan.FromHours(2));
        await PassAsync(setup);
        Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Single(await RowsAsync());
        TheExchangeWasAskedProperly(setup, host);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    // OKX lists the amount without the fee; the same withdrawal listed with its fee fits as well.
    [InlineData("okx", null, "1", "25", null, "74")]
    [InlineData("okx", "26", "1", "26", null, "74")]
    [InlineData("okx", null, "0.4", "25", null, "74.6")]
    [InlineData("okx", "27.5", "2.5", "27.5", "fee", "72.5")]
    [InlineData("okx", null, "2.5", "25", "fee", "72.5")]
    [InlineData("okx", "20", "1", "20", "amount", "74")]
    [InlineData("okx", "26", "2.5", "26", "amount and fee", "72.5")]
    // WhiteBIT's own pages do not say whether its history holds the fee in the amount: either reading fits.
    [InlineData("whitebit", null, "1", "26", null, "74")]
    [InlineData("whitebit", "25", "1", "25", null, "74")]
    [InlineData("whitebit", "24.5", "1.5", "24.5", "fee", "74")]
    [InlineData("whitebit", "25", "1.5", "25", "amount and fee", "74")]
    [InlineData("whitebit", "20", "1", "20", "amount", "74")]
    public async Task What_the_history_of_the_exchange_lists_for_a_completed_withdrawal_is_held_against_what_was_confirmed(string exchange, string? lists,
        string fee, string kept, string? differs, string poolLeft)
    {
        static decimal Parsed(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);

        setup.Wire.Change(row.ClientId, t => { t.ListedAmount = lists is null ? null : Parsed(lists); t.Fee = Parsed(fee); });
        setup.Wire.Complete(row.ClientId, "0xfeed");
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, (decimal?)Parsed(fee), (decimal?)Parsed(kept)), (row.State, row.Fee, row.ReportedAmount));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        var said = PayoutWithdrawals.Difference(row, setup.ExchangeName);
        var amount = $"The exchange lists this withdrawal with an amount of {kept} USDT.";
        var feeSaid = $"The exchange took a fee of {fee} USDT {(exchange == "okx" ? "on top of" : "out of")} the amount, not the 1 USDT that were confirmed.";
        switch (differs)
        {
            case null:
                Assert.Null(said);
                break;
            case "fee":
                Assert.StartsWith(feeSaid, said);
                break;
            case "amount":
                Assert.StartsWith(amount, said);
                Assert.DoesNotContain("took a fee", said);
                break;
            default:
                Assert.StartsWith(amount, said);
                Assert.Contains(feeSaid, said);
                break;
        }
        Assert.Equal(differs is not null, PayoutWithdrawals.NeedsPerson(row, row.UpdatedAt));
        // The pool paid what left the account: a higher fee on top too, as far as it had it.
        Assert.Equal((Parsed(poolLeft), 0m), await PoolAsync(poolId));
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task The_memo_of_a_payout_goes_on_the_wire_the_way_the_exchange_takes_it(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));

        var started = await StartAsync(setup, "p1", 12.5m, $"ton:{TonAddress}?memo=778899", fee: 0.5m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        await PassAsync(setup);

        var request = Assert.Single(setup.Wire.WithdrawalRequests);
        if (exchange == "okx")
        {
            // OKX has no field for the memo: it is the part of toAddr after the colon.
            Assert.Equal(("12.5", $"{TonAddress}:778899", "USDT-TON"), (request.Field("amt"), request.Field("toAddr"), request.Field("chain")));
            Assert.False(request.Has("memo"));
        }
        else
            Assert.Equal(("13", TonAddress, "778899", "TON"), (request.Field("amount"), request.Field("address"), request.Field("memo"), request.Field("network")));
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(started.RowId!)).State);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
    }

    [Fact]
    public async Task A_memo_OKX_could_divide_elsewhere_never_reaches_OKX_and_reaches_WhiteBIT_as_it_is()
    {
        var destination = $"ton:{TonAddress}?memo=77:88";

        var okx = await SetupAsync(new OkxWire());
        var refused = await StartAsync(okx, "p1", 12.5m, destination, fee: 0.5m);
        Assert.Equal((PayoutStartOutcome.Refused, OkxClient.DividedDestinationText), (refused.Outcome, refused.Refusal));
        await PassAsync(okx);
        Assert.Empty(await RowsAsync());
        Assert.Empty(okx.Wire.WithdrawalRequests);
        Assert.Empty(okx.Wire.Unanswered);

        var whiteBit = await SetupAsync(new WhiteBitWire());
        var started = await StartAsync(whiteBit, "p1", 12.5m, destination, fee: 0.5m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        await PassAsync(whiteBit);
        var request = Assert.Single(whiteBit.Wire.WithdrawalRequests);
        Assert.Equal((TonAddress, "77:88"), (request.Field("address"), request.Field("memo")));
        Assert.Empty(whiteBit.Wire.Unanswered);
    }

    // ---- What the exchange answers ---------------------------------------------------------------

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_refusal_comes_back_in_the_words_of_the_exchange_and_gives_everything_back(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var words = exchange == "okx" ? "Withdrawal address is not whitelisted for verification exemption" : "The address is not valid for this network.";
        setup.Wire.RefuseNext = exchange == "okx" ? OkxWire.Refusal("58207", words) : WhiteBitWire.Refusal("address", words);
        var started = await StartAsync(setup, "p1", 25m);

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Refused, row.State);
        Assert.Contains(words, row.Error);
        Assert.NotNull(row.FinishedAt);
        Assert.Equal((100m, 0m), await PoolAsync(poolId));
        Assert.Equal(1000m, setup.Wire.Balance);
        Assert.Empty(setup.Wire.Withdrawals);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(setup.Gateway["p1"].Proof);

        // The refused request is not sent again by anything but a new press on Send.
        await AgeAsync(TimeSpan.FromHours(1));
        await PassAsync(setup);
        Assert.Single(setup.Wire.WithdrawalRequests);
        var again = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, again.Outcome);
        await PassAsync(setup);
        var requests = setup.Wire.WithdrawalRequests;
        Assert.Equal(2, requests.Count);
        var idField = exchange == "okx" ? "clientId" : "uniqueId";
        Assert.NotEqual(requests[0].Field(idField), requests[1].Field(idField));
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(again.RowId!)).State);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_request_the_exchange_took_whose_answer_was_lost_is_found_by_its_client_id_and_never_sent_again(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Wire.LoseNextAnswer = true;

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal((PayoutWithdrawalState.Unknown, (string?)null), (row.State, row.ExternalId));
        Assert.Single(setup.Wire.Withdrawals);
        Assert.Equal((74m, 26m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, setup.Wire.Withdrawals[0].Id), (row.State, row.ExternalId));
        // Found by the id the request carried: that is all the plugin knew of it.
        var lookup = setup.Wire.Calls.Last(c => c.Path.EndsWith(exchange == "okx" ? "/withdrawal-history" : "/history", StringComparison.Ordinal) &&
                                                (c.Param("clientId") ?? c.Field("unique_id")) is not null);
        Assert.Equal(row.ClientId, exchange == "okx" ? lookup.Param("clientId") : lookup.Field("unique_id"));

        setup.Wire.Complete(row.ClientId, "0xfound");
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        Assert.Equal((PayoutWithdrawalState.Completed, "0xfound"), ((await RowAsync(row.Id)).State, (await RowAsync(row.Id)).TxId));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal((74m, 0m), await PoolAsync(poolId));
        Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_request_that_never_reached_the_exchange_is_looked_up_never_sent_again_and_waits_for_a_person(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Wire.LoseNextRequest = true;

        await PassAsync(setup);
        for (var i = 0; i < 6; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.Null(row.FinishedAt);
        Assert.Equal(MoneyRequests.UnknownNeedsPersonText, PayoutWithdrawals.NeedsDecision(row, setup.Host.Now));
        // The exchange was asked, more than once, and answered that it has no such withdrawal. Its list of
        // deposits was read once for the balance, and nothing was credited since the request.
        Assert.True(row.LookupCount > 1);
        Assert.EndsWith(PayoutWithdrawals.BalanceNotLowerText, row.Error);
        Assert.Empty(setup.Wire.Withdrawals);
        Assert.Equal(1000m, setup.Wire.Balance);
        // What the payout would take stays held until a person says what happened.
        Assert.Equal((74m, 26m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Single(setup.Wire.WithdrawalRequests);

        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);
        Assert.Equal((100m, 0m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_deposit_credited_since_the_request_does_not_let_the_balance_say_that_the_withdrawal_never_left(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        // The exchange takes the request, the answer is lost, and its history does not show the withdrawal.
        setup.Wire.LoseNextAnswer = true;
        setup.Wire.HideNextWithdrawal = true;
        await PassAsync(setup);
        Assert.True(setup.Wire.Balance < 1000m);
        // Then a customer's payment arrives: the balance is higher than before the request, though money left.
        setup.Wire.Credit("dep-1", 30m, setup.Host.Now.AddSeconds(-1));
        var balance = setup.Wire.Balance;
        Assert.True(balance > 1000m);

        for (var i = 0; i < 6; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }

        // Two lookups did not find it, and the balance is not lower. What was credited since is counted
        // from the exchange's own list of deposits, and it shows that something left the account.
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.EndsWith(PayoutWithdrawals.BalanceHiddenText, row.Error);
        Assert.Equal(MoneyRequests.UnknownNeedsPersonText, PayoutWithdrawals.NeedsDecision(row, setup.Host.Now));

        // So nobody may say "it did not happen" without having looked at the exchange's history.
        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);
        Assert.False(refused.Written);
        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((1000m, balance, 30m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);
        Assert.Equal((74m, 26m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_withdrawal_the_exchange_took_and_does_not_list_yet_stays_open_and_is_never_sent_again(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        setup.Wire.Change(row.ClientId, t => t.Listed = false);

        for (var i = 0; i < 4; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }

        row = await RowAsync(row.Id);
        // The exchange named the withdrawal itself, so a history without it is no proof that there is none.
        Assert.Contains(row.State, new[] { PayoutWithdrawalState.Accepted, PayoutWithdrawalState.Unknown });
        Assert.Equal(ExchangeLookup.NotListed, row.RawStatus);
        Assert.Null(row.FinishedAt);
        Assert.Equal((74m, 26m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Single(setup.Wire.WithdrawalRequests);

        setup.Wire.Change(row.ClientId, t => t.Listed = true);
        setup.Wire.Complete(row.ClientId, "0xlate");
        // A withdrawal on its way is looked at every ten minutes by now.
        await AgeAsync(TimeSpan.FromMinutes(11));
        await PassAsync(setup);

        Assert.Equal((PayoutWithdrawalState.Completed, "0xlate"), ((await RowAsync(row.Id)).State, (await RowAsync(row.Id)).TxId));
        Assert.Equal((74m, 0m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_withdrawal_the_exchange_reports_as_failed_gives_everything_back(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(974m, setup.Wire.Balance);

        setup.Wire.Fail(row.ClientId);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Failed, setup.Wire.Statuses.Failed), (row.State, row.RawStatus));
        Assert.NotNull(row.FinishedAt);
        Assert.Equal((100m, 0m), await PoolAsync(poolId));
        Assert.Equal(1000m, setup.Wire.Balance);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(setup.Gateway["p1"].Proof);
        Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_fee_the_exchange_raised_after_the_press_is_read_from_the_exchange_and_takes_the_withdrawal_back(string exchange)
    {
        var setup = await SetupAsync(WireOf(exchange));
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        setup.Wire.TronFee = 2.5m;

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.Contains("2.5", row.Error);
        Assert.Empty(setup.Wire.WithdrawalRequests);
        Assert.Equal((100m, 0m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);

        // The page shows the new fee, and a press that saw it goes through with it.
        var again = await StartAsync(setup, "p1", 25m, fee: 2.5m);
        Assert.Equal(PayoutStartOutcome.Started, again.Outcome);
        await PassAsync(setup);
        var request = Assert.Single(setup.Wire.WithdrawalRequests);
        Assert.Equal(exchange == "okx" ? "25" : "27.5", request.Field(exchange == "okx" ? "amt" : "amount"));
        Assert.Equal(972.5m, setup.Wire.Balance);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
        await BooksAreRightAsync(setup);
    }

    // ---- Sites and keys --------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(SitesWithoutApiWithdrawal))]
    public async Task A_site_that_takes_no_API_withdrawal_cannot_be_switched_on_and_is_never_asked_for_one(string exchange, string region, string host)
    {
        var setup = await SetupAsync(WireOf(exchange), region, pays: false);
        var poolId = await AddPoolAsync(setup, 100m);

        // The account page: the switch does not go on, and nothing is saved.
        var switched = await setup.Host.Accounts.UpdateAsync(Store, setup.Account.Id, SwitchOn);
        Assert.False(switched.Ok);
        Assert.Equal([AccountService.NoWithdrawalText(setup.ExchangeName)], switched.Errors);
        var stored = await StoredAsync(setup);
        Assert.False(stored.MayWithdraw || stored.PayPayouts);

        // Even with both switches on in the database, as a server that changed the site of an account would
        // have them, the account pays nothing.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"PayPayouts\" = true, \"MayWithdraw\" = true WHERE \"Id\" = '{setup.Account.Id}'");
        await setup.Offers.RefreshAsync();
        Assert.False(setup.Offers.IsOffered(Store, "USDT"));
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal((PayoutStartOutcome.Refused, SettlementForwarding.CannotWithdrawText), (started.Outcome, started.Refusal));
        await PassAsync(setup);

        Assert.Empty(await RowsAsync());
        Assert.Empty(setup.Wire.WithdrawalRequests);
        Assert.Equal((100m, 0m), await PoolAsync(poolId));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        TheExchangeWasAskedProperly(setup, host);
    }

    [Theory]
    [InlineData("read_only", "203.0.113.5", "This key can't withdraw, so it can't send funds out.")]
    [InlineData("read_only,withdraw", "", "This key can withdraw and is not restricted to an IP address. Use a key that can't withdraw, or restrict the key to your server's IP address.")]
    public async Task Paying_is_switched_on_at_OKX_only_with_a_key_OKX_reports_as_able_and_bound(string perm, string ip, string error)
    {
        var wire = new OkxWire { Perm = perm, Ip = ip };
        // A key that can withdraw and is bound to no address is not even taken for receiving.
        if (ip.Length == 0)
            wire.Perm = "read_only";
        var setup = await SetupAsync(wire, pays: false);
        wire.Perm = perm;

        var switched = await setup.Host.Accounts.UpdateAsync(Store, setup.Account.Id, SwitchOn);

        Assert.False(switched.Ok);
        Assert.Contains(error, switched.Errors);
        var stored = await StoredAsync(setup);
        Assert.False(stored.MayWithdraw || stored.PayPayouts);
        await setup.Offers.RefreshAsync();
        Assert.False(setup.Offers.IsOffered(Store, "USDT"));
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Refused, started.Outcome);
        Assert.Empty(setup.Wire.WithdrawalRequests);
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
    }

    [Fact]
    public async Task WhiteBIT_does_not_say_what_a_key_may_do_so_paying_is_switched_on_with_a_warning()
    {
        var setup = await SetupAsync(new WhiteBitWire(), pays: false);

        var switched = await setup.Host.Accounts.UpdateAsync(Store, setup.Account.Id, SwitchOn);

        Assert.True(switched.Ok, string.Join(" ", switched.Errors));
        Assert.Contains("The exchange doesn't report whether this key can withdraw.", switched.Warnings);
        Assert.Contains("The exchange doesn't report whether this key is IP-restricted. Make sure it is.", switched.Warnings);
        var stored = await StoredAsync(setup);
        Assert.True(stored.MayWithdraw && stored.PayPayouts);
        await setup.Offers.RefreshAsync();
        Assert.True(setup.Offers.IsOffered(Store, "USDT"));
        Assert.Empty(setup.Wire.Unanswered);
        Assert.Empty(setup.Wire.Problems);
    }

    [Fact]
    public async Task A_network_OKX_closed_for_withdrawals_is_read_from_OKX_and_refused_on_the_page()
    {
        var wire = new OkxWire();
        var setup = await SetupAsync(wire);
        wire.TronWithdrawals = false;

        var started = await StartAsync(setup, "p1", 25m);

        Assert.Equal(PayoutStartOutcome.Refused, started.Outcome);
        Assert.StartsWith("OKX does not send USDT on", started.Refusal);
        Assert.Empty(await RowsAsync());
        Assert.Empty(wire.WithdrawalRequests);
        Assert.Empty(wire.Unanswered);
        Assert.Empty(wire.Problems);
    }
}
