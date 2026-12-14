namespace ExchangePay.Core.Exchanges.Bitget;

public static class BitgetExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Bitget,
        Id = "bitget",
        DisplayName = "Bitget",
        // Bitget documents no country hosts.
        Regions =
        [
            new ExchangeRegion("global", "Bitget.com", new Uri("https://api.bitget.com"),
                new Uri("wss://ws.bitget.com/v2/ws/private"))
        ],
        RequiresPassphrase = true,
        // A transfer from another Bitget user is listed without a usable network.
        NetworkKnownForEveryDeposit = false,
        // The stream reports the new spot balance of a coin, not the deposit.
        Push = PushSupport.Hint,
        // The deposit list allows 10 requests a second per account.
        MinPollInterval = TimeSpan.FromSeconds(5),
        InternalTransferIdLabel = "Bitget UID",
        KeyHints =
        [
            "Create a system-generated (HMAC) API key and keep the passphrase you set for it.",
            "Read-only permission is enough for receiving payments.",
            "Keep the deposit account on Spot (the default).",
            "Only classic accounts are supported. An account upgraded to the unified trading account (UTA) uses a different API."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account needs the Withdraw permission, which Bitget only accepts on a key bound to your server's IP address, and the destination address saved in Bitget's withdrawal address book.",
            "Selling received funds before they are sent on also needs the spot Trade permission on that key."
        ],
        SellingKeyHints =
        [
            "Selling needs the spot Trade permission on the key."
        ],
        Chains = BitgetChains.Map,
        CreateClient = (http, options, time) => new BitgetClient(http, options, time),
        CreatePushClient = context => new BitgetPushClient(context),
        Tickers = new BitgetTickerSource()
    };
}
