namespace ExchangePay.Core.Exchanges.Kraken;

public static class KrakenExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Kraken,
        Id = "kraken",
        DisplayName = "Kraken",
        // One host for every country. The WebSocket address is the authenticated one; the public
        // ws.kraken.com does not carry the balances channel.
        Regions =
        [
            new ExchangeRegion("global", "Kraken", new Uri("https://api.kraken.com"),
                new Uri("wss://ws-auth.kraken.com/v2"))
        ],
        // On-chain deposits name their funding method. How a transfer from another Kraken account shows up
        // for the receiver is not documented, so the network is not counted on.
        NetworkKnownForEveryDeposit = false,
        Push = PushSupport.Hint,
        // A poll is one call, more when the range holds many deposits. The smallest account tier gets back
        // one call every three seconds, so ten seconds leaves room for the address and catalogue calls.
        MinPollInterval = TimeSpan.FromSeconds(10),
        // Kraken has no documented way to pay another account by an id.
        InternalTransferIdLabel = null,
        KeyHints =
        [
            "Create a Spot API key for this plugin alone: requests of one key must arrive in order, so it cannot be shared with other software.",
            "\"Query Funds\" and \"Deposit Funds\" are all that receiving payments needs.",
            "Add \"Access WebSocket API\" to be told about deposits at once instead of at the next poll.",
            "Do not let the key add withdrawal addresses, and do not set a two-factor method on the key.",
            "Restricting the key to your server's IP address is optional and recommended."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account needs \"Withdraw Funds\", and the main account's address must be saved in Kraken as a withdrawal address first. Kraken only sends to saved addresses.",
            "Selling received funds on Kraken before they are sent on needs \"Create & Modify Orders\", \"Query Open Orders & Trades\" and \"Query Closed Orders & Trades\" as well.",
            "Enter the country the Kraken account is registered in. Kraken does not let accounts of the European Economic Area trade USDT and some other stablecoins, so without a country nothing is sold for them and they are not sold; USDC is not affected."
        ],
        SellingKeyHints =
        [
            "Selling needs \"Create & Modify Orders\", \"Query Open Orders & Trades\" and \"Query Closed Orders & Trades\" as well.",
            "Enter the country the Kraken account is registered in. Kraken does not let accounts of the European Economic Area trade USDT and some other stablecoins, so without a country nothing is sold for or from them; USDC is not affected."
        ],
        // Deposit methods come one asset per call: the catalogue covers the assets it is asked about.
        CatalogueAssets = KrakenClient.DefaultCatalogueAssets,
        Chains = KrakenChains.Map,
        // The country of the account holder decides which markets the account is offered.
        WantsCountry = true,
        CreateClient = (http, options, time) => new KrakenClient(http, options, time, options.Assets, options.Country),
        CreatePushClient = context => new KrakenPushClient(context),
        Tickers = new KrakenTickerSource()
    };
}
