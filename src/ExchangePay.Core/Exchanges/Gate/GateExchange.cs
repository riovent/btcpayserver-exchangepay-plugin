namespace ExchangePay.Core.Exchanges.Gate;

public static class GateExchange
{
    internal const string TurkeyRegion = "tr";

    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Gate,
        Id = "gate",
        DisplayName = "Gate",
        // Separate platforms with their own accounts and keys; the API is the same v4 on each.
        Regions =
        [
            new ExchangeRegion("global", "Gate.com", new Uri("https://api.gateio.ws"), new Uri("wss://api.gateio.ws/ws/v4/")),
            // Gate TR documents no WebSocket host of its own, so the history is read on a timer there.
            new ExchangeRegion(TurkeyRegion, "Gate TR", new Uri("https://api.gate.tr")),
            new ExchangeRegion("eu", "Gate EU", new Uri("https://api.gateeu.com"), new Uri("wss://api.gateeu.com/ws/v4/"))
        ],
        RequiresPassphrase = false,
        // A transfer sent to the account's UID is listed without a network.
        NetworkKnownForEveryDeposit = false,
        Push = PushSupport.Hint,
        // Two requests read every asset, and Gate allows 200 requests per 10 seconds on each of them.
        MinPollInterval = TimeSpan.FromSeconds(5),
        InternalTransferIdLabel = "Gate UID",
        KeyHints =
        [
            "Create an API v4 key. No passphrase is needed.",
            "Read-only \"Wallet\" is all that receiving payments needs; add read-only \"Spot\" for instant notifications and balances.",
            "Bind the key to your server's IP address: Gate lets a key without an IP whitelist expire after 90 days."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account needs the \"Withdraw\" permission, and Gate only sends to an address you have already withdrawn to by hand at least 24 hours earlier.",
            "Selling received funds before they are sent on also needs read-write \"Spot\", on a key in classic mode. With a key in unified account mode nothing is sold."
        ],
        SellingKeyHints =
        [
            "Selling needs read-write \"Spot\", on a key in classic mode. With a key in unified account mode nothing is sold."
        ],
        // The two catalogue calls do not say how many decimals a withdrawal may carry on a network.
        WithdrawPrecisionByAsset = true,
        Chains = GateChains.Map,
        CreateClient = (http, options, time) => new GateClient(http, options, time),
        CreatePushClient = context => new GatePushClient(context),
        Tickers = new GateTickerSource()
    };
}
