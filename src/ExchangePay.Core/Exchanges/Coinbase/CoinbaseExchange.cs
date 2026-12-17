namespace ExchangePay.Core.Exchanges.Coinbase;

public static class CoinbaseExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Coinbase,
        Id = "coinbase",
        DisplayName = "Coinbase",
        // One host for every country, and no private stream for ordinary accounts.
        Regions =
        [
            new ExchangeRegion("global", "Coinbase", new Uri("https://api.coinbase.com"))
        ],
        // An incoming transaction is not documented to name its network, and transfers between Coinbase
        // customers have none.
        NetworkKnownForEveryDeposit = false,
        Push = PushSupport.None,
        // A key may send 10,000 requests an hour. A poll costs one or two requests per asset watched, more
        // when a range holds many transactions, so this leaves most of the allowance unused.
        MinPollInterval = TimeSpan.FromSeconds(15),
        InternalTransferIdLabel = "Coinbase account e-mail",
        KeyHints =
        [
            "Create a secret API key in the Coinbase Developer Platform and choose the ECDSA (ES256) signature. Ed25519 keys do not work with this API.",
            "API key: the key name, \"organizations/.../apiKeys/...\". API secret: the whole private key, from -----BEGIN EC PRIVATE KEY----- to the END line.",
            "\"View\" and \"Receive\" are all that receiving payments needs: View finds the payments, Receive creates deposit addresses. Neither can send funds.",
            "Create the key for the default portfolio: payments arrive there, and a key sees only the balances of its own portfolio.",
            "Leave \"Trade\" and \"Transfer\" switched off: receiving payments needs neither.",
            "Restricting the key to your server's IP address is optional and recommended."
        ],
        SettlementKeyHints =
        [
            "Selling received funds on Coinbase needs \"Trade\" as well. Without selling, leave it switched off.",
            "Create the key for the default portfolio. A key sees and sells only the balances of its own portfolio, so a key of another portfolio would trade there and not where payments arrive.",
            "Leave \"Transfer\" switched off: sending funds to a main account is not available for Coinbase."
        ],
        SellingKeyHints =
        [
            "Selling needs \"Trade\" as well.",
            "Create the key for the default portfolio. A key sees and sells only the balances of its own portfolio, so a key of another portfolio would trade there and not where payments arrive."
        ],
        Chains = CoinbaseChains.Map,
        // Accounts in the EU can be asked for a second factor before an order is carried out or listed.
        SecondFactorMayBeAsked = true,
        CreateClient = (http, options, time) => new CoinbaseClient(http, options, time),
        Tickers = new CoinbaseTickerSource()
    };
}
