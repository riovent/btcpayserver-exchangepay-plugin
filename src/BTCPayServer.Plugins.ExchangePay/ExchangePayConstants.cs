namespace BTCPayServer.Plugins.ExchangePay;

public static class ExchangePayConstants
{
    public const string PluginIdentifier = "BTCPayServer.Plugins.ExchangePay";
    public const string DisplayName = "ExchangePay";

    /// <summary>Second half of every payment method id: USDT-EXCHANGEPAY, ETH-EXCHANGEPAY...</summary>
    public const string PaymentMethodSuffix = "EXCHANGEPAY";

    /// <summary>Configuration key of the extra assets (environment BTCPAY_EXCHANGEPAY_ASSETS).</summary>
    public const string AssetsConfigKey = "exchangepay-assets";

    public const string DatabaseSchema = "BTCPayServer.Plugins.ExchangePay";
    public const string MigrationsHistoryTable = "__EFMigrationsHistory_ExchangePay";

    public const string CheckoutComponentName = "ExchangePayCheckout";
    /// <summary>Name of the plugin's object in the checkout model JSON.</summary>
    public const string CheckoutDataKey = "exchangePay";
    public const string CheckoutPartial = "ExchangePay/ExchangePayCheckout";
    public const string PaymentDataPartial = "ExchangePay/ViewExchangePayPaymentData";
    public const string StoreNavPartial = "ExchangePay/StoreNav";
    /// <summary>The store's exchange accounts in the "Wallets" part of BTCPay Server's menu, each with its light.</summary>
    public const string StoreWalletsNavPartial = "ExchangePay/StoreWalletsNav";
    /// <summary>The plugin's box on a store's dashboard, and its line in the list a store without a wallet is shown there.</summary>
    public const string DashboardBoxPartial = "ExchangePay/DashboardBox";
    public const string DashboardSetupLinePartial = "ExchangePay/DashboardSetupLine";

    /// <summary>
    /// Id of the plugin's entry in the store navigation. Every page of the plugin marks it active, but the
    /// pages of one exchange account: those mark the account's own line in the "Wallets" part of the menu.
    /// </summary>
    public const string NavItemId = "ExchangePay";
    /// <summary>Id of an exchange account's line in the "Wallets" part of the menu.</summary>
    public static string AccountNavItemId(string accountId) => $"{NavItemId}-Account-{accountId}";
    /// <summary>Id of the line under an account that leads to its assets and networks.</summary>
    public static string AccountAssetsNavItemId(string accountId) => $"{NavItemId}-Assets-{accountId}";
    /// <summary>Id of the line that leads to all accounts of a store that has more than the menu shows.</summary>
    public const string AllAccountsNavItemId = NavItemId + "-Accounts";
    /// <summary>Folder of the store pages. Views are named by their full path so no other plugin's view can stand in.</summary>
    public const string PageViews = "/Views/ExchangePay/";
    public const string StoreRoutePrefix = "plugins/{storeId}/exchangepay";
    /// <summary>The page that removes the plugin's data from the whole server. It belongs to no store.</summary>
    public const string RemovalRoute = "plugins/exchangepay/remove";
    public const string NetworkRoute = "i/{invoiceId}/exchangepay/{paymentMethodId}/network";
    /// <summary>Where a payer's gift card is taken. It belongs to the invoice and to none of its payment methods.</summary>
    public const string GiftCardRoute = "i/{invoiceId}/exchangepay/gift-card";
    /// <summary>
    /// The address an exchange calls about deposits. Its last part is the account's token, a secret, and it
    /// is in the address because the only exchange that calls takes an address and nothing with it: where a
    /// webhook is set up at WhiteBIT there is a field for the address and none for a header. So the address
    /// is written into no log and shown once, when it is made, to the people who may change the store.
    /// Whoever learns it anyway can do no more than be counted and refused: a call also has to be signed,
    /// with the account's webhook secret or with the secret of its API key.
    /// </summary>
    public const string WebhookRoute = "plugins/exchangepay/webhook/{accountId}/{token}";

    public const string ExchangeHttpClient = "ExchangePay.Exchange";
    public const string TickerHttpClient = "ExchangePay.Tickers";

    /// <summary>Prefix of the rate source ids: cexbinance, cexokx... and the combined source "cex".</summary>
    public const string RateSourcePrefix = "cex";

    /// <summary>Throttling key prefix of the public network endpoint.</summary>
    public const string NetworkThrottleScope = "exchangepay-network";
    /// <summary>Throttling key prefix of the public gift-card endpoint.</summary>
    public const string GiftCardThrottleScope = "exchangepay-gift-card";
}
