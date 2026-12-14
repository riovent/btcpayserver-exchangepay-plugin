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
        Chains = BinanceChains.Map,
        CreateClient = (http, options, time) => new BinanceClient(http, options, time),
        CreatePushClient = context => new BinancePushClient(context),
        Tickers = new BinanceTickerSource()
    };
}
