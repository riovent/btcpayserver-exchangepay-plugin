using System.Text.Json.Nodes;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Payouts;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PayoutData = BTCPayServer.Data.PayoutData;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// A BTCPay Server database with the plugin on it, for the removal. Stores are saved through BTCPay
/// Server's own repository with its settings behind it, payouts are cancelled by its own service of pull
/// payments, invoices are settled by its own watcher. The database is the test's alone, because the
/// removal goes through every store and every invoice it finds, and in the end drops the plugin's tables.
/// </summary>
internal sealed class RemovalServer : IAsyncDisposable
{
    private RemovalServer(TestDatabase database, Checkout checkout)
    {
        Database = database;
        Checkout = checkout;
    }

    private static readonly PaymentMethodId Usdt = Checkout.Id("USDT");
    private static readonly PaymentMethodId OnChain = PaymentMethodId.Parse("BTC-CHAIN");

    public TestDatabase Database { get; }
    public Checkout Checkout { get; }
    public TestHost Host => Checkout.Host;
    public StoreRepository Stores => Checkout.Stores;
    public IBTCPayRemoval BTCPay => Host.Get<IBTCPayRemoval>();
    public FakePluginUninstall Uninstall { get; } = new();

    public static async Task<RemovalServer> StartAsync()
    {
        var database = new TestDatabase();
        await database.InitializeAsync();
        var checkout = await Checkout.CreateAsync(database, configure: services =>
        {
            services.AddMemoryCache();
            services.AddSingleton<SettingsRepository>();
            services.AddSingleton(provider => new StoreRepository(
                provider.GetRequiredService<ApplicationDbContextFactory>(), new JsonSerializerSettings(),
                provider.GetRequiredService<EventAggregator>(), provider.GetRequiredService<SettingsRepository>()));
            // Cancelling a payout needs the database, the event bus and the list of payout handlers, which
            // is empty here as it is on a server whose plugin offers no payouts. Nothing else is asked for.
            services.AddSingleton(provider => new PullPaymentHostedService(
                provider.GetRequiredService<ApplicationDbContextFactory>(), null!, provider.GetRequiredService<EventAggregator>(),
                null!, new PayoutMethodHandlerDictionary([]), null!, null!, null!,
                NullLogger<PullPaymentHostedService>.Instance, provider.GetRequiredService<Logs>(), null!, null!,
                provider.GetRequiredService<InvoiceRepository>()));
            services.AddSingleton<IBTCPayRemoval, BTCPayRemoval>();
        });
        // An invoice BTCPay Server's watcher is to settle has to be created on the real clock.
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        await checkout.Host.Get<PullPaymentHostedService>().StartAsync(CancellationToken.None);
        return new RemovalServer(database, checkout);
    }

    /// <summary>The whole removal over BTCPay Server's real tables; only the uninstall is pretended.</summary>
    public PluginRemoval Removal() =>
        new(Host.Get<RemovalState>(), [], BTCPay, Uninstall, Database.Factory, Host.Logs.For<PluginRemoval>());

    public static PaymentMethodCriteria Limit(PaymentMethodId method, decimal value) =>
        new() { PaymentMethod = method, Above = true, Value = new CurrencyValue { Currency = "USD", Value = value } };

    /// <summary>A store that takes two assets through the plugin and names the plugin wherever a store can.</summary>
    public async Task<StoreData> AddStoreWithThePluginAsync(string id)
    {
        var store = await Checkout.AddStoreAsync(id, ["USDT", "USDC"], blob =>
        {
            blob.Spread = 0.03m;
            blob.PaymentMethodCriteria = [Limit(Usdt, 5m), Limit(OnChain, 900m)];
            blob.GetOrCreateRateSettings(false).PreferredExchange = ExchangePayRates.CombinedId;
        });
        store.SetPaymentMethodConfig(OnChain, new JObject { ["accountDerivation"] = "xpub-of-the-store" });
        store.SetDefaultPaymentId(Usdt);
        await Checkout.SaveStoreAsync(store);
        return store;
    }

    /// <summary>
    /// Everything the plugin can leave in BTCPay Server's tables, beside rows that never knew it: stores
    /// with and without it, the settings new stores start with, invoices nobody opened, an open one, paid
    /// ones, and payouts in every state.
    /// </summary>
    public async Task<Seeded> SeedAsync()
    {
        var with = await AddStoreWithThePluginAsync("store-with");
        var only = await Checkout.AddStoreAsync("store-only", ["USDT"], blob =>
        {
            blob.PaymentMethodCriteria = [Limit(Usdt, 5m)];
#pragma warning disable CS0618 // The list is what old stores still carry.
            blob.ExcludedPaymentMethods = [Checkout.Id("USDC").ToString(), "BTC-LN"];
#pragma warning restore CS0618
            // One exchange's own source, written in capitals as a hand might have written it.
            blob.GetOrCreateRateSettings(true).PreferredExchange = ExchangePayRates.SourceId(ExchangePayRates.Sources[0].Id).ToUpperInvariant();
        });
        only.SetDefaultPaymentId(Usdt);
        await Checkout.SaveStoreAsync(only);
        var without = await Checkout.AddStoreAsync("store-without", [], blob => blob.GetOrCreateRateSettings(false).PreferredExchange = "kraken");
        without.SetPaymentMethodConfig(OnChain, new JObject { ["accountDerivation"] = "xpub-of-another" });
        without.SetDefaultPaymentId(OnChain);
        await Checkout.SaveStoreAsync(without);
        await Checkout.AddStoreAsync("store-scripted", [], blob =>
        {
            var rates = blob.GetOrCreateRateSettings(false);
            rates.RateScripting = true;
            rates.RateScript = $"X_USD = {ExchangePayRates.CombinedId}(X_USD);";
        });

        var template = new StoreData { StoreName = "A new shop", StoreWebsite = "https://shop.example" };
        var settings = template.GetStoreBlob();
        settings.DefaultCurrency = "EUR";
        settings.PaymentMethodCriteria = [Limit(Checkout.Id("USDC"), 5m), Limit(OnChain, 900m)];
        settings.GetOrCreateRateSettings(true).PreferredExchange = ExchangePayRates.CombinedId;
        template.SetStoreBlob(settings);
        template.SetDefaultPaymentId(Usdt);
        await Stores.SetDefaultStoreTemplate(template);

        // An account that received a payment keeps its address for that invoice: each one gets its own.
        var paid = await PaidInvoiceAsync(with, await Host.AddAccountAsync(with.Id), "dep-1", 40m);
        var beside = await PaidInvoiceAsync(with, await Host.AddAccountAsync(with.Id), "dep-2", 30m);
        await Database.ExecuteAsync(
            "UPDATE \"Invoices\" SET \"Blob2\" = jsonb_set(\"Blob2\", '{prompts,BTC-CHAIN}', "
            + "'{\"currency\": \"BTC\", \"divisibility\": 8, \"inactive\": true}') WHERE \"Id\" = '" + beside.Id + "'");
        await Host.AddAccountAsync(with.Id);
        var open = await OpenInvoiceAsync(with, 25m);
        var unopened = await Checkout.CreateInvoiceAsync(with, 15m);
        var foreign = await Checkout.CreateInvoiceAsync(without, 10m);

        var ours = PayoutNetworks.PayoutMethodIdOf("USDT");
        await AddPayoutsAsync(with.Id, PayoutState.AwaitingApproval, ours, "ours-to-approve");
        await AddPayoutsAsync(with.Id, PayoutState.AwaitingPayment, ours, "ours-to-pay");
        await AddPayoutsAsync(with.Id, PayoutState.InProgress, ours, "ours-in-progress");
        await AddPayoutsAsync(with.Id, PayoutState.Completed, ours, "ours-paid");
        await AddPayoutsAsync(with.Id, PayoutState.Cancelled, ours, "ours-cancelled");
        await AddPayoutsAsync(without.Id, PayoutState.AwaitingPayment, OnChain.ToString(), "theirs-to-pay");
        return new Seeded(paid.Id, beside.Id, open.Id, unopened.Id, foreign.Id);
    }

    /// <summary>The invoices of <see cref="SeedAsync"/>: paid through the plugin, paid beside another method's prompt, open, never opened, and of a store without the plugin.</summary>
    public sealed record Seeded(string Paid, string PaidBeside, string Open, string Unopened, string Foreign);

    /// <summary>An invoice of the store that was paid in full through the plugin and that BTCPay Server settled.</summary>
    public async Task<Checkout.Created> PaidInvoiceAsync(StoreData store, TestAccount account, string depositId, decimal price = 40m)
    {
        var created = await OpenInvoiceAsync(store, price);
        Host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(Host.Deposit(depositId, price));
        await Host.WatchAsync();
        var invoice = await Checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        return created;
    }

    /// <summary>An invoice whose payer opened the plugin's method and picked a network: it shows an address to pay to.</summary>
    public async Task<Checkout.Created> OpenInvoiceAsync(StoreData store, decimal price = 40m)
    {
        var created = await Checkout.CreateInvoiceAsync(store, price);
        Assert.True(await Checkout.ActivateAsync(created.Id), await Checkout.InvoiceLogTextAsync(created.Id));
        var picked = await Checkout.PickAsync(created.Id, "tron");
        Assert.True(picked.Ok, picked.Message);
        return created;
    }

    public async Task AddPayoutsAsync(string storeId, PayoutState state, string payoutMethodId, params string[] ids)
    {
        await using var db = Checkout.BTCPayDatabase.CreateContext();
        db.Payouts.AddRange(ids.Select(id => new PayoutData
        {
            Id = id,
            Date = Host.Now,
            StoreDataId = storeId,
            Currency = "USDT",
            Amount = 10m,
            OriginalCurrency = "USD",
            OriginalAmount = 10m,
            State = state,
            PayoutMethodId = payoutMethodId,
            Blob = "{\"Destination\": \"tron:TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLSE\"}",
            Proof = state is PayoutState.Completed or PayoutState.InProgress ? "{\"rowId\": \"row-of-" + id + "\"}" : null
        }));
        await db.SaveChangesAsync();
    }

    public async Task<PayoutState> PayoutStateAsync(string id)
    {
        await using var db = Checkout.BTCPayDatabase.CreateContext();
        return (await db.Payouts.FindAsync(id))!.State;
    }

    /// <summary>The blob of an invoice as it is stored.</summary>
    public async Task<JsonObject> StoredInvoiceAsync(string invoiceId) =>
        JsonNode.Parse(await Database.ScalarAsync<string>($"SELECT \"Blob2\"::text FROM \"Invoices\" WHERE \"Id\" = '{invoiceId}'"))!.AsObject();

    /// <summary>
    /// What changes with every write of a row of BTCPay Server and with nothing else: two reads that give
    /// the same say that nobody wrote the row in between.
    /// </summary>
    public Task<string> VersionAsync(string table, string id) =>
        Database.ScalarAsync<string>($"SELECT xmin::text || '/' || ctid::text FROM \"{table}\" WHERE \"Id\" = '{id}'");

    public async ValueTask DisposeAsync()
    {
        await Host.Get<PullPaymentHostedService>().StopAsync(CancellationToken.None);
        await Checkout.DisposeAsync();
        await Database.DisposeAsync();
    }
}
