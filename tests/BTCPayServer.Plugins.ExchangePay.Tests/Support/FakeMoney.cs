using System.Net;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>What the pretend exchange does with the next request that moves money.</summary>
public enum MoneyOutcome
{
    /// <summary>The request happens and its answer arrives.</summary>
    Answered,
    /// <summary>The request happens, and its answer is lost on the way back.</summary>
    AnswerLost,
    /// <summary>The exchange refuses the request: nothing happens.</summary>
    Refused,
    /// <summary>The request never reaches the exchange, and the caller can't tell.</summary>
    NotHappened
}

/// <summary>How the next request that moves money goes, and what the exchange makes of it.</summary>
public sealed record MoneyScript
{
    public MoneyOutcome Outcome { get; init; } = MoneyOutcome.Answered;
    /// <summary>What the call throws when the outcome is not <see cref="MoneyOutcome.Answered"/>. A fitting error by default.</summary>
    public Exception? Error { get; init; }
    /// <summary>How long the request stays out of the exchange's lookups: the number of lookups that do not list it.</summary>
    public int ListedAfterLookups { get; init; }
    /// <summary>The exchange never lists the request.</summary>
    public bool NeverListed { get; init; }
    public SpotOrderState SaleState { get; init; } = SpotOrderState.Done;
    /// <summary>What a sale sold; everything by default.</summary>
    public decimal? Sold { get; init; }
    public WithdrawalState WithdrawalState { get; init; } = WithdrawalState.Pending;
    public WalletTransferState TransferState { get; init; } = WalletTransferState.Done;

    public static MoneyScript Lost => new() { Outcome = MoneyOutcome.AnswerLost };
    public static MoneyScript Refused => new() { Outcome = MoneyOutcome.Refused };
    public static MoneyScript NotHappened => new() { Outcome = MoneyOutcome.NotHappened };
}

/// <summary>A request that happened at the pretend exchange.</summary>
public sealed class FakeMoneyRequest
{
    public required string Kind { get; init; }
    public required string ClientId { get; init; }
    public required string Id { get; init; }
    public required string Asset { get; init; }
    public required decimal Amount { get; init; }
    /// <summary>Where a withdrawal was asked to go, as the request named it: the exchange's code of the network, the address and the memo.</summary>
    public string? Chain { get; init; }
    public string? Address { get; init; }
    public string? Memo { get; init; }
    /// <summary>
    /// How the exchange lists the withdrawal, where that is not as it was asked for: another way to write
    /// the asset, the address or the memo, another client id. An empty text is an entry that does not say it.
    /// </summary>
    public string? ListedAsset { get; set; }
    public string? ListedAddress { get; set; }
    public string? ListedMemo { get; set; }
    public string? ListedClientId { get; set; }
    /// <summary>The amount the exchange lists for the withdrawal, where that is not the amount the request named.</summary>
    public decimal? ListedAmount { get; set; }
    public SpotOrderState SaleState { get; set; }
    public decimal Sold { get; set; }
    public decimal Received { get; set; }
    public WithdrawalState WithdrawalState { get; set; }
    public string? TxId { get; set; }
    public decimal? Fee { get; set; }
    public string? FeeAsset { get; set; }
    public WalletTransferState TransferState { get; set; }
    public int LookupsBeforeListed { get; set; }
    public bool NeverListed { get; set; }
}

/// <summary>
/// The money side of a pretend exchange account: balances per wallet, sales, withdrawals and transfers
/// between wallets, each scripted to happen or not and to be answered or not, and lookups that list
/// them at once, later or never. It never sees a real exchange.
/// </summary>
public sealed class FakeMoneyDesk
{
    private readonly object _gate = new();
    private readonly Dictionary<(WalletKind Wallet, string Asset), decimal> _balances = [];
    private readonly Queue<MoneyScript> _scripts = new();
    private readonly List<FakeMoneyRequest> _requests = [];
    private readonly List<string> _calls = [];
    private readonly List<string> _balanceReads = [];
    private readonly List<string> _violations = [];
    private readonly Queue<Exception> _lookupErrors = new();
    private int _ids;

    /// <summary>What one unit of a sold asset brings in.</summary>
    public decimal Price { get; set; } = 2m;

    /// <summary>The fee a sale takes, in <see cref="SaleFeeAsset"/>; none while that is not set.</summary>
    public decimal SaleFee { get; set; }
    public string? SaleFeeAsset { get; set; }

    /// <summary>
    /// The database the plugin writes its steps to. When set, every request that moves money first checks,
    /// on a connection of its own, that the step with the request's client id is committed as
    /// <c>Sending</c>.
    /// </summary>
    public TestDatabase? Database { get; set; }

    /// <summary>Thrown by every lookup for as long as it is set.</summary>
    public Exception? LookupError { get; set; }

    /// <summary>
    /// The exchange answers a lookup of a withdrawal by its own id that its list does not show with "not
    /// listed", as most exchanges do, and not with nothing.
    /// </summary>
    public bool NamesUnlistedById { get; set; }

    /// <summary>Thrown by every balance read for as long as it is set.</summary>
    public Exception? BalanceError { get; set; }

    /// <summary>Runs after a request is decided and before its answer leaves, so a test can act in that moment.</summary>
    public Func<FakeMoneyRequest?, Task>? BeforeAnswer { get; set; }

    /// <summary>
    /// Runs when a balance read has arrived and before it is answered, with the assets it asks about, so a
    /// test can hold the answer back or act in that moment.
    /// </summary>
    public Func<IReadOnlyCollection<string>?, CancellationToken, Task>? BeforeBalance { get; set; }

    public int LookupCalls;
    public int BalanceCalls;

    /// <summary>What every balance read asked about, oldest first: its assets in the order of the alphabet, "(all)" where it named none.</summary>
    public IReadOnlyList<string> BalanceReads
    {
        get { lock (_gate) return _balanceReads.ToArray(); }
    }

    /// <summary>Every request that moves money the desk was sent, as "kind clientId", oldest first.</summary>
    public IReadOnlyList<string> Calls
    {
        get { lock (_gate) return _calls.ToArray(); }
    }

    /// <summary>What went against the rules a pretend exchange checks: a client id sent twice, a request whose step was not committed as Sending.</summary>
    public IReadOnlyList<string> Violations
    {
        get { lock (_gate) return _violations.ToArray(); }
    }

    public IReadOnlyList<FakeMoneyRequest> Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public FakeMoneyDesk SetBalance(string asset, decimal amount, WalletKind wallet = WalletKind.Funding)
    {
        lock (_gate)
            _balances[(wallet, asset)] = amount;
        return this;
    }

    public decimal Balance(string asset, WalletKind wallet = WalletKind.Funding)
    {
        lock (_gate)
            return _balances.GetValueOrDefault((wallet, asset));
    }

    /// <summary>How the next request that moves money goes. Requests with nothing scripted are answered.</summary>
    public FakeMoneyDesk Next(MoneyScript script)
    {
        lock (_gate)
            _scripts.Enqueue(script);
        return this;
    }

    /// <summary>The next lookup fails with this error, once.</summary>
    public void FailNextLookup(Exception error)
    {
        lock (_gate)
            _lookupErrors.Enqueue(error);
    }

    /// <summary>
    /// A withdrawal the exchange lists that no request of the plugin made: one made by hand on the exchange's
    /// website (no client id) or by another program (a client id the plugin never gave out).
    /// </summary>
    public FakeMoneyRequest Foreign(string id, string asset, decimal amount, string? address = null, string? memo = null, string clientId = "",
        WithdrawalState state = WithdrawalState.Completed)
    {
        var request = new FakeMoneyRequest
        {
            Kind = "withdraw", ClientId = clientId, Id = id, Asset = asset, Amount = amount, Address = address, Memo = memo, WithdrawalState = state
        };
        lock (_gate)
            _requests.Add(request);
        return request;
    }

    /// <summary>Changes a request that happened, as the exchange moves it on.</summary>
    public void Change(string clientId, Action<FakeMoneyRequest> change)
    {
        lock (_gate)
            change(_requests.Single(r => r.ClientId == clientId));
    }

    internal static ExchangeApiException Refusal(HttpStatusCode status = HttpStatusCode.BadRequest, string code = "-1013", string message = "Refused.") =>
        new(ExchangeKind.Binance, status, code, message);

    internal static ExchangeApiException Lost() =>
        new(ExchangeKind.Binance, HttpStatusCode.GatewayTimeout, null, "The answer was lost.", outcomeUnknown: true);

    internal async Task<IReadOnlyList<AssetBalance>> BalancesAsync(WalletKind wallet, IReadOnlyCollection<string>? assets, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref BalanceCalls);
        lock (_gate)
            _balanceReads.Add(assets is null ? "(all)" : string.Join(",", assets.Order(StringComparer.Ordinal)));
        if (BeforeBalance is { } before)
            await before(assets, cancellationToken);
        if (BalanceError is { } error)
            throw error;
        lock (_gate)
            return _balances.Where(b => b.Key.Wallet == wallet && (assets is null || assets.Contains(b.Key.Asset, StringComparer.OrdinalIgnoreCase)))
                .Select(b => new AssetBalance(b.Key.Asset, b.Value)).ToArray();
    }

    /// <summary>Takes a request: checks it, decides what happens, moves the balances, and answers or throws.</summary>
    internal async Task<FakeMoneyRequest> TakeAsync(string kind, string clientId, string asset, decimal amount,
        Action<FakeMoneyRequest, MoneyScript> happen, Func<string, FakeMoneyRequest> make)
    {
        if (Database is { } database)
        {
            var state = await database.ScalarAsync<object?>(
                $"SELECT \"State\" FROM \"{ExchangePayConstants.DatabaseSchema}\".\"SettlementSteps\" WHERE \"ClientId\" = '{clientId}' " +
                $"UNION ALL SELECT \"State\" FROM \"{ExchangePayConstants.DatabaseSchema}\".\"PayoutWithdrawals\" WHERE \"ClientId\" = '{clientId}'");
            if (state as string != "Sending")
                Violate($"The request {clientId} was sent while its step or payout withdrawal was {state ?? "not written"}.");
        }
        MoneyScript script;
        FakeMoneyRequest? request = null;
        lock (_gate)
        {
            _calls.Add($"{kind} {clientId}");
            if (_requests.Any(r => r.ClientId == clientId) || _calls.Count(c => c.EndsWith(" " + clientId, StringComparison.Ordinal)) > 1)
                _violations.Add($"The client id {clientId} was sent twice.");
            script = _scripts.TryDequeue(out var next) ? next : new MoneyScript();
            if (script.Outcome is MoneyOutcome.Answered or MoneyOutcome.AnswerLost)
            {
                request = make($"{kind}-{Interlocked.Increment(ref _ids)}");
                request.LookupsBeforeListed = script.ListedAfterLookups;
                request.NeverListed = script.NeverListed;
                happen(request, script);
                _requests.Add(request);
            }
        }
        if (BeforeAnswer is { } before)
            await before(request);
        return script.Outcome switch
        {
            MoneyOutcome.Answered => request!,
            MoneyOutcome.Refused => throw script.Error ?? Refusal(),
            _ => throw script.Error ?? Lost()
        };
    }

    internal void Move(WalletKind wallet, string asset, decimal by) =>
        _balances[(wallet, asset)] = _balances.GetValueOrDefault((wallet, asset)) + by;

    /// <summary>A lookup by client id or by the exchange's id. Null when the exchange does not list the request (yet).</summary>
    internal FakeMoneyRequest? Find(string kind, string? id, string clientId)
    {
        Interlocked.Increment(ref LookupCalls);
        lock (_gate)
        {
            if (_lookupErrors.TryDequeue(out var once))
                throw once;
            if (LookupError is { } error)
                throw error;
            var request = _requests.FirstOrDefault(r => r.Kind == kind && (id is not null ? r.Id == id : r.ClientId == clientId));
            if (request is null || request.NeverListed)
                return null;
            if (request.LookupsBeforeListed > 0)
            {
                request.LookupsBeforeListed--;
                return null;
            }
            return request;
        }
    }

    private void Violate(string what)
    {
        lock (_gate)
            _violations.Add(what);
        throw new InvalidOperationException(what);
    }
}
