namespace ExchangePay.Core.Exchanges.CryptoCom;

public static class CryptoComExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.CryptoCom,
        Id = "cryptocom",
        DisplayName = "Crypto.com Exchange",
        Regions =
        [
            new ExchangeRegion("global", "Crypto.com Exchange", new Uri("https://api.crypto.com/exchange/v1/"),
                new Uri("wss://stream.crypto.com/exchange/v1/user"))
        ],
        // The deposit history names no network, and one address serves several networks.
        NetworkKnownForEveryDeposit = false,
        Push = PushSupport.Hint,
        // Three requests per 100 ms are allowed per method and key, so the shortest interval is safe.
        MinPollInterval = TimeSpan.FromSeconds(5),
        KeyHints =
        [
            "Create the API key on the Crypto.com Exchange, not in the Crypto.com App, and on the master account: sub-accounts cannot receive deposits.",
            "The default \"Can Read\" permission is enough to find payments.",
            "Crypto.com only shows deposit addresses to a key with \"Enable Withdrawal\", which it only allows on a key restricted to your server's IP address.",
            "The API cannot create deposit addresses. When one is missing, open that asset and network on the Exchange's wallet page."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account needs \"Enable Withdrawal\" too, and the destination address on the account's withdrawal whitelist.",
            "Selling received funds before they are sent on needs \"Enable Trading\", which Crypto.com also only allows on a key restricted to your server's IP address."
        ],
        SellingKeyHints =
        [
            "Selling needs \"Enable Trading\", which Crypto.com only allows on a key restricted to your server's IP address."
        ],
        Chains = CryptoComChains.Map,
        CreateClient = (http, options, time) => new CryptoComClient(http, options, time),
        CreatePushClient = context => new CryptoComPushClient(context),
        Tickers = new CryptoComTickerSource()
    };
}
