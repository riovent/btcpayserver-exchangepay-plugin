using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Services.Rates;
using ExchangePay.Core.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BTCPayServer.Plugins.ExchangePay;

public class ExchangePayPlugin : BaseBTCPayServerPlugin
{
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.5.0" }
    ];

    public override void Execute(IServiceCollection services)
    {
        // The assets decide which payment methods exist, and BTCPay Server learns its payment methods while
        // the services are registered, so the setting has to be read from the start-up configuration.
        var configuration = (services as PluginServiceCollection)?.BootstrapServices.GetService<IConfiguration>();
        var assets = ExchangePayAssets.FromConfiguration(ReadAssetsSetting(configuration), ExchangePayAssets.ReadFiatCodes());

#if DEBUG
        // Before the plugin's own services, so that these stay out where the stand-in takes their place.
        StandInExchange.Register(services, ReadSetting(configuration, StandInExchange.ConfigKey));
#endif
        services.AddPluginDbContext<ExchangePayDbContext>();
        AddServices(services, assets);
        AddBTCPayAdapters(services);
        AddPaymentMethods(services, assets);
        AddPayoutMethods(services, assets);
        AddToServerPages(services);
        AddBackgroundWork(services);
        AddRates(services, assets);

        base.Execute(services);
    }

    /// <summary>
    /// The extra assets, under any of the spellings the setting can arrive with: the key itself (command
    /// line and settings file) or the form an environment variable takes once its prefix is cut off.
    /// </summary>
    internal static string? ReadAssetsSetting(IConfiguration? configuration) =>
        ReadSetting(configuration, ExchangePayConstants.AssetsConfigKey);

    /// <summary>A start-up setting of the plugin under any of those spellings; null when it is not set.</summary>
    internal static string? ReadSetting(IConfiguration? configuration, string key)
    {
        if (configuration is null)
            return null;
        string[] spellings = [key, key.Replace('-', '_'), key.Replace("-", string.Empty)];
        return spellings.Select(s => configuration[s]).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }

    /// <summary>The plugin's own services: everything that needs only the plugin database and the exchanges.</summary>
    internal static void AddServices(IServiceCollection services, ExchangePayAssets assets)
    {
        services.TryAddSingleton(TimeProvider.System);
        ExchangeClientFactory.AddHttpClient(services);
        TickerCache.AddHttpClient(services);

        services.AddSingleton(assets);
        services.AddSingleton<RemovalState>();
        services.AddSingleton<SecretProtector>();
        services.TryAddSingleton<IExchangeClientFactory, ExchangeClientFactory>();
        services.AddSingleton<ExchangeClientProvider>();
        services.AddSingleton<AccountMarks>();
        services.AddSingleton<AccountCatalogues>();
        services.AddSingleton<CatalogueReader>();
        services.AddSingleton<AccountService>();
        services.AddSingleton<StoreSettingsService>();
        services.AddSingleton<StoreChanges>();
        services.AddSingleton<StoreNames>();
        services.AddSingleton<AddressCacheService>();
        services.AddSingleton<SettlementLedger>();
        services.AddSingleton<DepositLocks>();
        services.AddSingleton<DepositService>();
        services.AddSingleton<DepositQueries>();
        services.AddSingleton<DepositDecisions>();
        services.AddSingleton<DepositReader>();
        services.AddSingleton<IAccountHistoryReader>(provider => provider.GetRequiredService<DepositReader>());
        services.AddSingleton<CreditedSince>();
        services.AddSingleton<ReservationService>();
        services.AddSingleton<WebhookService>();
        services.AddSingleton<WebhookRateLimit>();
        services.AddSingleton<CheckoutRateLimit>();
        services.AddSingleton<StoreRateCheck>();

        services.AddSingleton<PushState>();
        services.TryAddSingleton<IPushClientFactory, PushClientFactory>();
        services.AddSingleton(provider =>
        {
            var watcher = ActivatorUtilities.CreateInstance<DepositWatcher>(provider);
            // A key that was just corrected must be tried at once, not when an old backoff runs out.
            provider.GetRequiredService<AccountService>().Changed += _ => watcher.ResetBackoff();
            return watcher;
        });
        // What a service asks of the two workers above it gets through a narrow interface of its own.
        services.AddSingleton<IDepositReadRequests>(provider => provider.GetRequiredService<DepositWatcher>());
        services.AddSingleton<PushHub>();
        services.AddSingleton<IPushConnections>(provider => provider.GetRequiredService<PushHub>());
        services.AddSingleton<OverviewService>();
        services.AddSingleton<SettlementOverview>();
        services.AddSingleton<PayoutPages>();
        services.AddSingleton<GiftCardPages>();
        services.AddSingleton<StoreDashboard>();
        services.AddSingleton<WalletsMenu>();
        services.AddSingleton<CatalogueRefresher>();
        // What a page asks of the worker above it gets through a narrow interface of its own.
        services.AddSingleton<IBackgroundCatalogueReads>(provider => provider.GetRequiredService<CatalogueRefresher>());
        services.AddSingleton<ReservationReleaser>();
        services.AddSingleton<ReservationReconciler>();
        services.AddSingleton<SettlementSweep>();
        services.AddSingleton<SettlementClock>();
        services.AddSingleton<PayoutLateResults>();
        services.AddSingleton<MoneyRequests>();
        services.TryAddSingleton<TickerCache>();
        services.TryAddSingleton<ISettlementPrices, TickerPrices>();
        services.AddSingleton<SettlementSignal>();
        services.AddSingleton<SettlementBooking>();
        services.AddSingleton<SettlementForwarding>();
        services.AddSingleton<SettlementArrivals>();
        services.AddSingleton<SettlementPlanner>();
        services.AddSingleton<SettlementRuns>();
        services.AddSingleton<PayoutPlanner>();
        services.AddSingleton<PayoutWithdrawals>();
        services.AddSingleton<SettlementWorker>();
        services.AddSingleton<SettlementChecks>();
        services.AddSingleton<SettlementDecisions>();
        services.AddSingleton<SettlementHourlyCheck>();
        services.AddSingleton<PayoutOffers>();
        services.AddSingleton<GiftCardPayments>();
        services.AddSingleton<GiftCardLookups>();
    }

    /// <summary>The places where the plugin's services reach into BTCPay Server's invoices, payments, stores and rates.</summary>
    private static void AddBTCPayAdapters(IServiceCollection services)
    {
        services.TryAddSingleton<IPaymentRecorder, BTCPayPaymentRecorder>();
        services.TryAddSingleton<IInvoiceLookup, BTCPayInvoiceLookup>();
        services.TryAddSingleton<IStoreGateway, BTCPayStoreGateway>();
        services.TryAddSingleton<IStoreRates, BTCPayStoreRates>();
        services.TryAddSingleton<IPayoutGateway, BTCPayPayoutGateway>();
        services.TryAddSingleton<IBTCPayRemoval, BTCPayRemoval>();
        services.TryAddSingleton<IPluginUninstall, BTCPayPluginUninstall>();
        services.AddSingleton<PluginRemoval>();
    }

    private static void AddPaymentMethods(IServiceCollection services, ExchangePayAssets assets)
    {
        services.AddSingleton<ExchangePayPromptService>();
        foreach (var asset in assets.All)
        {
            services.AddSingleton(provider => (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(
                provider, typeof(ExchangePayPaymentMethodHandler), asset));
            services.AddSingleton(provider => (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(
                provider, typeof(ExchangePayCheckoutModelExtension), asset));
            services.AddDefaultPrettyName(ExchangePayAssets.GetPaymentMethodId(asset.Code), asset.Code);
        }

        services.AddUIExtension("checkout-end", ExchangePayConstants.CheckoutPartial);
        services.AddUIExtension("store-invoices-payments", ExchangePayConstants.PaymentDataPartial);
        services.AddUIExtension("store-integrations-nav", ExchangePayConstants.StoreNavPartial);
        services.AddUIExtension("store-wallets-nav", ExchangePayConstants.StoreWalletsNavPartial);
    }

    /// <summary>
    /// What the plugin adds to BTCPay Server's own pages beside its menu entry: its reports on the page
    /// "Reports", its box on a store's dashboard, and its pages in the search at the top of every page.
    /// Each is built once and answers from the plugin's tables. Each runs inside a page that is not the
    /// plugin's, so none lets an exception out: BTCPay Server would take it as the plugin's crash.
    /// </summary>
    private static void AddToServerPages(IServiceCollection services)
    {
        services.AddReportProvider<DepositsReport>();
        services.AddReportProvider<SettlementRunsReport>();
        services.AddReportProvider<PayoutWithdrawalsReport>();

        // The dashboard has the box only for a store with a wallet or a Lightning node; every other
        // store is shown a list of what to set up, and the plugin's line is in it.
        services.AddUIExtension("dashboard", ExchangePayConstants.DashboardBoxPartial);
        services.AddUIExtension("dashboard-setup-guide-payment", ExchangePayConstants.DashboardSetupLinePartial);

        services.AddSearchResultItemProvider<PageSearch>();
    }

    /// <summary>
    /// One payout handler per asset whose code fits a payout method id. When the
    /// network object BTCPay needs cannot be built, none is registered and the start-up report says why.
    /// </summary>
    internal static void AddPayoutMethods(IServiceCollection services, ExchangePayAssets assets)
    {
        var failure = PayoutNetworks.Check();
        services.AddSingleton(new PayoutSupport(failure));
        if (failure is not null)
            return;
        foreach (var asset in assets.All.Where(PayoutNetworks.Fits))
        {
            var network = PayoutNetworks.Create(asset);
            services.AddSingleton<IPayoutHandler>(provider => new ExchangePayPayoutHandler(asset, network,
                provider.GetRequiredService<PayoutOffers>(), provider.GetRequiredService<IPayoutGateway>(),
                provider.GetService<IOptions<BTCPayServerOptions>>()?.Value.RootPath,
                provider.GetService<IHttpContextAccessor>()));
        }
    }

    private static void AddBackgroundWork(IServiceCollection services)
    {
        AddWorker<DepositWatcher>(services);
        AddWorker<PushHub>(services);
        AddWorker<CatalogueRefresher>(services);
        services.AddSingleton<InvoiceEventListener>();
        AddWorker<InvoiceEventListener>(services);
        services.AddScheduledTask<ReservationReleaser>(ReservationReleaser.Interval);
        services.AddScheduledTask<SettlementSweep>(SettlementSweep.Interval);
        // Always registered; it does nothing while no store has settlement switched on.
        AddWorker<SettlementWorker>(services);
        // On a loop of its own: it waits for exchanges, which the server's loops of periodic tasks must not.
        AddWorker<SettlementHourlyCheck>(services);
        AddWorker<PayoutOffers>(services);
        // On a loop of its own as well: a lookup asks the exchange that redeemed, or did not.
        AddWorker<GiftCardLookups>(services);
        services.AddStartupTask<ReconcileStartupTask>();
        services.AddStartupTask<StartupReport>();
    }

    /// <summary>
    /// A worker that runs for as long as the server does. The server starts and stops it; the removal of
    /// the plugin's data stops it earlier, and finds it through the second registration.
    /// </summary>
    private static void AddWorker<T>(IServiceCollection services) where T : class, IHostedService
    {
        services.AddHostedService(provider => provider.GetRequiredService<T>());
        services.AddSingleton(provider => new PluginWorker(typeof(T).Name, provider.GetRequiredService<T>().StopAsync));
    }

    internal static void AddRates(IServiceCollection services, ExchangePayAssets assets)
    {
        services.TryAddSingleton<TickerCache>();
        foreach (var source in ExchangePayRates.Sources)
        {
            services.AddSingleton<IRateProvider>(provider =>
                new ExchangeRateProvider(source, provider.GetRequiredService<TickerCache>()));
        }
        services.AddSingleton<IRateProvider>(provider => new CombinedRateProvider(
            ExchangePayRates.Sources,
            provider.GetRequiredService<TickerCache>(),
            provider.GetRequiredService<ILogger<CombinedRateProvider>>(),
            provider.GetService<IOptions<BTCPayServerOptions>>()?.Value.RootPath));

        // Only the rules registered before this plugin can be seen here. A plugin loaded later that prices
        // one of the assets itself still wins, because its rules come earlier in the combined script.
        var (plan, rules) = ExchangePayDefaultRules.Register(
            ExchangePayDefaultRules.Build(assets.All, ExchangePayDefaultRules.RegisteredScripts(services)));
        services.AddSingleton(plan);
        if (rules is not null)
            services.AddSingleton<DefaultRules>(rules);
        // Asked when a page is opened: by then every plugin has registered its rules.
        services.AddSingleton(provider => new ExchangePayDefaultRules.Others(provider.GetServices<DefaultRules>(), rules));

        // BTCPay keeps the first registration of a code, so an asset it knows already (ETH...) is unchanged.
        services.AddCurrencyData(assets.All.Select(ToCurrencyData).ToArray());
    }

    private static CurrencyData ToCurrencyData(AssetDefinition asset) => new()
    {
        Code = asset.Code,
        Name = asset.Name,
        Divisibility = asset.Decimals,
        Symbol = null,
        Crypto = true
    };
}
