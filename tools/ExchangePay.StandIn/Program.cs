using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ExchangePay.StandIn;

// A stand-in for an exchange, on this machine only. It answers the five calls the plugin's Bitstamp client
// makes to receive payments (the list of currencies, the withdrawal fees, the WebSocket token that names
// the user, the deposit address, the list of crypto deposits), and it checks the signature of each private
// call with its own code, not the plugin's. It holds made-up accounts and made-up deposits in memory.
// It is not Bitstamp and proves nothing about Bitstamp: what Bitstamp really answers is not known here.
//
//   dotnet run --project tools/ExchangePay.StandIn -- [--port 23443] [--tls <directory>]
//                                                     [--account <key>:<secret>[:<user id>]]...
//
// The server listens on https://127.0.0.1:<port>/ with a certificate it makes for itself and keeps in the
// directory of --tls (standin.crt, standin.key). A process that is to trust it gets the certificate added
// to the roots it trusts; for a .NET process on Linux: SSL_CERT_FILE=<a file with the usual roots and
// standin.crt>. The plugin is pointed at it by the setting of its Debug build:
//
//   BTCPAY_EXCHANGEPAY_STANDIN=bitstamp=https://127.0.0.1:23443/api/v2/
//
// Without --account there is one account: key "standin-key", secret "standin-secret", user 1001.
//
// What a person (or a script) does to it, without a key, under /control/:
//   GET  /control/                 everything it holds, and how often each call was made
//   POST /control/deposits         {"asset":"USDT","network":"ethereum","amount":"25"} and optionally
//                                  "key", "status" (FINALIZED), "pendingReason", "address", "txid",
//                                  "sender", "secondsAgo": a deposit arrives on the account
//   POST /control/deposits/{id}    {"status":"FINALIZED","pendingReason":null}: the deposit changes
//   POST /control/trouble          {"times":3,"status":503}: the next calls of the API fail that way

var port = 23443;
var tls = Path.Combine(Path.GetTempPath(), "exchangepay-standin");
var exchange = new Exchange();
for (var i = 0; i < args.Length; i++)
{
    string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
    switch (args[i])
    {
        case "--port": port = int.Parse(Value(), CultureInfo.InvariantCulture); break;
        case "--tls": tls = Path.GetFullPath(Value()); break;
        case "--account":
            var parts = Value().Split(':');
            if (parts.Length is < 2 or > 3 || parts.Any(p => p.Length == 0))
                throw new ArgumentException("--account takes <key>:<secret> or <key>:<secret>:<user id>.");
            exchange.AddAccount(parts[0], parts[1], parts.Length == 3 ? parts[2] : null);
            break;
        default: throw new ArgumentException($"Unknown argument {args[i]}.");
    }
}
if (exchange.Accounts.Count == 0)
    exchange.AddAccount("standin-key", "standin-secret", "1001");

var builder = WebApplication.CreateBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var certificate = Tls.LoadOrCreate(tls);
// Loopback only: nothing off this machine can reach the made-up accounts or the control calls.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(certificate)));
var app = builder.Build();

const string Api = "/api/v2";

// Public: the currencies and their networks.
app.MapGet(Api + "/currencies/", (HttpRequest request) => exchange.Call(request.HttpContext, null, _ => Results.Json(Exchange.Currencies())));

app.MapPost(Api + "/fees/withdrawal/", (HttpRequest request) => exchange.Call(request.HttpContext, "", (account, _) => Results.Json(Exchange.Fees())));

app.MapPost(Api + "/websockets_token/", (HttpRequest request) => exchange.Call(request.HttpContext, "", (account, _) =>
    Results.Json(new Dictionary<string, object?> { ["token"] = Guid.NewGuid().ToString("N"), ["user_id"] = account.UserId, ["valid_sec"] = 60 })));

app.MapPost(Api + "/{code}_address/", (HttpRequest request, string code) => exchange.Call(request.HttpContext, "network", (account, form) =>
{
    var asset = code.ToUpperInvariant();
    var network = form.GetValueOrDefault("network") ?? "";
    if (!Exchange.Offers(asset, network))
        return Exchange.Error(HttpStatusCode.BadRequest, "API5000", $"No deposit address for {asset} on '{network}'.");
    var address = exchange.AddressOf(account, asset, network);
    var answer = new Dictionary<string, object?> { ["address"] = address.Address, ["network"] = network };
    if (address.Memo is not null)
        answer["destination_tag"] = address.Memo;
    return Results.Json(answer);
}));

app.MapGet(Api + "/crypto-transactions/deposits/", (HttpRequest request) => exchange.Call(request.HttpContext, "limit offset since", (account, query) =>
{
    var limit = Math.Clamp(Number(query, "limit") ?? 100, 1, 1000);
    var offset = Math.Max(Number(query, "offset") ?? 0, 0);
    var since = Number(query, "since") is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : DateTimeOffset.MinValue;
    return Results.Json(exchange.DepositsOf(account, since).Skip((int)offset).Take((int)limit).Select(d => d.ForApi()));
}));

app.MapGet("/control/", () => Results.Json(exchange.Everything()));

app.MapPost("/control/deposits", async (HttpContext http) =>
{
    var wanted = await ReadJson(http);
    try
    {
        return Results.Json(exchange.Arrive(wanted).ForControl());
    }
    catch (ArgumentException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 400);
    }
});

app.MapPost("/control/deposits/{id}", async (HttpContext http, string id) =>
{
    var wanted = await ReadJson(http);
    return exchange.Change(id, Text(wanted, "status"), wanted.TryGetProperty("pendingReason", out var reason), Text(wanted, "pendingReason")) is { } changed
        ? Results.Json(changed.ForControl())
        : Results.Json(new { error = $"There is no deposit {id}." }, statusCode: 404);
});

app.MapPost("/control/trouble", async (HttpContext http) =>
{
    var wanted = await ReadJson(http);
    var times = wanted.TryGetProperty("times", out var t) && t.TryGetInt32(out var n) ? n : 1;
    var status = wanted.TryGetProperty("status", out var s) && s.TryGetInt32(out var code) ? code : 503;
    exchange.Trouble(times, status);
    return Results.Json(new { times, status });
});

Console.WriteLine($"ExchangePay stand-in exchange: https://127.0.0.1:{port}{Api}/  (control: https://127.0.0.1:{port}/control/)");
Console.WriteLine($"Certificate to trust: {Path.Combine(tls, Tls.CertificateFile)}");
foreach (var account in exchange.Accounts.Values)
    Console.WriteLine($"Account: key {account.Key}, user {account.UserId}");
app.Run();
return;

static long? Number(IReadOnlyDictionary<string, string> values, string name) =>
    values.TryGetValue(name, out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

static string? Text(JsonElement e, string name) =>
    e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

static async Task<JsonElement> ReadJson(HttpContext http)
{
    using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
    var body = await reader.ReadToEndAsync();
    try
    {
        return JsonDocument.Parse(body.Length == 0 ? "{}" : body).RootElement.Clone();
    }
    catch (JsonException)
    {
        return JsonDocument.Parse("{}").RootElement.Clone();
    }
}

namespace ExchangePay.StandIn
{
    /// <summary>The certificate the stand-in answers with: made once, kept as two files, good for this machine only.</summary>
    public static class Tls
    {
        public const string CertificateFile = "standin.crt";
        public const string KeyFile = "standin.key";

        public static X509Certificate2 LoadOrCreate(string directory)
        {
            Directory.CreateDirectory(directory);
            var certificatePath = Path.Combine(directory, CertificateFile);
            var keyPath = Path.Combine(directory, KeyFile);
            if (!File.Exists(certificatePath) || !File.Exists(keyPath))
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var request = new CertificateRequest("CN=ExchangePay stand-in exchange", key, HashAlgorithmName.SHA256);
                var names = new SubjectAlternativeNameBuilder();
                names.AddIpAddress(IPAddress.Loopback);
                names.AddIpAddress(IPAddress.IPv6Loopback);
                names.AddDnsName("localhost");
                request.CertificateExtensions.Add(names.Build());
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
                var now = DateTimeOffset.UtcNow;
                using var made = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
                File.WriteAllText(certificatePath, made.ExportCertificatePem() + "\n");
                File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem() + "\n");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            using var loaded = X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
            // Through the PKCS#12 form, so that the key is usable for a server on every platform.
            return X509CertificateLoader.LoadPkcs12(loaded.Export(X509ContentType.Pkcs12), null);
        }
    }

    public sealed record Account(string Key, string Secret, string UserId);

    public sealed record Handed(string Address, string? Memo);

    public sealed class Deposit
    {
        public required string Id { get; init; }
        public required string AccountKey { get; init; }
        public required string Asset { get; init; }
        public required string Network { get; init; }
        public required string Address { get; init; }
        public string? Memo { get; init; }
        public required decimal Amount { get; init; }
        public required string TxId { get; init; }
        public string? Sender { get; init; }
        public required DateTimeOffset Time { get; init; }
        public string Status { get; set; } = "FINALIZED";
        public string? PendingReason { get; set; }

        /// <summary>The fields the plugin's Bitstamp client reads from a crypto deposit.</summary>
        public Dictionary<string, object?> ForApi()
        {
            var fields = new Dictionary<string, object?>
            {
                ["id"] = Id,
                ["currency"] = Asset,
                ["network"] = Network,
                ["destination_address"] = Address,
                ["txid"] = TxId,
                ["amount"] = Amount.ToString(CultureInfo.InvariantCulture),
                ["datetime"] = Time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ["status"] = Status
            };
            if (PendingReason is not null)
                fields["pending_reason"] = PendingReason;
            if (Sender is not null)
                fields["originator_address"] = Sender;
            return fields;
        }

        public Dictionary<string, object?> ForControl()
        {
            var fields = ForApi();
            fields["account"] = AccountKey;
            fields["memo"] = Memo;
            return fields;
        }
    }

    /// <summary>Everything the stand-in holds. One lock: it serves a person's try, not a load.</summary>
    public sealed class Exchange
    {
        /// <summary>How far a request's time may be from this machine's, and how long a nonce is remembered.</summary>
        private static readonly TimeSpan TimeWindow = TimeSpan.FromSeconds(150);

        private static readonly (string Asset, string Name, string[] Networks)[] Offered =
        [
            ("USDT", "Tether", ["ethereum", "tron", "solana"]),
            ("USDC", "USD Coin", ["ethereum", "solana"]),
            ("BTC", "Bitcoin", ["bitcoin"]),
            ("XRP", "XRP", ["xrp"])
        ];

        private readonly Lock _gate = new();
        private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Key, string Asset, string Network), Handed> _addresses = [];
        private readonly List<Deposit> _deposits = [];
        private readonly Dictionary<string, DateTimeOffset> _nonces = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, int> _calls = new(StringComparer.Ordinal);
        private readonly List<string> _refused = [];
        private long _nextDeposit = 1000;
        private int _troubleLeft;
        private int _troubleStatus;

        public IReadOnlyDictionary<string, Account> Accounts => _accounts;

        public void AddAccount(string key, string secret, string? userId) =>
            _accounts[key] = new Account(key, secret, userId ?? (1001 + _accounts.Count).ToString(CultureInfo.InvariantCulture));

        public static bool Offers(string asset, string network) =>
            Offered.Any(o => o.Asset == asset && o.Networks.Contains(network, StringComparer.Ordinal));

        public static object Currencies() =>
            Offered.Select(o => new Dictionary<string, object?>
            {
                ["name"] = o.Name,
                ["currency"] = o.Asset,
                ["type"] = "crypto",
                ["symbol"] = o.Asset,
                ["decimals"] = 8,
                ["deposit"] = "Enabled",
                ["withdrawal"] = "Enabled",
                ["networks"] = o.Networks.Select(n => new Dictionary<string, object?>
                {
                    ["network"] = n,
                    ["withdrawal_minimum_amount"] = "10",
                    ["withdrawal_decimals"] = 6,
                    ["deposit"] = "Enabled",
                    ["withdrawal"] = "Enabled"
                }).ToArray()
            }).Append(new Dictionary<string, object?>
            {
                ["name"] = "Euro", ["currency"] = "EUR", ["type"] = "fiat", ["symbol"] = "€", ["decimals"] = 2,
                ["deposit"] = "Enabled", ["withdrawal"] = "Enabled", ["networks"] = Array.Empty<object>()
            }).ToArray();

        public static object Fees() =>
            Offered.SelectMany(o => o.Networks.Select(n => new Dictionary<string, object?>
            {
                ["currency"] = o.Asset.ToLowerInvariant(),
                ["fee"] = n == "ethereum" ? "5" : "1",
                ["network"] = n
            })).ToArray();

        public static IResult Error(HttpStatusCode status, string code, string reason) =>
            Results.Json(new Dictionary<string, object?> { ["status"] = "error", ["reason"] = reason, ["code"] = code }, statusCode: (int)status);

        /// <summary>A public call: counted, and failing while trouble was asked for.</summary>
        public IResult Call(HttpContext http, string? signedNames, Func<IReadOnlyDictionary<string, string>, IResult> answer)
        {
            lock (_gate)
            {
                Count(http);
                return TroubleNow() ?? answer(new Dictionary<string, string>());
            }
        }

        /// <summary>
        /// A private call: the account of its key, after the headers, the time, the nonce and the signature
        /// were checked. The values are the query of a GET or the form of a POST.
        /// </summary>
        public async Task<IResult> Call(HttpContext http, string names, Func<Account, IReadOnlyDictionary<string, string>, IResult> answer)
        {
            var request = http.Request;
            string body;
            using (var reader = new StreamReader(request.Body, Encoding.UTF8))
                body = await reader.ReadToEndAsync();
            lock (_gate)
            {
                Count(http);
                if (TroubleNow() is { } trouble)
                    return trouble;
                if (Refusal(request, body, out var account) is { } refusal)
                {
                    _refused.Add($"{DateTimeOffset.UtcNow:O} {request.Method} {request.Path}: {refusal.Reason}");
                    if (_refused.Count > 50)
                        _refused.RemoveAt(0);
                    return Error(HttpStatusCode.Forbidden, refusal.Code, refusal.Reason);
                }
                var values = request.Method == HttpMethods.Get
                    ? request.Query.ToDictionary(q => q.Key, q => q.Value.ToString())
                    : ParseForm(body);
                return answer(account!, values);
            }
        }

        private (string Code, string Reason)? Refusal(HttpRequest request, string body, out Account? account)
        {
            account = null;
            string Header(string name) => request.Headers[name].ToString();
            var auth = Header("X-Auth");
            if (auth.Length == 0)
                return ("API0009", "Missing X-Auth header");
            if (!auth.StartsWith("BITSTAMP ", StringComparison.Ordinal) || !_accounts.TryGetValue(auth["BITSTAMP ".Length..], out account))
                return ("API0001", "API key not found");
            var signature = Header("X-Auth-Signature");
            if (signature.Length == 0)
                return ("API0010", "Missing X-Auth-Signature header");
            var nonce = Header("X-Auth-Nonce");
            if (nonce.Length != 36)
                return ("API0012", "X-Auth-Nonce header must be 36 characters long");
            var timestamp = Header("X-Auth-Timestamp");
            if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
                return ("API0018", "X-Auth-Timestamp header is invalid");
            var now = DateTimeOffset.UtcNow;
            if ((now - DateTimeOffset.FromUnixTimeMilliseconds(ms)).Duration() > TimeWindow)
                return ("API0017", "X-Auth-Timestamp header is out of boundaries");
            var version = Header("X-Auth-Version");
            if (version != "v2")
                return ("API0014", "X-Auth-Version header must be v2");
            var contentType = request.ContentType ?? "";
            if (body.Length == 0 && contentType.Length > 0)
                return ("API0020", "Content-Type header should not be present");
            if (body.Length > 0 && contentType != "application/x-www-form-urlencoded")
                return ("API0019", "Content-Type header is not accepted");
            // The text Bitstamp's documentation gives for the signature, put together here from the request
            // as it arrived, not by the plugin's code.
            var signed = "BITSTAMP " + account.Key + request.Method.ToUpperInvariant() + request.Host.Value
                         + request.PathBase.Value + request.Path.Value + request.QueryString.Value
                         + contentType + nonce + timestamp + version + body;
            var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(account.Secret), Encoding.UTF8.GetBytes(signed)));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature.ToUpperInvariant())))
                return ("API0005", "Invalid signature");
            foreach (var old in _nonces.Where(n => now - n.Value > TimeWindow).Select(n => n.Key).ToArray())
                _nonces.Remove(old);
            if (!_nonces.TryAdd(account.Key + " " + nonce, now))
                return ("API0004", "Invalid nonce");
            return null;
        }

        private static Dictionary<string, string> ParseForm(string body)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                values[Uri.UnescapeDataString(parts[0].Replace('+', ' '))] = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : "";
            }
            return values;
        }

        private void Count(HttpContext http)
        {
            var name = http.Request.Method + " " + http.Request.Path.Value;
            _calls[name] = _calls.GetValueOrDefault(name) + 1;
        }

        private IResult? TroubleNow()
        {
            if (_troubleLeft <= 0)
                return null;
            _troubleLeft--;
            return Error((HttpStatusCode)_troubleStatus, "API9999", "The stand-in was asked to fail this call.");
        }

        public void Trouble(int times, int status)
        {
            lock (_gate)
            {
                _troubleLeft = Math.Max(times, 0);
                _troubleStatus = status is >= 400 and <= 599 ? status : 503;
            }
        }

        /// <summary>The account's address for the asset on the network; made on the first call and then kept.</summary>
        public Handed AddressOf(Account account, string asset, string network)
        {
            var key = (account.Key, asset, network);
            if (_addresses.TryGetValue(key, out var address))
                return address;
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{account.Key}|{asset}|{network}"));
            var hex = Convert.ToHexStringLower(digest);
            // Made up, in the form an address of the network has; none of them belongs to anybody on purpose.
            address = network switch
            {
                "ethereum" => new Handed("0x" + hex[..40], null),
                "xrp" => new Handed("r" + Base58(digest, 33), (BitConverter.ToUInt32(digest, 0) % 900_000_000 + 100_000_000).ToString(CultureInfo.InvariantCulture)),
                "tron" => new Handed("T" + Base58(digest, 33), null),
                "bitcoin" => new Handed("bc1q" + Bech32(digest, 38), null),
                _ => new Handed(Base58(digest, 44), null)
            };
            _addresses[key] = address;
            return address;
        }

        private static string Base58(byte[] digest, int length)
        {
            const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
            var text = new StringBuilder(length);
            for (var i = 0; text.Length < length; i++)
                text.Append(alphabet[(digest[i % digest.Length] + i) % alphabet.Length]);
            return text.ToString();
        }

        private static string Bech32(byte[] digest, int length)
        {
            const string alphabet = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
            var text = new StringBuilder(length);
            for (var i = 0; text.Length < length; i++)
                text.Append(alphabet[(digest[i % digest.Length] + i) % alphabet.Length]);
            return text.ToString();
        }

        public IEnumerable<Deposit> DepositsOf(Account account, DateTimeOffset since) =>
            _deposits.Where(d => d.AccountKey == account.Key && d.Time >= since).OrderByDescending(d => d.Time).ThenByDescending(d => d.Id, StringComparer.Ordinal).ToArray();

        public Deposit Arrive(JsonElement wanted)
        {
            static string? Text(JsonElement e, string name) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

            lock (_gate)
            {
                var key = Text(wanted, "key");
                if (key is null && _accounts.Count != 1)
                    throw new ArgumentException("\"key\" has to name the account: there is more than one.");
                if (!_accounts.TryGetValue(key ?? _accounts.Keys.Single(), out var account))
                    throw new ArgumentException($"There is no account with the key '{key}'.");
                var asset = (Text(wanted, "asset") ?? "").ToUpperInvariant();
                var network = Text(wanted, "network") ?? "";
                if (!Offers(asset, network))
                    throw new ArgumentException($"'{asset}' on '{network}' is not offered.");
                var amountText = Text(wanted, "amount") ?? (wanted.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetRawText() : "");
                if (!decimal.TryParse(amountText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
                    throw new ArgumentException("\"amount\" has to be a number above zero.");
                var own = AddressOf(account, asset, network);
                var secondsAgo = wanted.TryGetProperty("secondsAgo", out var s) && s.TryGetInt32(out var n) ? n : 0;
                var id = (++_nextDeposit).ToString(CultureInfo.InvariantCulture);
                var deposit = new Deposit
                {
                    Id = id,
                    AccountKey = account.Key,
                    Asset = asset,
                    Network = network,
                    Address = Text(wanted, "address") ?? own.Address,
                    Memo = own.Memo,
                    Amount = amount,
                    TxId = Text(wanted, "txid") ?? "0x" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("deposit " + id + Guid.NewGuid()))),
                    Sender = Text(wanted, "sender"),
                    Time = DateTimeOffset.UtcNow.AddSeconds(-secondsAgo),
                    Status = Text(wanted, "status") ?? "FINALIZED",
                    PendingReason = Text(wanted, "pendingReason")
                };
                _deposits.Add(deposit);
                return deposit;
            }
        }

        public Deposit? Change(string id, string? status, bool reasonGiven, string? reason)
        {
            lock (_gate)
            {
                var deposit = _deposits.FirstOrDefault(d => d.Id == id);
                if (deposit is null)
                    return null;
                if (status is not null)
                    deposit.Status = status;
                if (reasonGiven)
                    deposit.PendingReason = reason;
                return deposit;
            }
        }

        public object Everything()
        {
            lock (_gate)
            {
                return new Dictionary<string, object?>
                {
                    ["accounts"] = _accounts.Values.Select(a => new Dictionary<string, object?>
                    {
                        ["key"] = a.Key,
                        ["userId"] = a.UserId,
                        ["addresses"] = _addresses.Where(x => x.Key.Key == a.Key).Select(x => new Dictionary<string, object?>
                        {
                            ["asset"] = x.Key.Asset, ["network"] = x.Key.Network, ["address"] = x.Value.Address, ["memo"] = x.Value.Memo
                        }).ToArray()
                    }).ToArray(),
                    ["deposits"] = _deposits.Select(d => d.ForControl()).ToArray(),
                    ["calls"] = new SortedDictionary<string, int>(_calls),
                    ["refused"] = _refused.ToArray(),
                    ["troubleLeft"] = _troubleLeft
                };
            }
        }
    }
}
