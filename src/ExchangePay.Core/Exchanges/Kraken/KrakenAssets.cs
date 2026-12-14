namespace ExchangePay.Core.Exchanges.Kraken;

/// <summary>
/// Kraken's asset codes. Private answers still use the old codes of Kraken's first assets (XXBT, XETH,
/// ZUSD...) and Bitcoin and Dogecoin have codes of their own (XBT, XDG).
/// </summary>
internal static class KrakenAssets
{
    // The prefixed codes are a closed set: every newer asset goes by its plain code. They are listed one by
    // one because stripping a leading X or Z by rule would break real codes such as XTZ or ZETA.
    private static readonly Dictionary<string, string> Canonical = new(StringComparer.OrdinalIgnoreCase)
    {
        ["XXBT"] = "BTC",
        ["XBT"] = "BTC",
        ["XXDG"] = "DOGE",
        ["XDG"] = "DOGE",
        ["XETH"] = "ETH",
        ["XETC"] = "ETC",
        ["XLTC"] = "LTC",
        ["XXRP"] = "XRP",
        ["XXLM"] = "XLM",
        ["XXMR"] = "XMR",
        ["XZEC"] = "ZEC",
        ["XREP"] = "REP",
        ["XMLN"] = "MLN",
        ["ZUSD"] = "USD",
        ["ZEUR"] = "EUR",
        ["ZGBP"] = "GBP",
        ["ZCAD"] = "CAD",
        ["ZJPY"] = "JPY",
        ["ZAUD"] = "AUD",
    };

    private static readonly HashSet<string> Fiat = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD", "EUR", "GBP", "CAD", "JPY", "AUD", "CHF", "AED"
    };

    /// <summary>The canonical upper-case code for a code Kraken uses.</summary>
    public static string ToCanonical(string krakenCode)
    {
        var code = krakenCode.Trim().ToUpperInvariant();
        return Canonical.TryGetValue(code, out var canonical) ? canonical : code;
    }

    /// <summary>True for one of the prefixed codes of Kraken's first assets.</summary>
    public static bool IsLegacyCode(string krakenCode) =>
        krakenCode.Length == 4 && Canonical.ContainsKey(krakenCode);

    /// <summary>The code Kraken's private calls take for an asset, as in its own request examples (asset=XBT).</summary>
    public static string ToExchange(string canonical)
    {
        var code = canonical.Trim().ToUpperInvariant();
        return code switch
        {
            "BTC" => "XBT",
            "DOGE" => "XDG",
            _ => code
        };
    }

    /// <summary>True for a national currency, given its canonical code.</summary>
    public static bool IsFiat(string canonical) => Fiat.Contains(canonical);

    // The assets Kraken closed to its clients in the European Economic Area: they can still be deposited and
    // withdrawn there, but not bought or sold ("Changes to our stablecoin offerings for EEA clients", as the
    // article stood on 2026-10-29). USDC is not among them.
    private static readonly HashSet<string> ClosedToEea = new(StringComparer.OrdinalIgnoreCase)
    {
        "DAI", "PYUSD", "UST", "EURT", "USDT", "TUSD", "USDD", "USDS"
    };

    // The thirty countries of the European Economic Area: the members of the European Union, and Iceland,
    // Liechtenstein and Norway.
    private static readonly HashSet<string> EeaCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "AT", "BE", "BG", "HR", "CY", "CZ", "DK", "EE", "FI", "FR", "DE", "GR", "HU", "IE", "IT",
        "LV", "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", "SI", "ES", "SE",
        "IS", "LI", "NO"
    };

    /// <summary>True for an asset a client in the European Economic Area may hold on Kraken but not trade, given its canonical code.</summary>
    public static bool IsClosedToEea(string canonical) => ClosedToEea.Contains(canonical);

    /// <summary>True for the ISO 3166-1 alpha-2 code of a country of the European Economic Area.</summary>
    public static bool IsEeaCountry(string countryCode) => EeaCountries.Contains(countryCode);
}
