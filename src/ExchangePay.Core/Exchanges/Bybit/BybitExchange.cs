namespace ExchangePay.Core.Exchanges.Bybit;

public static class BybitExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Bybit,
        Id = "bybit",
        DisplayName = "Bybit",
        // An account only exists on the site it was opened at, and a key only works on that site's host.
        Regions =
        [
            new ExchangeRegion("global", "Bybit.com", new Uri("https://api.bybit.com")),
            new ExchangeRegion("bytick", "Bybit.com (second host, api.bytick.com)", new Uri("https://api.bytick.com")),
            new ExchangeRegion("eu", "Bybit EU", new Uri("https://api.bybit.eu")),
            new ExchangeRegion("tr", "Bybit Turkey", new Uri("https://api.bybit.tr")),
            new ExchangeRegion("kz", "Bybit Kazakhstan", new Uri("https://api.bybit.kz")),
            new ExchangeRegion("ge", "Bybit Georgia", new Uri("https://api.bybitgeorgia.ge")),
            new ExchangeRegion("ae", "Bybit UAE", new Uri("https://api.bybit.ae")),
            new ExchangeRegion("id", "Bybit Indonesia", new Uri("https://api.bybit.id")),
            new ExchangeRegion("jp", "Japan (api.manepa.jp)", new Uri("https://api.manepa.jp")),
            new ExchangeRegion("hk", "Hong Kong (api.spark-fintech.com)", new Uri("https://api.spark-fintech.com"))
        ],
        // A transfer from another Bybit user is listed without a network, whatever address the sender used.
        NetworkKnownForEveryDeposit = false,
        // The private stream only reports the trading (Unified) wallet. Deposits go to the Funding wallet.
        Push = PushSupport.None,
        // The deposit list allows 100 requests a minute; one read takes two requests, more only when paging.
        MinPollInterval = TimeSpan.FromSeconds(5),
        InternalTransferIdLabel = "Bybit UID",
        KeyHints =
        [
            "Create a system-generated (HMAC) API key on the main account.",
            "A read-only key is enough for receiving payments.",
            "Bind the key to your server's IP address: Bybit disables a key without one after 90 days.",
            "Keep the deposit wallet on Funding (the default).",
            "Bybit EU only gives API access through third-party applications of its API brokers, so an account there may not be able to create a key of its own."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account needs a read-write key with Wallet > Withdraw, and the destination address saved in Bybit's withdrawal address book.",
            "Selling received funds before they are sent on also needs Spot > Trade and Wallet > Account Transfer on that key: the coin is moved to the Unified Trading Account, sold there and moved back.",
            "Keep the deposit wallet on Funding (the default): a deposit that Bybit credits to the Unified Trading Account instead is not seen in the Funding balance, and is then neither sold nor sent on.",
            "Selling is not available on Bybit EU."
        ],
        SellingKeyHints =
        [
            "Selling needs Spot > Trade and Wallet > Account Transfer on the key: the coin is moved to the Unified Trading Account, sold there and moved back.",
            "Keep the deposit wallet on Funding (the default): a deposit that Bybit credits to the Unified Trading Account instead is not seen in the Funding balance, and is then not sold.",
            "Selling is not available on Bybit EU."
        ],
        Chains = BybitChains.Map,
        CreateClient = (http, options, time) => new BybitClient(http, options, time),
        Tickers = new BybitTickerSource()
    };
}
