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
        GiftCards = new GiftCardSupport
        {
            ProductName = "WhiteBIT Code",
            CodeLabel = "Code",
            // No read before a code is applied, so there is no number to ask for.
            TakesPassphrase = true,
            ListsRedemptions = true,
            // WhiteBIT's documentation: an applied code goes to the Main balance, where deposits arrive.
            CreditedWithDeposits = true,
            MerchantNotes =
            [
                "What a WhiteBIT Code holds is only known once it was applied: a code of another asset or another amount than the invoice asks for is in your account all the same.",
                "An applied code is credited to the Main balance, and applying cannot be undone.",
                "WhiteBIT's user agreement leaves the risk of a code that came from somebody else with whoever applies it.",
                "Only an account whose identity WhiteBIT has verified can apply a code, and an account in the European Economic Area cannot apply a USDT code."
            ],
            KeyHints =
            [
                "Taking WhiteBIT Codes needs two more endpoints enabled on the key: /api/v4/main-account/codes/apply and /api/v4/main-account/codes/history."
            ]
        },
        Chains = WhiteBitChains.Map,
        CreateClient = (http, options, time) => new WhiteBitClient(http, options, time),
        Tickers = new WhiteBitTickerSource(),
        Webhook = new WhiteBitWebhook()
    };
}
