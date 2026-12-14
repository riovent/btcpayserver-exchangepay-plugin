namespace ExchangePay.Core.Exchanges.WhiteBit;

public static class WhiteBitExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.WhiteBit,
        Id = "whitebit",
        DisplayName = "WhiteBIT",
        // The same API on the host of each WhiteBIT site. A key only works on the site it was created on.
        Regions =
        [
            new ExchangeRegion("global", "WhiteBIT.com", new Uri("https://whitebit.com")),
            new ExchangeRegion("eu", "WhiteBIT EU (whitebit.eu)", new Uri("https://whitebit.eu")),
            new ExchangeRegion("tr", "WhiteBIT TR (whitebit.tr)", new Uri("https://whitebit.tr")),
            new ExchangeRegion("ge", "WhiteBIT Georgia (whitebit.ge)", new Uri("https://whitebit.ge"))
        ],
        // The history names the network only for assets that have more than one.
        NetworkKnownForEveryDeposit = false,
        // The Main balance, where deposits arrive, has no WebSocket channel. WhiteBIT calls a webhook instead.
        Push = PushSupport.None,
        MinPollInterval = TimeSpan.FromSeconds(5),
        // WhiteBIT's documentation: the "amount" of /api/v4/main-account/withdraw, the call the adapter
        // uses, includes the fee. Taken from the documentation; no live withdrawal has shown it yet.
        WithdrawFeeMode = WithdrawFeeMode.FromAmount,
        KeyHints =
        [
            "Create the API key on the WhiteBIT site your account is on and pick that site as the region here.",
            "Receiving payments needs two endpoints enabled on the key: /api/v4/main-account/history and /api/v4/main-account/address.",
            "Restrict the key to your server's IP address.",
            "WhiteBIT switches off a key that made no request for 14 days."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account and paying payouts also need /api/v4/main-account/balance and /api/v4/main-account/withdraw, and two-factor authentication switched on for the WhiteBIT account. It is not available on whitebit.eu and whitebit.tr.",
            "Selling received funds before they are sent on also needs /api/v4/main-account/transfer, /api/v4/main-account/transfer/history, /api/v4/trade-account/balance, /api/v4/order/market, /api/v4/orders, /api/v4/trade-account/order/history and /api/v4/trade-account/executed-history. Like sending funds out, it is not available on whitebit.eu and whitebit.tr."
        ],
        SellingKeyHints =
        [
            "Selling needs /api/v4/main-account/transfer, /api/v4/main-account/transfer/history, /api/v4/trade-account/balance, /api/v4/order/market, /api/v4/orders, /api/v4/trade-account/order/history and /api/v4/trade-account/executed-history. It is not available on whitebit.eu and whitebit.tr."
        ],
        Chains = WhiteBitChains.Map,
        CreateClient = (http, options, time) => new WhiteBitClient(http, options, time),
        Tickers = new WhiteBitTickerSource(),
        Webhook = new WhiteBitWebhook()
    };
}
