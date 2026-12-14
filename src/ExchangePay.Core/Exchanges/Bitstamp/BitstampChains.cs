namespace ExchangePay.Core.Exchanges.Bitstamp;

/// <summary>
/// Bitstamp's network codes are lower-case chain names (bitcoin, ethereum, tron, solana, polygon...), most
/// of which are the catalog's own ids or common names. Only the ones that differ are listed.
/// </summary>
internal static class BitstampChains
{
    public static ChainMap Map { get; } = new(new Dictionary<string, string>
    {
        ["doge"] = "dogecoin",
        ["avalanche-c-chain"] = "avalanche-c",
        // Seen spelled this way in a client library's list of Bitstamp codes; the correct spelling resolves by itself.
        ["cardana"] = "cardano",
    });
}
