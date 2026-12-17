namespace ExchangePay.Core.Exchanges.Binance;

public static class BinanceExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Binance,
        Id = "binance",
        DisplayName = "Binance",
        Regions =
        [
            new ExchangeRegion("global", "Binance.com", new Uri("https://api.binance.com"),
                new Uri("wss://ws-api.binance.com:443/ws-api/v3"))
        ],
        // The history names the network of every record, transfers between Binance users included.
        NetworkKnownForEveryDeposit = true,
        Push = PushSupport.Hint,
        MinPollInterval = TimeSpan.FromSeconds(5),
        InternalTransferIdLabel = "Binance ID",
        KeyHints =
        [
            "Create a system generated (HMAC) API key.",
            "\"Enable Reading\" is all that receiving payments needs.",
            "Keep the deposit wallet on Spot (the default)."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account needs \"Enable Withdrawals\", which Binance only allows on a key restricted to your server's IP address.",
            "Selling received funds before they are sent on also needs \"Enable Spot & Margin Trading\" on that key."
        ],
        SellingKeyHints =
        [
            "Selling needs \"Enable Spot & Margin Trading\" on the key."
        ],
        GiftCards = new GiftCardSupport
        {
            ProductName = "Binance Gift Card",
            CodeLabel = "Redemption code",
            // The read by this number says what a card holds before anything is redeemed.
            NumberLabel = "Gift Card Number",
            // Binance's documentation: after five wrong codes within 24 hours the account redeems nothing
            // more that day, and after five wrong numbers within an hour it reads no card by number.
            WrongCodes = new GiftCardLockOut(5, TimeSpan.FromHours(24)),
            WrongNumbers = new GiftCardLockOut(5, TimeSpan.FromHours(1)),
            MerchantNotes =
            [
                "Binance's Terms of Use for gift cards say that a gift card must not be given or received as payment for goods or services without Binance's prior written consent, and that Binance may void a card it believes was used against those terms, also after it was redeemed. Read those terms and take gift cards only where they allow it.",
                "Binance says that whoever uses its gift card API agrees to its terms for gift cards and for Binance Pay.",
                "Only an account whose identity Binance has verified can redeem a gift card, and not in every country.",
                "After five wrong codes within 24 hours Binance redeems nothing more for the account that day.",
                "A gift card is redeemed whole, and it is credited in the asset it was made in.",
                "Binance's documentation does not settle whether a redeemed card is credited to the Spot or to the Funding wallet."
            ],
            KeyHints =
            [
                "Binance's documentation names no permission of the key for redeeming gift cards."
            ]
        },
        Chains = BinanceChains.Map,
        CreateClient = (http, options, time) => new BinanceClient(http, options, time),
        CreatePushClient = context => new BinancePushClient(context),
        Tickers = new BinanceTickerSource()
    };
}
