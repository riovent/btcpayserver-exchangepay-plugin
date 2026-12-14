using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Services.Rates;
using ExchangePay.Core.Catalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        services.AddSingleton<SecretProtector>();
        services.TryAddSingleton<IExchangeClientFactory, ExchangeClientFactory>();
        services.AddSingleton<ExchangeClientProvider>();
        services.AddSingleton<AccountService>();
        services.AddSingleton<StoreSettingsService>();
        services.AddSingleton<AddressCacheService>();
        services.AddSingleton<SettlementLedger>();
        services.AddSingleton<DepositService>();
        services.AddSingleton<DepositReader>();
        services.AddSingleton<IAccountHistoryReader>(provider => provider.GetRequiredService<DepositReader>());
        services.AddSingleton<ReservationService>();
        services.AddSingleton<WebhookService>();
        services.AddSingleton<WebhookRateLimit>();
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
        services.AddSingleton<PushHub>();
        services.AddSingleton<OverviewService>();
        services.AddSingleton<SettlementOverview>();
        services.AddSingleton<PayoutPages>();
        services.AddSingleton<CatalogueRefresher>();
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
    }

    /// <summary>The places where the plugin's services reach into BTCPay Server's invoices, payments, stores and rates.</summary>
    private static void AddBTCPayAdapters(IServiceCollection services)
    {
        services.TryAddSingleton<IPaymentRecorder, BTCPayPaymentRecorder>();
        services.TryAddSingleton<IInvoiceLookup, BTCPayInvoiceLookup>();
        services.TryAddSingleton<IStoreGateway, BTCPayStoreGateway>();
        services.TryAddSingleton<IStoreRates, BTCPayStoreRates>();
        services.TryAddSingleton<IPayoutGateway, BTCPayPayoutGateway>();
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
                provider.GetService<IOptions<BTCPayServerOptions>>()?.Value.RootPath));
        }
    }

    private static void AddBackgroundWork(IServiceCollection services)
    {
        services.AddHostedService(provider => provider.GetRequiredService<DepositWatcher>());
        services.AddHostedService(provider => provider.GetRequiredService<PushHub>());
        services.AddHostedService(provider => provider.GetRequiredService<CatalogueRefresher>());
        services.AddSingleton<InvoiceEventListener>();
        services.AddHostedService(provider => provider.GetRequiredService<InvoiceEventListener>());
        services.AddScheduledTask<ReservationReleaser>(ReservationReleaser.Interval);
        services.AddScheduledTask<SettlementSweep>(SettlementSweep.Interval);
        services.AddScheduledTask<SettlementHourlyCheck>(SettlementHourlyCheck.Interval);
        // Always registered; it does nothing while no store has settlement switched on.
        services.AddHostedService(provider => provider.GetRequiredService<SettlementWorker>());
        services.AddHostedService(provider => provider.GetRequiredService<PayoutOffers>());
        services.AddStartupTask<ReconcileStartupTask>();
        services.AddStartupTask<StartupReport>();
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
