using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using ExchangePay.Core.Tests;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>An exchange account connected through the account service, with the pretend exchange behind it.</summary>
public sealed record TestAccount(AccountView View, FakeExchange Exchange, string ApiKey)
{
    public string Id => View.Id;
    public string AccountKey => View.AccountKey;
}

/// <summary>
/// The plugin's own services, wired the way the plugin wires them, on a real database and with pretend
/// exchanges, a pretend BTCPay Server and a clock the test moves.
/// </summary>
public sealed class TestHost : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly IDataProtectionProvider _dataProtection;
    private readonly Action<IServiceCollection>? _configure;
    private readonly List<TestHost> _forks = [];
    private int _keys;

    private TestHost(TestDatabase database, FixedTime time, FakeExchangeClientFactory exchanges, FakePaymentRecorder payments,
        FakeInvoiceLookup invoices, FakePushClientFactory push, IDataProtectionProvider dataProtection, ExchangePayAssets assets,
        CapturedLogs logs, FakeStores stores, FakeStoreRates rates, FakePayoutGateway payouts, Action<IServiceCollection>? configure)
    {
        _configure = configure;
        Payouts = payouts;
        Stores = stores;
        Rates = rates;
        Database = database;
        Logs = logs;
        Time = time;
        Exchanges = exchanges;
        Payments = payments;
        Invoices = invoices;
        Push = push;
        Assets = assets;
        _dataProtection = dataProtection;

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddSingleton(dataProtection);
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton(database.Factory);
        services.AddSingleton<IExchangeClientFactory>(exchanges);
        services.AddSingleton<IPushClientFactory>(push);
        services.AddSingleton<IPaymentRecorder>(payments);
        services.AddSingleton<IInvoiceLookup>(invoices);
        services.AddSingleton<IStoreGateway>(stores);
        services.AddSingleton<IStoreRates>(rates);
        services.AddSingleton<IPayoutGateway>(payouts);
        ExchangePayPlugin.AddServices(services, assets);
        configure?.Invoke(services);
        Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    /// <summary>A host on an emptied database.</summary>
    /// <param name="configure">Registers more services, or other ones in place of the pretend BTCPay Server.</param>
    public static async Task<TestHost> CreateAsync(TestDatabase database, string? extraAssets = null,
        Action<IServiceCollection>? configure = null)
    {
        await database.ResetAsync();
        return new TestHost(database, new FixedTime(Start), new FakeExchangeClientFactory(), new FakePaymentRecorder(),
            new FakeInvoiceLookup(), new FakePushClientFactory(), new EphemeralDataProtectionProvider(),
            ExchangePayAssets.FromConfiguration(extraAssets), new CapturedLogs(), new FakeStores(), new FakeStoreRates(), new FakePayoutGateway(), configure);
    }

    /// <summary>
    /// A second server process: its own services and in-memory state, the same database, clock, exchanges
    /// and data protection keys.
    /// </summary>
    public TestHost Fork()
    {
        var fork = new TestHost(Database, Time, Exchanges, Payments, Invoices, Push, _dataProtection, Assets, Logs, Stores, Rates, Payouts, _configure);
        _forks.Add(fork);
        return fork;
    }

    public TestDatabase Database { get; }
    public ServiceProvider Services { get; }
    public FixedTime Time { get; }
    public FakeExchangeClientFactory Exchanges { get; }
    public FakePaymentRecorder Payments { get; }
    public FakeInvoiceLookup Invoices { get; }
    /// <summary>BTCPay Server's stores as the plugin sees them. A store nobody put there does not exist.</summary>
    public FakeStores Stores { get; }
    /// <summary>BTCPay Server's rates as the plugin's pages see them. Every asset has a rate unless a test says otherwise.</summary>
    public FakeStoreRates Rates { get; }
    public FakePushClientFactory Push { get; }
    /// <summary>BTCPay Server's payouts as the plugin sees and marks them.</summary>
    public FakePayoutGateway Payouts { get; }
    public ExchangePayAssets Assets { get; }
    /// <summary>Everything the services of this host and its forks wrote to the log.</summary>
    public CapturedLogs Logs { get; }

    public AccountService Accounts => Get<AccountService>();
    public StoreSettingsService Settings => Get<StoreSettingsService>();
    public StoreNames Names => Get<StoreNames>();
    public ReservationService Reservations => Get<ReservationService>();
    public DepositService Deposits => Get<DepositService>();
    public DepositQueries DepositQueries => Get<DepositQueries>();
    public AccountMarks AccountMarks => Get<AccountMarks>();
    public AccountCatalogues Catalogues => Get<AccountCatalogues>();
    public CatalogueReader CatalogueReader => Get<CatalogueReader>();
    public DepositDecisions DepositDecisions => Get<DepositDecisions>();
    public DepositReader Reader => Get<DepositReader>();
    public DepositWatcher Watcher => Get<DepositWatcher>();
    public AddressCacheService Addresses => Get<AddressCacheService>();
    public ReservationReleaser Releaser => Get<ReservationReleaser>();
    public ReservationReconciler Reconciler => Get<ReservationReconciler>();
    public WebhookService Webhooks => Get<WebhookService>();
    public PushHub PushHub => Get<PushHub>();
    public CatalogueRefresher Refresher => Get<CatalogueRefresher>();
    public PushState PushState => Get<PushState>();
    public SecretProtector Secrets => Get<SecretProtector>();
    public OverviewService Overview => Get<OverviewService>();
    public StoreRateCheck RateCheck => Get<StoreRateCheck>();
    public WalletsMenu WalletsMenu => Get<WalletsMenu>();

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public DateTimeOffset Now => Time.Now;

    public void Advance(TimeSpan by) => Time.Now += by;

    // ---- Accounts ------------------------------------------------------------------------------

    /// <summary>
    /// Connects an exchange account to a store. The pretend exchange offers USDT on Tron and Ethereum
    /// unless <paramref name="configure"/> says otherwise.
    /// </summary>
    public async Task<TestAccount> AddAccountAsync(string storeId, string exchange = "binance", string? uid = null,
        Action<FakeExchange>? configure = null, AccountRole role = AccountRole.Receive, bool enabled = true, string? label = null)
    {
        var apiKey = $"key-{Interlocked.Increment(ref _keys):D4}-{Guid.NewGuid():N}";
        var fake = new FakeExchange { Uid = uid ?? "uid" + Guid.NewGuid().ToString("N")[..10] };
        if (configure is null)
            fake.Offer("USDT", "tron", "TRX").Offer("USDT", "ethereum", "ETH");
        else
            configure(fake);
        Exchanges.Register(apiKey, fake);
        var result = await Accounts.AddAsync(storeId, new AccountInput
        {
            Exchange = exchange,
            Label = label,
            Role = role,
            Enabled = enabled,
            ApiKey = apiKey,
            ApiSecret = "secret-" + Guid.NewGuid().ToString("N"),
            Passphrase = "passphrase-" + Guid.NewGuid().ToString("N")
        });
        Assert.True(result.Ok, string.Join(" ", result.Errors));
        return new TestAccount(result.Account!, fake, apiKey);
    }

    /// <summary>
    /// Connects an account at an exchange that reports no account id, so that its account key is a
    /// fingerprint of the API key.
    /// </summary>
    public async Task<TestAccount> AddAccountWithoutIdAsync(string storeId, string exchange = "bitstamp",
        AccountRole role = AccountRole.Receive)
    {
        var apiKey = $"anon-{Interlocked.Increment(ref _keys):D4}-{Guid.NewGuid():N}";
        var fake = new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX");
        Exchanges.Register(apiKey, fake);
        var result = await Accounts.AddAsync(storeId, new AccountInput
        {
            Exchange = exchange,
            Role = role,
            ApiKey = apiKey,
            ApiSecret = "secret-" + Guid.NewGuid().ToString("N"),
            Passphrase = "passphrase-" + Guid.NewGuid().ToString("N")
        });
        Assert.True(result.Ok, string.Join(" ", result.Errors));
        return new TestAccount(result.Account!, fake, apiKey);
    }

    public async Task SaveSettingsAsync(string storeId, Action<ExchangePayStoreSettings> change)
    {
        var settings = await Settings.GetAsync(storeId);
        change(settings);
        Assert.Empty(await Settings.SaveAsync(storeId, settings));
    }

    // ---- Invoices ------------------------------------------------------------------------------

    /// <summary>An open invoice that expires in 15 minutes and is watched for a day after that.</summary>
    public InvoiceSnapshot OpenInvoice(string storeId, string invoiceId, params string[] assets)
    {
        var invoice = new InvoiceSnapshot
        {
            Id = invoiceId,
            StoreId = storeId,
            Stage = InvoiceStage.Open,
            ExpiresAt = Now.AddMinutes(15),
            MonitoringUntil = Now.AddMinutes(15).AddHours(24),
            PaymentMethodIds = (assets.Length == 0 ? ["USDT"] : assets).Select(ExchangePayAssets.IdOf).ToArray()
        };
        Invoices.Set(invoice);
        return invoice;
    }

    public void SetStage(string invoiceId, InvoiceStage stage)
    {
        var invoice = Invoices.GetAsync(invoiceId).Result ?? throw new InvalidOperationException("Unknown invoice " + invoiceId);
        Invoices.Set(invoice with { Stage = stage });
    }

    /// <summary>What the prompt service would ask the reservation service for.</summary>
    public ReserveRequest Request(string storeId, string invoiceId, string asset = "USDT", string networkId = "tron",
        decimal? amount = null, ExchangePayAssetConfig? config = null, decimal tolerance = 0m)
    {
        var known = Invoices.GetAsync(invoiceId).Result ?? OpenInvoice(storeId, invoiceId, asset);
        var decimals = Assets.Catalog.Find(asset)?.ExactDecimals ?? 2;
        return new ReserveRequest
        {
            StoreId = storeId,
            InvoiceId = invoiceId,
            PaymentMethodId = ExchangePayAssets.IdOf(asset),
            Asset = asset,
            NetworkId = networkId,
            InvoiceExpiresAt = known.ExpiresAt,
            MonitoringUntil = known.MonitoringUntil,
            TolerancePercent = tolerance,
            Config = config,
            AmountForSlot = amount is { } value ? slot => value + slot * SlotAllocator.Unit(decimals) : null
        };
    }

    public async Task<ReservationData> ReserveAsync(string storeId, string invoiceId, string asset = "USDT", string networkId = "tron",
        decimal? amount = null)
    {
        var result = await Reservations.ReserveAsync(Request(storeId, invoiceId, asset, networkId, amount));
        Assert.True(result.Ok, $"Expected a reservation, got {result.Outcome}");
        return result.Reservation!;
    }

    // ---- Deposits ------------------------------------------------------------------------------

    /// <summary>A deposit the exchange reports with the current time.</summary>
    public DepositRecord Deposit(string id, decimal amount, string asset = "USDT", string? networkId = "tron",
        DepositState state = DepositState.Settled, DateTimeOffset? timestamp = null, string? txId = null) => new()
    {
        DepositId = id,
        Asset = asset,
        Chain = networkId?.ToUpperInvariant(),
        NetworkId = networkId,
        Amount = amount,
        State = state,
        RawStatus = state.ToString().ToLowerInvariant(),
        TxId = txId ?? "tx-" + id,
        Timestamp = timestamp ?? Now
    };

    /// <summary>One pass of the watcher: every read that is due, awaited.</summary>
    public Task<int> WatchAsync() => Watcher.RunOnceAsync();

    public async Task<List<DepositData>> AllDepositsAsync()
    {
        await using var db = Database.CreateContext();
        return await db.Deposits.AsNoTracking().OrderBy(d => d.FirstSeen).ThenBy(d => d.DepositId).ToListAsync();
    }

    public async Task<DepositData> DepositAsync(string exchangeDepositId)
    {
        await using var db = Database.CreateContext();
        return await db.Deposits.AsNoTracking().SingleAsync(d => d.DepositId == exchangeDepositId);
    }

    public async Task<List<ReservationData>> AllReservationsAsync()
    {
        await using var db = Database.CreateContext();
        return await db.Reservations.AsNoTracking().OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync();
    }

    public async Task<AccountData> AccountRowAsync(string accountId)
    {
        await using var db = Database.CreateContext();
        return await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == accountId);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var fork in _forks)
            await fork.DisposeAsync();
        await Services.DisposeAsync();
    }
}
