namespace ExchangePay.Core.Exchanges.KuCoin;

public static class KuCoinExchange
{
    internal const string GlobalRegion = "global";
    internal const string AustraliaRegion = "au";
    internal const string TurkeyRegion = "tr";

    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.KuCoin,
        Id = "kucoin",
        DisplayName = "KuCoin",
        Regions =
        [
            new ExchangeRegion(GlobalRegion, "KuCoin.com", new Uri("https://api.kucoin.com"),
                new Uri("wss://ws-api-spot.kucoin.com")),
            // Same hosts: KuCoin routes private calls by the key's own site. Only public data needs to be told.
            new ExchangeRegion(AustraliaRegion, "KuCoin Australia", new Uri("https://api.kucoin.com"),
                new Uri("wss://ws-api-spot.kucoin.com")),
            // A separate platform with its own accounts and keys.
            new ExchangeRegion(TurkeyRegion, "KuCoin TR", new Uri("https://api.kucoin.tr"),
                new Uri("wss://ws-api-spot.kucoin.tr"))
        ],
        RequiresPassphrase = true,
        // A transfer sent to the account's UID, e-mail or phone number is listed without a network.
        NetworkKnownForEveryDeposit = false,
        Push = PushSupport.Hint,
        // The history is read asset by asset, so one read is several calls of weight 5 out of 2000 per 30 seconds.
        MinPollInterval = TimeSpan.FromSeconds(10),
        InternalTransferIdLabel = "KuCoin UID",
        KeyHints =
        [
            "Create an API key for \"API-based trading\" and choose a passphrase; it is needed here together with key and secret.",
            "The \"General\" permission is all that receiving payments needs. Such a key needs no IP restriction and does not expire.",
            "Use the main account: KuCoin sub-accounts cannot receive deposits."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account needs the withdrawal permission, which KuCoin only allows on a key restricted to your server's IP address.",
            "If the withdrawal address whitelist is switched on, add the main account's address to it first.",
            "Selling received funds before they are sent on also needs the \"Spot\" permission and the permission for transfers between your own accounts (\"FlexTransfers\"), which KuCoin again only allows on a key restricted to your server's IP address.",
            "Selling works with a classic KuCoin account. A unified trading account uses another API that is not supported here."
        ],
        SellingKeyHints =
        [
            "Selling needs the \"Spot\" permission and the permission for transfers between your own accounts (\"FlexTransfers\"), which KuCoin only allows on a key restricted to your server's IP address.",
            "Selling works with a classic KuCoin account. A unified trading account uses another API that is not supported here."
        ],
        Chains = KuCoinChains.Map,
        CreateClient = (http, options, time) => new KuCoinClient(http, options, time),
        CreatePushClient = context => new KuCoinPushClient(context),
        Tickers = new KuCoinTickerSource()
    };
}
