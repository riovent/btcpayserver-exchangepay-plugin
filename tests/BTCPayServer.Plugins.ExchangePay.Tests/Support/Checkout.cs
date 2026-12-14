using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// The plugin on BTCPay Server's own invoices, payments and stores: the tables of BTCPay Server are created
/// in the test database, its repositories are the real ones, and an invoice is created and a method opened
/// with the steps BTCPay Server itself takes. Only the exchanges are pretended, and the clock is the test's.
/// </summary>
internal sealed class Checkout : IAsyncDisposable
{
    private readonly List<object> _events = [];
    private readonly List<Checkout> _forks = [];
    private readonly List<InvoiceWatcher> _invoiceWatchers = [];

    private Checkout(TestHost host)
    {
        Host = host;
        Events.SubscribeAny<object>(evt =>
        {
            lock (_events)
                _events.Add(evt);
        });
    }

    public TestHost Host { get; }
    public InvoiceRepository Invoices => Host.Get<InvoiceRepository>();
    public StoreRepository Stores => Host.Get<StoreRepository>();
    public EventAggregator Events => Host.Get<EventAggregator>();
    public PaymentMethodHandlerDictionary Handlers => Host.Get<PaymentMethodHandlerDictionary>();
    public ExchangePayPromptService Prompts => Host.Get<ExchangePayPromptService>();
    public ApplicationDbContextFactory BTCPayDatabase => Host.Get<ApplicationDbContextFactory>();

    /// <summary>Everything published on BTCPay Server's event bus since the host was made.</summary>
    public IReadOnlyList<object> Published
    {
        get
        {
            lock (_events)
                return _events.ToArray();
        }
    }

    public IReadOnlyList<T> PublishedOf<T>() => Published.OfType<T>().ToArray();

    /// <param name="configure">Registers more services, or other ones in place of those registered here.</param>
    public static async Task<Checkout> CreateAsync(TestDatabase database, string? extraAssets = null,
        Action<IServiceCollection>? configure = null)
    {
        var host = await TestHost.CreateAsync(database, extraAssets, services =>
        {
            services.AddSingleton(new ApplicationDbContextFactory(
                Options.Create(new DatabaseOptions { ConnectionString = database.ConnectionString }), NullLoggerFactory.Instance));
            services.AddSingleton(new Logs());
            services.AddSingleton<EventAggregator>();
            services.AddSingleton<InvoiceRepository>();
            services.AddSingleton(provider => new StoreRepository(provider.GetRequiredService<ApplicationDbContextFactory>(),
                new JsonSerializerSettings(), provider.GetRequiredService<EventAggregator>(), null!));
            services.AddSingleton<PaymentMethodHandlerDictionary>();
            services.AddSingleton<PaymentService>();

            // The plugin's side, registered the way the plugin registers it.
            services.AddSingleton<ExchangePayPromptService>();
            foreach (var asset in ExchangePayAssets.FromConfiguration(extraAssets).All)
            {
                services.AddSingleton(provider => (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(
                    provider, typeof(ExchangePayPaymentMethodHandler), asset));
            }
            services.AddSingleton<IPaymentRecorder, BTCPayPaymentRecorder>();
            services.AddSingleton<IInvoiceLookup, BTCPayInvoiceLookup>();
            services.AddSingleton<IStoreGateway, BTCPayStoreGateway>();
            services.AddSingleton<InvoiceEventListener>();
            configure?.Invoke(services);
        });
        var checkout = new Checkout(host);
        await using var db = checkout.BTCPayDatabase.CreateContext();
        await db.Database.MigrateAsync();
        return checkout;
    }

    /// <summary>
    /// A second server process on the same database: the plugin's services and BTCPay Server's, each with
    /// in-memory state of its own, and its own event bus.
    /// </summary>
    public Checkout Fork()
    {
        var fork = new Checkout(Host.Fork());
        _forks.Add(fork);
        return fork;
    }

    /// <summary>
    /// Sets the test's clock to the real time. BTCPay Server's watcher of invoices goes by the real clock,
    /// so an invoice it is to find open has to be created after this.
    /// </summary>
    public void UseRealClock()
    {
        var now = DateTimeOffset.UtcNow;
        Host.Time.Now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
    }

    /// <summary>
    /// Starts BTCPay Server's own watcher of invoices in this process: what decides an invoice's state from
    /// its payments, and only when an event tells it to look. It has nobody to notify here, which matters
    /// only after it stored the state.
    /// </summary>
    public async Task StartInvoiceWatcherAsync()
    {
        var watcher = new InvoiceWatcher(Invoices, Events, null!, null!, Host.Get<PaymentService>(), Handlers, Host.Get<Logs>());
        await watcher.StartAsync(CancellationToken.None);
        _invoiceWatchers.Add(watcher);
    }

    /// <summary>The invoice once BTCPay Server gave it the state, or as it stands when the time is over.</summary>
    public async Task<InvoiceEntity> WaitForStatusAsync(string invoiceId, InvoiceStatus status, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var invoice = await InvoiceAsync(invoiceId);
            if (invoice.Status == status || DateTime.UtcNow >= until)
                return invoice;
            await Task.Delay(50);
        }
    }

    public ExchangePayPaymentMethodHandler Handler(string asset = "USDT") =>
        (ExchangePayPaymentMethodHandler)Handlers[ExchangePayAssets.GetPaymentMethodId(asset)];

    public static PaymentMethodId Id(string asset = "USDT") => ExchangePayAssets.GetPaymentMethodId(asset);

    /// <summary>A store of BTCPay Server that takes the given assets through the plugin.</summary>
    public async Task<StoreData> AddStoreAsync(string storeId, string[]? assets = null, Action<StoreBlob>? change = null,
        ExchangePayAssetConfig? config = null)
    {
        var store = new StoreData { Id = storeId, StoreName = "Test store " + storeId };
        var blob = store.GetStoreBlob();
        blob.DefaultCurrency = "USD";
        change?.Invoke(blob);
        store.SetStoreBlob(blob);
        foreach (var asset in assets ?? ["USDT"])
            store.SetPaymentMethodConfig(Id(asset), (config ?? new ExchangePayAssetConfig()).ToJson());
        await using var db = BTCPayDatabase.CreateContext();
        db.Stores.Add(store);
        await db.SaveChangesAsync();
        return store;
    }

    public async Task SaveStoreAsync(StoreData store)
    {
        await using var db = BTCPayDatabase.CreateContext();
        db.Stores.Update(store);
        await db.SaveChangesAsync();
    }

    /// <summary>What creating an invoice left behind.</summary>
    public sealed record Created(InvoiceEntity Invoice, InvoiceCreationContext Context, InvoiceLogs Logs)
    {
        public string Id => Invoice.Id;
        public PaymentMethodContext.ContextStatus StatusOf(string asset = "USDT") => Context.PaymentMethodContexts[Checkout.Id(asset)].Status;
        public string LogText => string.Join("\n", Logs.ToList().Select(l => l.Log));
    }

    /// <summary>
    /// Creates an invoice with the steps BTCPay Server takes: every handler is asked before the rates are
    /// fetched, the rates are fixed, the prompts are made, the invoice is saved. One unit of every asset is
    /// worth one unit of the invoice's currency unless <paramref name="rates"/> says otherwise.
    /// </summary>
    public async Task<Created> CreateInvoiceAsync(StoreData store, decimal price = 100m, string currency = "USD",
        InvoiceType type = InvoiceType.Standard, IReadOnlyDictionary<string, decimal>? rates = null)
    {
        var blob = store.GetStoreBlob();
        var entity = Invoices.CreateNewInvoice(store.Id);
        entity.InvoiceTime = Host.Now;
        entity.ExpirationTime = Host.Now.AddMinutes(15);
        entity.MonitoringExpiration = entity.ExpirationTime.AddHours(24);
        entity.Currency = currency;
        entity.Price = price;
        entity.Type = type;
        entity.ServerUrl = Pages.Root;
        entity.PaymentTolerance = blob.PaymentTolerance;
        entity.LazyPaymentMethods = blob.LazyPaymentMethods;
        entity.Status = InvoiceStatus.New;
        entity.UpdateTotals();

        var logs = new InvoiceLogs();
        var context = new InvoiceCreationContext(store, blob, entity, logs, Handlers, null, Invoices);
        context.SetLazyActivation(entity.LazyPaymentMethods);
        await context.BeforeFetchingRates();
        foreach (var pair in context.GetCurrenciesToFetch())
            entity.AddRate(pair, rates is not null && rates.TryGetValue(pair.Left, out var rate) ? rate : 1m);
        await context.CreatePaymentPrompts();
        var usable = context.PaymentMethodContexts.Values
            .Where(c => c.Status is PaymentMethodContext.ContextStatus.WaitingForActivation or PaymentMethodContext.ContextStatus.Created)
            .ToList();
        entity.SetPaymentPrompts(new PaymentPromptDictionary(usable.Select(c => c.Prompt)));
        await Invoices.CreateInvoiceAsync(context);
        await context.ActivatingPaymentPrompt();
        await Invoices.AddInvoiceLogs(entity.Id, logs);
        return new Created(entity, context, logs);
    }

    /// <summary>The outcome of opening a payment method, with what BTCPay Server writes into the invoice's log about it.</summary>
    public sealed record Opening(bool Ok, string Log);

    /// <summary>
    /// What BTCPay Server does when the payer opens a payment method that was not prepared yet: the steps of
    /// its <c>InvoiceActivator</c>, one by one. The log lines are handed back, because BTCPay Server stores
    /// them in the background and a test would have to wait for that.
    /// </summary>
    public async Task<Opening> OpenAsync(string invoiceId, string asset = "USDT")
    {
        var paymentMethodId = Id(asset);
        var invoice = await Invoices.GetInvoice(invoiceId);
        if (invoice?.GetInvoiceState().Status is not InvoiceStatus.New || await Stores.FindStore(invoice.StoreId) is not { } store)
            return new Opening(false, "");
        var prompt = invoice.GetPaymentPrompt(paymentMethodId);
        if (prompt is null || prompt.Activated || !Handlers.TryGetValue(paymentMethodId, out var handler))
            return new Opening(false, "");
        var logs = new InvoiceLogs();
        var context = new PaymentMethodContext(store, store.GetStoreBlob(), store.GetPaymentMethodConfig(paymentMethodId)!, handler, invoice, logs, Invoices);
        context.Logs.Write("Activating", InvoiceEventData.EventSeverity.Info);
        var ok = false;
        try
        {
            await context.BeforeFetchingRates();
            await context.CreatePaymentPrompt();
            if (context.Status == PaymentMethodContext.ContextStatus.Created)
            {
                await Invoices.NewPaymentPrompt(invoice.Id, context);
                await context.ActivatingPaymentPrompt();
                Events.Publish(new InvoicePaymentMethodActivated(paymentMethodId, invoice));
                Events.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
                ok = true;
            }
        }
        catch (Exception ex)
        {
            logs.Write($"{paymentMethodId}: Unexpected exception ({ex})", InvoiceEventData.EventSeverity.Error);
        }
        await Invoices.AddInvoiceLogs(invoice.Id, logs);
        return new Opening(ok, string.Join("\n", logs.ToList().Select(l => l.Log)));
    }

    public async Task<bool> ActivateAsync(string invoiceId, string asset = "USDT") => (await OpenAsync(invoiceId, asset)).Ok;

    public Task<SelectNetworkResult> PickAsync(string invoiceId, string? network, string asset = "USDT") =>
        Prompts.SelectNetworkAsync(invoiceId, ExchangePayAssets.IdOf(asset), network);

    public async Task<InvoiceEntity> InvoiceAsync(string invoiceId) =>
        await Invoices.GetInvoice(invoiceId) ?? throw new InvalidOperationException("Unknown invoice " + invoiceId);

    public async Task<PaymentPrompt> PromptAsync(string invoiceId, string asset = "USDT") =>
        (await InvoiceAsync(invoiceId)).GetPaymentPrompt(Id(asset)) ?? throw new InvalidOperationException("The invoice has no such prompt");

    public async Task<ExchangePayPromptDetails> DetailsAsync(string invoiceId, string asset = "USDT") =>
        ExchangePayJson.ParsePromptDetails((await PromptAsync(invoiceId, asset)).Details);

    public async Task SetStatusAsync(string invoiceId, InvoiceStatus status)
    {
        await using var db = BTCPayDatabase.CreateContext();
        var row = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        var entity = row.GetBlob();
        entity.Status = status;
        row.Status = status.ToString();
        row.SetBlob(entity);
        await db.SaveChangesAsync();
    }

    public async Task<string> InvoiceLogTextAsync(string invoiceId) =>
        string.Join("\n", (await Invoices.GetInvoiceLogs(invoiceId)).Select(l => l.Message));

    private async Task StopInvoiceWatchersAsync()
    {
        foreach (var fork in _forks)
            await fork.StopInvoiceWatchersAsync();
        foreach (var watcher in _invoiceWatchers)
            await watcher.StopAsync(CancellationToken.None);
        _invoiceWatchers.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopInvoiceWatchersAsync();
        // Disposes the hosts of the forks with it.
        await Host.DisposeAsync();
    }
}
