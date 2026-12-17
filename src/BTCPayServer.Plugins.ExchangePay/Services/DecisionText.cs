using System.Diagnostics.CodeAnalysis;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// What a person types with a decision, held to a bound before it is kept, shown again or sent to an
/// exchange. A decision is kept for good and its form can be posted by hand, so the page's own bound on a
/// field is not enough.
/// </summary>
public static class DecisionText
{
    /// <summary>The longest note kept with a decision.</summary>
    public const int NoteLength = 500;
    /// <summary>The longest id of a request an exchange is asked by.</summary>
    public const int IdLength = 128;
    /// <summary>The longest code of an asset a person names, the one a fee was paid in.</summary>
    public const int AssetLength = 20;

    public const string NoIdText = "Give the exchange's own id of the request.";
    public const string IdText =
        "The exchange's id of a request has at most 128 characters: plain letters, digits and signs, without spaces.";
    public const string FeeAssetText = "Give the asset the fee was paid in by its code: at most 20 letters and digits.";

    /// <summary>
    /// The note as it is kept: without the space around it, and no longer than <see cref="NoteLength"/>.
    /// A longer one is cut there, because a decision about money is not refused for its remark.
    /// </summary>
    public static string Note(string? note)
    {
        var text = note?.Trim() ?? "";
        if (text.Length <= NoteLength)
            return text;
        // Not between the two halves of one character.
        var length = char.IsHighSurrogate(text[NoteLength - 1]) ? NoteLength - 1 : NoteLength;
        return text[..length].TrimEnd();
    }

    /// <summary>
    /// The id an exchange gave a request, as a person typed it. It is sent to the exchange and kept on the
    /// request, so it has to be short and plain.
    /// </summary>
    /// <returns>Why the id is not taken; null when <paramref name="id"/> is the id to use.</returns>
    public static string? WhyNotId(string? given, out string id)
    {
        id = given?.Trim() ?? "";
        if (id.Length == 0)
            return NoIdText;
        return id.Length > IdLength || id.Any(c => c is <= ' ' or >= (char)127) ? IdText : null;
    }

    /// <summary>
    /// The code of an asset a person names, in capitals. The asset need not be one the store accepts: an
    /// exchange may take its fee in a coin of its own.
    /// </summary>
    public static bool TryAsset(string? given, [NotNullWhen(true)] out string? code)
    {
        // Held to plain letters before it is put in capitals: a capital of another alphabet's letter can be a plain one.
        var text = given?.Trim() ?? "";
        code = text.Length is > 0 and <= AssetLength && text.All(char.IsAsciiLetterOrDigit) ? text.ToUpperInvariant() : null;
        return code is not null;
    }
}
