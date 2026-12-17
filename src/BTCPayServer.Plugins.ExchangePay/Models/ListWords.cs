namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>The words an address carries to say what a list is narrowed to.</summary>
public static class ListWords
{
    /// <summary>
    /// The word of a list that an address names. The spaces around it and its case do not count. Null when
    /// the address names none of them: a word nobody offered narrows nothing, and it is not shown back.
    /// </summary>
    public static string? Named(IReadOnlyList<string> words, string? value) =>
        words.FirstOrDefault(word => string.Equals(word, value?.Trim(), StringComparison.OrdinalIgnoreCase));
}
