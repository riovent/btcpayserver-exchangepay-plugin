namespace ExchangePay.Core.Exchanges.Bitstamp;

public static class BitstampExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Bitstamp,
        Id = "bitstamp",
        DisplayName = "Bitstamp",
        Regions =
        [
            new ExchangeRegion("global", "Bitstamp", new Uri("https://www.bitstamp.net/api/v2/"))
        ],
        // The deposit list names the network, but how a transfer from another Bitstamp account shows up is
        // not known, so two invoices must not share an account and asset on different networks.
        NetworkKnownForEveryDeposit = false,
        // The private WebSocket carries orders and trades only, and there are no webhooks.
        Push = PushSupport.None,
        MinPollInterval = TimeSpan.FromSeconds(10),
        KeyHints =
        [
            "Bitstamp support is experimental: Bitstamp's own API reference could not be read when this adapter was written, so it rests on other descriptions of that API. Make a small test payment before you rely on it.",
            "Give the API key \"View your transactions\" and the permission that covers deposit addresses. Receiving payments needs nothing else.",
            "Leave the withdrawal and trading permissions off.",
            "Bitstamp holds a crypto deposit until it knows the sender (travel rule). Such a payment waits until you supply the details in your Bitstamp account.",
            "Limit the key to your server's IP address with the key's IP address filter."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account is not available for Bitstamp."
        ],
        Chains = BitstampChains.Map,
        CreateClient = (http, options, time) => new BitstampClient(http, options, time),
        Tickers = new BitstampTickerSource()
    };
}
