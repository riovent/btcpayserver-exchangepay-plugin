using System.Collections.Concurrent;
using System.Net;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Push;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>One account on a pretend exchange: what it offers, which deposits it has, how it fails.</summary>
public sealed class FakeExchange
{
    private readonly object _gate = new();
    private readonly List<AssetNetwork> _networks = [];
    private readonly List<DepositRecord> _deposits = [];
    private readonly List<DepositQuery> _queries = [];
    private readonly List<(string Asset, string Chain)> _addressRequests = [];
    private readonly Queue<Exception> _depositErrors = new();
    private readonly List<IReadOnlyCollection<string>?> _catalogueReads = [];

    public string? Uid { get; set; }
    public KeyPermissionReport Permissions { get; set; } = new() { CanRead = true, CanTrade = false, CanWithdraw = false };

    /// <summary>What the pretend exchange's site can do for this account. Nothing, unless a test says otherwise.</summary>
    public bool SupportsTrading { get; set; }
    public bool SupportsWithdrawal { get; set; }
    public bool HasSeparateTradingWallet { get; set; }

    /// <summary>The market a sale asks for; by default every pair is offered with no limits.</summary>
    public Func<string, string, SpotMarket?>? Market { get; set; }

    /// <summary>Thrown by the read of a market for as long as it is set.</summary>
    public Exception? MarketError { get; set; }

    /// <summary>Thrown by the matching call for as long as it is set.</summary>
    public Exception? AccountError { get; set; }
    public Exception? NetworksError { get; set; }
    public Exception? AddressError { get; set; }
    public Exception? DepositsError { get; set; }

    /// <summary>Overrides the generated address.</summary>
    public Func<string, string, DepositAddress>? AddressFor { get; set; }

    /// <summary>Awaited before a deposit read answers, so a test can hold a read open.</summary>
    public Func<DepositQuery, CancellationToken, Task>? BeforeRead { get; set; }

    /// <summary>Awaited before the account is reported, so a test can keep the exchange from answering.</summary>
    public Func<CancellationToken, Task>? BeforeAccount { get; set; }

    /// <summary>Awaited before the assets and networks are listed, so a test can keep the exchange from answering.</summary>
    public Func<CancellationToken, Task>? BeforeNetworks { get; set; }

    public int AccountCalls;
    public int NetworkCalls;

    /// <summary>Balances, sales, withdrawals and transfers between wallets.</summary>
    public FakeMoneyDesk Money { get; } = new();

    /// <summary>The exchange's gift cards.</summary>
    public FakeGiftCardDesk GiftCards { get; } = new();

    public IReadOnlyList<DepositQuery> DepositQueries
    {
        get { lock (_gate) return _queries.ToArray(); }
    }

    public IReadOnlyList<(string Asset, string Chain)> AddressRequests
    {
        get { lock (_gate) return _addressRequests.ToArray(); }
    }

    public FakeExchange Offer(string asset, string networkId, string? chain = null, decimal? minDeposit = null,
        bool? memoRequired = null, bool depositEnabled = true, decimal? withdrawFee = null, decimal? withdrawMin = null,
        int? withdrawPrecision = null, bool withdrawEnabled = true, string? chainName = null, string? assetName = null,
        string? exchangeAsset = null, int? confirmations = null, string? contractAddress = null, decimal? withdrawMax = null)
    {
        lock (_gate)
        {
            _networks.Add(new AssetNetwork
            {
                WithdrawMax = withdrawMax,
                Asset = asset,
                ExchangeAsset = exchangeAsset,
                Confirmations = confirmations,
                ContractAddress = contractAddress,
                AssetName = assetName,
                Chain = chain ?? networkId.ToUpperInvariant(),
                ChainName = chainName,
                NetworkId = networkId,
                MinDeposit = minDeposit,
                MemoRequired = memoRequired,
                DepositEnabled = depositEnabled,
                WithdrawFee = withdrawFee,
                WithdrawMin = withdrawMin,
                WithdrawPrecision = withdrawPrecision,
                WithdrawEnabled = withdrawEnabled
            });
        }
        return this;
    }

    /// <summary>The exchange offers nothing any more, until <see cref="Offer"/> adds to it again.</summary>
    public FakeExchange ClearNetworks()
    {
        lock (_gate)
            _networks.Clear();
        return this;
    }

    /// <summary>Adds the deposit, or replaces the one with the same id (a status change).</summary>
    public void Put(DepositRecord record)
    {
        lock (_gate)
        {
            _deposits.RemoveAll(d => d.DepositId == record.DepositId);
            _deposits.Add(record);
        }
    }

    /// <summary>The exchange no longer returns the deposit.</summary>
    public void Forget(string depositId)
    {
        lock (_gate)
            _deposits.RemoveAll(d => d.DepositId == depositId);
    }

    /// <summary>The next deposit read fails with this error, once.</summary>
    public void FailNextRead(Exception error)
    {
        lock (_gate)
            _depositErrors.Enqueue(error);
    }

    internal IReadOnlyList<AssetNetwork> ListNetworks()
    {
        lock (_gate)
            return _networks.ToArray();
    }

    /// <summary>The assets every answered catalogue read asked about, oldest first. Null for a read of everything.</summary>
    public IReadOnlyList<IReadOnlyCollection<string>?> CatalogueReads
    {
        get { lock (_gate) return _catalogueReads.ToArray(); }
    }

    internal void NoteCatalogueRead(IReadOnlyCollection<string>? assets)
    {
        lock (_gate)
            _catalogueReads.Add(assets);
    }

    internal DepositAddress Address(string asset, string chain)
    {
        lock (_gate)
            _addressRequests.Add((asset, chain));
        if (AddressError is { } error)
            throw error;
        if (AddressFor is { } custom)
            return custom(asset, chain);
        var networkId = ListNetworks().FirstOrDefault(n => n.Asset == asset && n.Chain == chain)?.NetworkId ?? chain.ToLowerInvariant();
        return new DepositAddress
        {
            Asset = asset,
            Chain = chain,
            NetworkId = networkId,
            Address = $"addr-{Uid ?? "nouid"}-{asset}-{chain}".ToLowerInvariant()
        };
    }

    internal IReadOnlyList<DepositRecord> Read(DepositQuery query)
    {
        lock (_gate)
        {
            _queries.Add(query);
            if (_depositErrors.TryDequeue(out var once))
                throw once;
            if (DepositsError is { } error)
                throw error;
            return _deposits
                .Where(d => d.Timestamp >= query.From && d.Timestamp <= query.To)
                .Where(d => query.Assets is null || query.Assets.Contains(d.Asset, StringComparer.OrdinalIgnoreCase))
                .ToArray();
        }
    }
}

/// <param name="describes">
/// The assets the client describes, for an exchange that describes assets one by one. Null lists everything
/// the pretend exchange offers.
/// </param>
public sealed class FakeExchangeClient(ExchangeKind kind, FakeExchange exchange, IReadOnlyCollection<string>? describes = null) : IExchangeClient
{
    public ExchangeKind Exchange => kind;
    public bool SupportsWithdrawal => exchange.SupportsWithdrawal;
    public bool SupportsTrading => exchange.SupportsTrading;
    public bool HasSeparateTradingWallet => exchange.HasSeparateTradingWallet;

    public async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref exchange.AccountCalls);
        if (exchange.BeforeAccount is { } before)
            await before(cancellationToken);
        if (exchange.AccountError is { } error)
            throw error;
        return new AccountInfo { AccountId = exchange.Uid, Permissions = exchange.Permissions };
    }

    public async Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref exchange.NetworkCalls);
        if (exchange.BeforeNetworks is { } before)
            await before(cancellationToken);
        if (exchange.NetworksError is { } error)
            throw error;
        exchange.NoteCatalogueRead(describes);
        return describes is null
            ? exchange.ListNetworks()
            : exchange.ListNetworks().Where(n => describes.Contains(n.Asset, StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    public Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default) =>
        Task.FromResult(exchange.Address(asset, chain));

    public async Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default)
    {
        if (exchange.BeforeRead is { } before)
            await before(query, cancellationToken);
        return exchange.Read(query);
    }

    public Task<IReadOnlyList<AssetBalance>> GetBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default) =>
        exchange.Money.BalancesAsync(WalletKind.Funding, assets, cancellationToken);

    public Task<IReadOnlyList<AssetBalance>> GetTradingBalancesAsync(IReadOnlyCollection<string>? assets, CancellationToken cancellationToken = default) =>
        exchange.Money.BalancesAsync(HasSeparateTradingWallet ? WalletKind.Trading : WalletKind.Funding, assets, cancellationToken);

    public async Task<WithdrawalResult> WithdrawAsync(WithdrawalRequest request, CancellationToken cancellationToken = default)
    {
        var desk = exchange.Money;
        var taken = await desk.TakeAsync("withdraw", request.ClientId, request.Asset, request.Amount,
            (r, script) =>
            {
                r.WithdrawalState = script.WithdrawalState;
                desk.Move(WalletKind.Funding, request.Asset, -request.Amount);
            },
            id => new FakeMoneyRequest
            {
                Kind = "withdraw", ClientId = request.ClientId, Id = id, Asset = request.Asset, Amount = request.Amount,
                Chain = request.Chain, Address = request.Address, Memo = request.Memo
            });
        return new WithdrawalResult(taken.Id);
    }

    public Task<WithdrawalStatus?> GetWithdrawalAsync(string? withdrawalId, string clientId, string asset, CancellationToken cancellationToken = default) =>
        Task.FromResult(exchange.Money.Find("withdraw", withdrawalId, clientId) is { } r
            ? new WithdrawalStatus
            {
                WithdrawalId = r.Id, State = r.WithdrawalState, TxId = r.TxId, Fee = r.Fee, Amount = r.ListedAmount ?? r.Amount, RawStatus = r.WithdrawalState.ToString(),
                // As an exchange lists a withdrawal: what it is of, where it went and the client id of its request.
                Asset = Listed(r.ListedAsset ?? r.Asset), Address = Listed(r.ListedAddress ?? r.Address), Memo = Listed(r.ListedMemo ?? r.Memo),
                ClientId = Listed(r.ListedClientId ?? r.ClientId)
            }
            : withdrawalId is not null && exchange.Money.NamesUnlistedById
                ? new WithdrawalStatus { WithdrawalId = withdrawalId, State = WithdrawalState.Unknown, RawStatus = ExchangeLookup.NotListed }
                : null);

    private static string? Listed(string? value) => string.IsNullOrEmpty(value) ? null : value;

    public Task<SpotMarket?> GetSpotMarketAsync(string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
    {
        if (exchange.MarketError is { } error)
            throw error;
        return Task.FromResult(exchange.Market is { } market
            ? market(baseAsset, quoteAsset)
            : new SpotMarket { Symbol = baseAsset + quoteAsset, Base = baseAsset, Quote = quoteAsset });
    }

    public async Task<WalletTransferResult> TransferAsync(WalletTransferRequest request, CancellationToken cancellationToken = default)
    {
        var desk = exchange.Money;
        var taken = await desk.TakeAsync("transfer", request.ClientId, request.Asset, request.Amount,
            (r, script) =>
            {
                r.TransferState = script.TransferState;
                if (script.TransferState != WalletTransferState.Failed)
                {
                    desk.Move(request.From, request.Asset, -request.Amount);
                    desk.Move(request.To, request.Asset, request.Amount);
                }
            },
            id => new FakeMoneyRequest { Kind = "transfer", ClientId = request.ClientId, Id = id, Asset = request.Asset, Amount = request.Amount });
        return new WalletTransferResult(taken.Id, taken.TransferState);
    }

    public Task<WalletTransferResult?> GetTransferAsync(string? transferId, string clientId, string asset, CancellationToken cancellationToken = default) =>
        Task.FromResult(exchange.Money.Find("transfer", transferId, clientId) is { } r ? new WalletTransferResult(r.Id, r.TransferState) : null);

    // The pretend exchange can do all three, whatever the descriptor of the exchange it stands for says:
    // what the plugin asks of it is what a test looks at.
    public Task<GiftCardCheck> CheckGiftCardAsync(string number, CancellationToken cancellationToken = default) =>
        Task.FromResult(exchange.GiftCards.Check(number));

    public Task<GiftCardRedemption> RedeemGiftCardAsync(GiftCardRedemptionRequest request, CancellationToken cancellationToken = default) =>
        exchange.GiftCards.RedeemAsync(kind, request, cancellationToken);

    public Task<GiftCardRedemption?> GetGiftCardRedemptionAsync(string code, DateTimeOffset since, CancellationToken cancellationToken = default) =>
        Task.FromResult(exchange.GiftCards.Find(code, since));

    public GiftCardRefusal ReadGiftCardRefusal(ExchangeApiException refusal) => FakeGiftCardDesk.Read(refusal);

    public async Task<SpotOrderResult> SellMarketAsync(SpotSellRequest request, CancellationToken cancellationToken = default)
    {
        var desk = exchange.Money;
        var wallet = HasSeparateTradingWallet ? WalletKind.Trading : WalletKind.Funding;
        var taken = await desk.TakeAsync("sell", request.ClientId, request.Market.Base, request.Amount,
            (r, script) =>
            {
                r.SaleState = script.SaleState;
                r.Sold = script.SaleState == SpotOrderState.Failed ? script.Sold ?? 0m : script.Sold ?? request.Amount;
                r.Received = r.Sold * desk.Price;
                desk.Move(wallet, request.Market.Base, -r.Sold);
                desk.Move(wallet, request.Market.Quote, r.Received);
                if (r.Sold > 0m && desk.SaleFee > 0m && desk.SaleFeeAsset is { } feeAsset)
                {
                    r.Fee = desk.SaleFee;
                    r.FeeAsset = feeAsset;
                    desk.Move(wallet, feeAsset, -desk.SaleFee);
                }
            },
            id => new FakeMoneyRequest { Kind = "sell", ClientId = request.ClientId, Id = id, Asset = request.Market.Base, Amount = request.Amount });
        return Order(taken);
    }

    public Task<SpotOrderResult?> GetOrderAsync(SpotMarket market, string? orderId, string clientId, CancellationToken cancellationToken = default) =>
        Task.FromResult(exchange.Money.Find("sell", orderId, clientId) is { } r ? Order(r) : null);

    private static SpotOrderResult Order(FakeMoneyRequest r) => new()
    {
        OrderId = r.Id,
        State = r.SaleState,
        Sold = r.Sold,
        Received = r.Received,
        Fee = r.Fee ?? 0m,
        FeeAsset = r.FeeAsset,
        RawStatus = r.SaleState.ToString()
    };
}

/// <summary>Hands out fake clients by API key. A key nobody registered is rejected like a wrong key.</summary>
public sealed class FakeExchangeClientFactory : IExchangeClientFactory
{
    private readonly ConcurrentDictionary<string, FakeExchange> _byApiKey = new(StringComparer.Ordinal);

    public ConcurrentQueue<ExchangeConnectionOptions> Created { get; } = new();

    public FakeExchange Register(string apiKey, FakeExchange exchange)
    {
        _byApiKey[apiKey] = exchange;
        return exchange;
    }

    public IExchangeClient Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options)
    {
        Created.Enqueue(options);
        // An exchange that describes assets one by one answers for the assets it is asked about, and for
        // its usual ones when it is asked about none, like the real client.
        if (_byApiKey.TryGetValue(options.Credentials.ApiKey, out var exchange))
            return new FakeExchangeClient(descriptor.Kind, exchange, descriptor.CatalogueAssets is { } usual ? options.Assets ?? usual : null);
        var rejected = new ExchangeApiException(descriptor.Kind, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        return new FakeExchangeClient(descriptor.Kind, new FakeExchange
        {
            AccountError = rejected,
            NetworksError = rejected,
            AddressError = rejected,
            DepositsError = rejected
        });
    }
}

/// <summary>Stands in for BTCPay Server's stores: holds the ones a test put there and counts what was saved.</summary>
public sealed class FakeStores : IStoreGateway
{
    private readonly ConcurrentDictionary<string, BTCPayServer.Data.StoreData> _stores = new(StringComparer.Ordinal);
    private int _saves;

    public int Saves => Volatile.Read(ref _saves);

    public BTCPayServer.Data.StoreData Put(BTCPayServer.Data.StoreData store)
    {
        _stores[store.Id] = store;
        return store;
    }

    public void Remove(string storeId) => _stores.TryRemove(storeId, out _);

    public Task<BTCPayServer.Data.StoreData?> FindAsync(string storeId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_stores.GetValueOrDefault(storeId));

    public Task SaveAsync(BTCPayServer.Data.StoreData store, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _saves);
        _stores[store.Id] = store;
        return Task.CompletedTask;
    }
    /// <summary>The names of the store's users, by store and user id.</summary>
    public ConcurrentDictionary<string, Dictionary<string, string>> Users { get; } = new(StringComparer.Ordinal);

    private int _userNameReads;

    /// <summary>How often the names of a store's users were asked for.</summary>
    public int UserNameReads => Volatile.Read(ref _userNameReads);

    public Task<IReadOnlyDictionary<string, string>> UserNamesAsync(string storeId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _userNameReads);
        return Task.FromResult<IReadOnlyDictionary<string, string>>(Users.TryGetValue(storeId, out var users)
            ? new Dictionary<string, string>(users, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal));
    }
}

/// <summary>
/// Stands in for BTCPay Server's rates. Every asset is worth one unit of the store's currency at once,
/// unless a test gives another answer, one that never comes or one that fails.
/// </summary>
public sealed class FakeStoreRates : IStoreRates
{
    private readonly ConcurrentQueue<string[]> _asked = new();
    private int _described;

    public string Currency { get; set; } = "USD";
    public bool Scripted { get; set; }
    public bool DefaultsBehind { get; set; }
    /// <summary>The assets the store's rules can't price, as reading the rules would find them.</summary>
    public List<RateAnswer> Unpriced { get; } = [];
    /// <summary>What asking for an asset comes to. An asset that is not here gets a rate of one.</summary>
    public Dictionary<string, Func<Task<RateAnswer>>> Answers { get; } = new(StringComparer.Ordinal);
    /// <summary>Reading the rules fails with this.</summary>
    public Exception? DescribeFails { get; set; }
    /// <summary>Asking fails with this before any question is out.</summary>
    public Exception? AskFails { get; set; }

    /// <summary>The assets of every round of questions, in order.</summary>
    public IReadOnlyList<string[]> Asked => _asked.ToArray();
    public int Described => Volatile.Read(ref _described);

    public RateAnswer Priced(string asset, decimal rate) => new() { Asset = asset, Currency = Currency, Rate = rate };

    public StoreRateRules Describe(BTCPayServer.Data.StoreData store, IReadOnlyCollection<string> assets)
    {
        Interlocked.Increment(ref _described);
        if (DescribeFails is { } error)
            throw error;
        return new StoreRateRules(Currency, Scripted, DefaultsBehind, Unpriced.Where(u => assets.Contains(u.Asset)).ToArray());
    }

    public IReadOnlyDictionary<string, Task<RateAnswer>> Ask(BTCPayServer.Data.StoreData store, IReadOnlyCollection<string> assets)
    {
        _asked.Enqueue(assets.ToArray());
        if (AskFails is { } error)
            throw error;
        return assets.ToDictionary(a => a,
            a => Answers.TryGetValue(a, out var answer) ? answer() : Task.FromResult(Priced(a, 1m)), StringComparer.Ordinal);
    }
}

/// <summary>Stands in for BTCPay Server's payments: keeps what was recorded and counts the calls.</summary>
public sealed class FakePaymentRecorder : IPaymentRecorder
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DepositPayment> _payments = new(StringComparer.Ordinal);
    private readonly List<DepositPayment> _added = [];
    private readonly List<DepositPayment> _updated = [];
    private readonly List<(string InvoiceId, string Message, bool Warning)> _logs = [];

    /// <summary>Invoices that cannot take a payment (deleted, method removed).</summary>
    public HashSet<string> UnavailableInvoices { get; } = new(StringComparer.Ordinal);

    /// <summary>Makes every write fail, as when BTCPay Server's database is down.</summary>
    public Exception? Failure { get; set; }

    public int AddCalls;
    public int UpdateCalls;

    public IReadOnlyList<DepositPayment> Added
    {
        get { lock (_gate) return _added.ToArray(); }
    }

    public IReadOnlyList<DepositPayment> Updated
    {
        get { lock (_gate) return _updated.ToArray(); }
    }

    public IReadOnlyList<(string InvoiceId, string Message, bool Warning)> Logs
    {
        get { lock (_gate) return _logs.ToArray(); }
    }

    /// <summary>The payments as they stand now, by payment id.</summary>
    public IReadOnlyDictionary<string, DepositPayment> Payments
    {
        get { lock (_gate) return new Dictionary<string, DepositPayment>(_payments, StringComparer.Ordinal); }
    }

    public DepositPayment Single() => Payments.Values.Single();

    /// <summary>A payment that exists already, for example recorded by another server before a crash.</summary>
    public void Seed(DepositPayment payment)
    {
        lock (_gate)
            _payments[payment.PaymentId] = payment;
    }

    public Task<PaymentRecordOutcome> AddAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref AddCalls);
        if (Failure is { } failure)
            throw failure;
        lock (_gate)
        {
            if (UnavailableInvoices.Contains(payment.InvoiceId))
                return Task.FromResult(PaymentRecordOutcome.InvoiceUnavailable);
            if (_payments.TryGetValue(payment.PaymentId, out var existing))
            {
                return Task.FromResult(existing.InvoiceId == payment.InvoiceId
                    ? PaymentRecordOutcome.AlreadyRecorded
                    : PaymentRecordOutcome.Conflict);
            }
            _payments[payment.PaymentId] = payment;
            _added.Add(payment);
            return Task.FromResult(PaymentRecordOutcome.Added);
        }
    }

    public Task<PaymentRecordOutcome> UpdateAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref UpdateCalls);
        if (Failure is { } failure)
            throw failure;
        lock (_gate)
        {
            if (!_payments.TryGetValue(payment.PaymentId, out var existing) || existing.InvoiceId != payment.InvoiceId)
                return Task.FromResult(PaymentRecordOutcome.InvoiceUnavailable);
            // As BTCPay Server's own recorder: a settled payment does not go back to waiting.
            if (existing.Status == RecordedPaymentStatus.Settled && payment.Status == RecordedPaymentStatus.Processing)
                payment = payment with { Status = RecordedPaymentStatus.Settled };
            _payments[payment.PaymentId] = payment;
            _updated.Add(payment);
            return Task.FromResult(PaymentRecordOutcome.Updated);
        }
    }

    public Task<RecordedPaymentStatus?> FindAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        if (Failure is { } failure)
            throw failure;
        lock (_gate)
        {
            return Task.FromResult<RecordedPaymentStatus?>(
                _payments.TryGetValue(payment.PaymentId, out var existing) && existing.InvoiceId == payment.InvoiceId ? existing.Status : null);
        }
    }

    public Task WriteInvoiceLogAsync(string invoiceId, string message, bool warning, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _logs.Add((invoiceId, message, warning));
        return Task.CompletedTask;
    }
}

public sealed class FakeInvoiceLookup : IInvoiceLookup
{
    private readonly ConcurrentDictionary<string, InvoiceSnapshot> _invoices = new(StringComparer.Ordinal);

    public void Set(InvoiceSnapshot invoice) => _invoices[invoice.Id] = invoice;

    public void Set(string id, string storeId, InvoiceStage stage, DateTimeOffset expiresAt, DateTimeOffset? monitoringUntil = null,
        params string[] paymentMethodIds) =>
        Set(new InvoiceSnapshot
        {
            Id = id,
            StoreId = storeId,
            Stage = stage,
            ExpiresAt = expiresAt,
            MonitoringUntil = monitoringUntil ?? expiresAt.AddHours(24),
            PaymentMethodIds = paymentMethodIds
        });

    /// <summary>Changes an invoice that is there, as the merchant or the passing of time does.</summary>
    public void Change(string id, Func<InvoiceSnapshot, InvoiceSnapshot> change) => _invoices[id] = change(_invoices[id]);

    public void Remove(string id) => _invoices.TryRemove(id, out _);

    public Task<InvoiceSnapshot?> GetAsync(string invoiceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_invoices.GetValueOrDefault(invoiceId));

    public Task<IReadOnlyDictionary<string, InvoiceSnapshot>> GetManyAsync(IReadOnlyCollection<string> invoiceIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, InvoiceSnapshot>>(
            invoiceIds.Where(_invoices.ContainsKey).ToDictionary(id => id, id => _invoices[id], StringComparer.Ordinal));
}

/// <summary>A question to BTCPay Server about invoices: about one of them alone, or about several at once.</summary>
public sealed record InvoiceQuestion(bool AtOnce, IReadOnlyList<string> InvoiceIds);

/// <summary>BTCPay Server's invoices, which a test can make unreadable: all of them, or some.</summary>
public sealed class FaultyInvoiceLookup(IInvoiceLookup inner) : IInvoiceLookup
{
    public const string DownError = "BTCPay Server's database is not reachable.";
    public const string AtOnceError = "BTCPay Server cannot answer for several invoices at once.";

    private readonly ConcurrentQueue<InvoiceQuestion> _asked = new();

    /// <summary>Every question fails.</summary>
    public bool Down { get; set; }

    /// <summary>A question about invoices at once fails, whatever their number; each invoice alone is answered.</summary>
    public bool AtOnceDown { get; set; }

    /// <summary>Invoices that cannot be read: a question that covers one of them fails, alone or with others.</summary>
    public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

    /// <summary>What the test wants to happen right before a question is answered or fails.</summary>
    public Func<InvoiceQuestion, Task>? Before { get; set; }

    /// <summary>How many questions were asked, answered or not.</summary>
    public int Calls => _asked.Count;

    /// <summary>The questions in the order they were asked, answered or not.</summary>
    public IReadOnlyList<InvoiceQuestion> Asked => _asked.ToArray();

    public async Task<InvoiceSnapshot?> GetAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        await CheckAsync(new InvoiceQuestion(false, [invoiceId]));
        return await inner.GetAsync(invoiceId, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, InvoiceSnapshot>> GetManyAsync(IReadOnlyCollection<string> invoiceIds, CancellationToken cancellationToken = default)
    {
        await CheckAsync(new InvoiceQuestion(true, invoiceIds.ToArray()));
        return await inner.GetManyAsync(invoiceIds, cancellationToken);
    }

    private async Task CheckAsync(InvoiceQuestion question)
    {
        _asked.Enqueue(question);
        if (Before is { } before)
            await before(question);
        if (Down)
            throw new InvalidOperationException(DownError);
        if (question.AtOnce && AtOnceDown)
            throw new InvalidOperationException(AtOnceError);
        if (question.InvoiceIds.FirstOrDefault(Unreadable.Contains) is { } broken)
            throw new InvalidOperationException($"Invoice {broken} cannot be read.");
    }
}

/// <summary>
/// The plugin's database, with something the test wants to happen right before it is opened: a failure
/// of the test's choosing, or the server being told to stop in the middle of a run.
/// </summary>
public sealed class ScriptedDatabase(IDbContextFactory<ExchangePayDbContext> inner) : IDbContextFactory<ExchangePayDbContext>
{
    private Action<int>? _script;
    private int _attempts;

    /// <summary>How often the database was asked for since the script was set.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>
    /// From here on the script runs before every attempt to open the database, with the attempt's number,
    /// one for the first. What it throws is what the caller of the database gets.
    /// </summary>
    public void Script(Action<int> script)
    {
        Volatile.Write(ref _attempts, 0);
        Volatile.Write(ref _script, script);
    }

    public void Clear() => Volatile.Write(ref _script, null);

    public ExchangePayDbContext CreateDbContext()
    {
        if (Volatile.Read(ref _script) is { } script)
            script(Interlocked.Increment(ref _attempts));
        return inner.CreateDbContext();
    }
}

/// <summary>BTCPay Server's stores, some of which a test can make unreadable.</summary>
public sealed class FaultyStores(IStoreGateway inner) : IStoreGateway
{
    private int _finds;

    /// <summary>Stores BTCPay Server cannot be asked about.</summary>
    public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

    /// <summary>What a question about an unreadable store ends with.</summary>
    public Func<string, Exception> Error { get; set; } = storeId => new InvalidOperationException($"Store {storeId} cannot be read.");

    public int Finds => Volatile.Read(ref _finds);

    public Task<BTCPayServer.Data.StoreData?> FindAsync(string storeId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _finds);
        if (Unreadable.Contains(storeId))
            throw Error(storeId);
        return inner.FindAsync(storeId, cancellationToken);
    }

    public Task SaveAsync(BTCPayServer.Data.StoreData store, CancellationToken cancellationToken = default) =>
        inner.SaveAsync(store, cancellationToken);
}

/// <summary>A push connection the test drives by hand.</summary>
public sealed class FakePushClient : IDepositPushClient
{
    private readonly TaskCompletionSource<Func<DepositHint, ValueTask>> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsConnected { get; set; } = true;
    public string? LastError { get; set; }
    public Task Stopped => _stopped.Task;

    /// <summary>
    /// True makes the client say that it is connected as soon as it runs, as the real client does after
    /// every connect. Off unless a test turns it on: the hint makes the watcher read, and most tests count reads.
    /// </summary>
    public bool HintsOnConnect { get; init; }

    /// <summary>Ends the connection with an error, as a client does that gave up.</summary>
    public void Fail(Exception error) => _failed.TrySetException(error);

    public async Task RunAsync(Func<DepositHint, ValueTask> onHint, CancellationToken cancellationToken)
    {
        _started.TrySetResult(onHint);
        if (HintsOnConnect)
            await onHint(DepositHint.Reconnected);
        try
        {
            await _failed.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            IsConnected = false;
            _stopped.TrySetResult();
        }
    }

    public async Task SendAsync(DepositHint hint)
    {
        var onHint = await _started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await onHint(hint);
    }
}

public sealed class FakePushClientFactory : IPushClientFactory
{
    public ConcurrentQueue<FakePushClient> Created { get; } = new();

    /// <summary>Off unless a test turns it on: most tests want plain polling.</summary>
    public bool Enabled { get; set; }

    /// <summary>The clients made from now on say that they are connected, see <see cref="FakePushClient.HintsOnConnect"/>.</summary>
    public bool HintOnConnect { get; set; }

    public IDepositPushClient? Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options)
    {
        if (!Enabled)
            return null;
        var client = new FakePushClient { HintsOnConnect = HintOnConnect };
        Created.Enqueue(client);
        return client;
    }
}

/// <summary>The plugin's database, except that the next few attempts to open it fail.</summary>
public sealed class FlakyDatabase(IDbContextFactory<ExchangePayDbContext> inner) : IDbContextFactory<ExchangePayDbContext>
{
    private int _failNext;
    private int _letThrough;
    private int _opened;

    /// <summary>How many attempts fail, starting with the next one unless <see cref="LetThrough"/> says later.</summary>
    public int FailNext
    {
        get => Volatile.Read(ref _failNext);
        set => Volatile.Write(ref _failNext, value);
    }

    /// <summary>How many attempts still work before the failures start.</summary>
    public int LetThrough
    {
        get => Math.Max(0, Volatile.Read(ref _letThrough));
        set => Volatile.Write(ref _letThrough, value);
    }

    /// <summary>How often the database was opened successfully.</summary>
    public int Opened => Volatile.Read(ref _opened);

    public ExchangePayDbContext CreateDbContext()
    {
        if (FailNext > 0 && Interlocked.Decrement(ref _letThrough) < 0 && Interlocked.Decrement(ref _failNext) >= 0)
            throw new InvalidOperationException("The database is not reachable.");
        Interlocked.Increment(ref _opened);
        return inner.CreateDbContext();
    }
}
