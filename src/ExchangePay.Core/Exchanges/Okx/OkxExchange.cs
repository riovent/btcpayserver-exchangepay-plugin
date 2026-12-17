namespace ExchangePay.Core.Exchanges.Okx;

public static class OkxExchange
{
    public static ExchangeDescriptor Descriptor { get; } = new()
    {
        Kind = ExchangeKind.Okx,
        Id = "okx",
        DisplayName = "OKX",
        // One API, one host per OKX site. A key only works on the host of the site it was created on.
        Regions =
        [
            new ExchangeRegion("global", "OKX.com", new Uri("https://openapi.okx.com"),
                new Uri("wss://ws.okx.com/ws/v5/business")),
            new ExchangeRegion("eea", "OKX Europe (my.okx.com)", new Uri("https://eea.okx.com"),
                new Uri("wss://wseea.okx.com/ws/v5/business")),
            new ExchangeRegion("us", "OKX US and Australia (app.okx.com)", new Uri("https://us.okx.com"),
                new Uri("wss://wsus.okx.com/ws/v5/business")),
            // OKX documents no WebSocket host for the Turkish site, so it is read on a timer only.
            new ExchangeRegion("tr", "OKX TR (tr.okx.com)", new Uri("https://tr.okx.com"))
        ],
        RequiresPassphrase = true,
        // Transfers from other OKX users have no address, and OKX does not say whether they name a network.
        NetworkKnownForEveryDeposit = false,
        Push = PushSupport.Record,
        MinPollInterval = TimeSpan.FromSeconds(5),
        // OKX's documentation: the chain's fixed fee is charged on top of "amt", and the adapter sends the
        // amount of the request as "amt". Taken from the documentation; no live withdrawal has shown it yet.
        WithdrawFeeMode = WithdrawFeeMode.OnTop,
        WithdrawalDestinationProblem = OkxClient.DestinationProblem,
        InternalTransferIdLabel = "OKX UID",
        KeyHints =
        [
            "Create the API key on the OKX site your account is on and pick that site as the region here; the key's passphrase is needed too.",
            "The \"Read\" permission is all that receiving payments needs.",
            "Open each deposit address once on the OKX deposit page: the API can read addresses but not create them."
        ],
        SettlementKeyHints =
        [
            "Sending funds to a main account and paying payouts need the \"Withdraw\" permission, and OKX only sends API withdrawals to addresses on the account's verified address list: add the main account's address, and the address of everyone you pay, to that list first. OKX Europe does not allow withdrawals by API.",
            "Selling received funds before they are sent on also needs the \"Trade\" permission: the coin is moved to the trading account, sold there and moved back. The account must be in Spot mode or Futures mode with borrowing switched off; in the two margin modes nothing is sold.",
            "Bind a key that can withdraw to your server's IP address; OKX disables such a key after 14 days without use when no IP address is bound."
        ],
        SellingKeyHints =
        [
            "Selling needs the \"Trade\" permission: the coin is moved to the trading account, sold there and moved back. The account must be in Spot mode or Futures mode with borrowing switched off; in the two margin modes nothing is sold."
        ],
        Chains = OkxChains.Map,
        CreateClient = (http, options, time) => new OkxClient(http, options, time),
        CreatePushClient = context => new OkxPushClient(context),
        Tickers = new OkxTickerSource()
    };
}
