using System.Globalization;

namespace ExchangePay.Core;

/// <summary>How a number is written where nobody may trip over its form.</summary>
public static class Digits
{
    /// <summary>All 28 decimal places a decimal can hold, each written only when it is needed.</summary>
    private const string Format = "0.############################";

    /// <summary>
    /// A number in plain digits: a point for the decimals in every language, no grouping, never an exponent
    /// and no trailing zeros. 0.9000 is written, and compared, as 0.9, so a strict count of the decimals
    /// cannot trip over zeros. The value itself is not changed and nothing is rounded.
    /// </summary>
    public static string Plain(decimal value) => value.ToString(Format, CultureInfo.InvariantCulture);
}
