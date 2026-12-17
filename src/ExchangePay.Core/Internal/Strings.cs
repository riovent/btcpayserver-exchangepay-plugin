namespace ExchangePay.Core.Internal;

/// <summary>Small readings of a text an exchange sent.</summary>
internal static class Strings
{
    /// <summary>
    /// The text, or null when it is missing, empty or only white space: an exchange says "no value" in all
    /// three ways.
    /// </summary>
    public static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
